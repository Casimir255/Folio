using System.Collections.Concurrent;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public static class JobKinds
{
    /// <summary>Full-text index for search, then queue the AI work if AI is on.</summary>
    public const string Index = "index";
    /// <summary>Chapter summaries made with the local model, used by recaps.</summary>
    public const string Summarize = "summarize";
    /// <summary>"Previously on…" for one reader at one spot in a book.</summary>
    public const string Recap = "recap";
    /// <summary>Fetch the local AI model file.</summary>
    public const string DownloadModel = "download-model";
    /// <summary>
    /// The job that found speakers and moods before "Prepare a book" took that over. Nothing queues it any more;
    /// the name is kept so that old rows in the job history still read well and a waiting one becomes a Prepare job.
    /// </summary>
    public const string RetiredListenAi = "listen-ai";
    /// <summary>"Who's this?" for one reader at one spot.</summary>
    public const string WhoIs = "whois";
    /// <summary>Vectors for search by meaning and "More like this", from the small embedding model.</summary>
    public const string Embed = "embed";
    public const string FindNames = "names";
    /// <summary>Everything the local models make for a book, in one go: names, speakers, moods, voices, summaries, glossary.</summary>
    public const string Prepare = "prepare";

    /// <summary>Look through a library folder for new, changed and missing books. Input is the folder's id.</summary>
    public const string ScanFolder = "scan-folder";

    public static string Describe(string kind) => kind switch
    {
        Index => "Index for search",
        Summarize => "Summarize chapters",
        Recap => "Previously on…",
        DownloadModel => "Download AI model",
        RetiredListenAi => "Find speakers and moods",
        WhoIs => "Who's this?",
        Embed => "Index for search by meaning",
        FindNames => "Find the people in a book",
        Prepare => "Prepare a book",
        ScanFolder => "Look through a library folder",
        _ => kind,
    };
}

/// <summary>Jobs that run one at a time on the same worker share a lane. The AI lane is the slow one.</summary>
public enum JobLane { General, Ai }

public interface IJobHandler
{
    string Kind { get; }
    JobLane Lane { get; }
    /// <summary>Does the work. Returns the job's result text, if it makes one.</summary>
    Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct);
}

/// <summary>Lets a job report progress and step aside for more urgent work.</summary>
public class JobContext(Func<double, string?, Task> report, Func<Task<bool>> urgentWaiting)
{
    public Task ReportAsync(double progress, string? message = null) => report(Math.Clamp(progress, 0, 1), message);
    /// <summary>True when a reader is waiting on a job in the same lane; long jobs should stop at a safe point and <see cref="Yield"/>.</summary>
    public Task<bool> UrgentWaitingAsync() => urgentWaiting();
    public static JobYieldException Yield() => new();
}

/// <summary>Thrown by a long job to go back in the queue and carry on later from where it got to.</summary>
public class JobYieldException : Exception;

/// <summary>Adds jobs to the queue.</summary>
public class JobQueue(ApplicationDbContext db, JobRunner runner)
{
    public const int Urgent = 0, RunNow = 1, Normal = 10, Low = 20;

    /// <summary>Queues a job, unless the same kind of job for the same book (and reader) is already waiting or running.</summary>
    public async Task<Job> EnqueueAsync(string kind, Guid? bookId = null, string? userId = null, string? input = null, int priority = Normal, bool dedupe = true)
    {
        if (dedupe)
        {
            var existing = await db.Jobs.FirstOrDefaultAsync(j => j.Kind == kind && j.BookId == bookId && j.UserId == userId && j.Input == input
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running));
            if (existing is not null)
            {
                if (priority < existing.Priority) { existing.Priority = priority; await db.SaveChangesAsync(); }
                runner.Wake();
                return existing;
            }
        }
        var job = new Job { Kind = kind, BookId = bookId, UserId = userId, Input = input, Priority = priority };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        runner.Wake();
        return job;
    }
}

/// <summary>
/// Runs queued jobs in the background, one per lane, saved in the database so nothing is lost on a restart.
/// An admin can pause everything, cancel a job or run it again.
/// </summary>
public class JobRunner(IServiceScopeFactory scopes, ILogger<JobRunner> logger) : BackgroundService
{
    public const string PausedKey = "Jobs.Paused";
    private readonly SemaphoreSlim _signal = new(0);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();
    private readonly HashSet<long> _cancelRequested = [];
    private volatile bool _paused, _suspended;
    private int _keepFinished = 500;
    private int _active;   // lanes in the middle of taking or running a job

    public bool Paused => _paused;
    public IReadOnlyCollection<long> RunningIds => _running.Keys.ToList();

    public void Wake() { try { _signal.Release(Enum.GetValues<JobLane>().Length); } catch (SemaphoreFullException) { } }

    public async Task SetPausedAsync(bool paused)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ServerSettings>().SetAsync(PausedKey, paused ? "true" : null);
        _paused = paused;
        if (paused) foreach (var cts in _running.Values) cts.Cancel(); // running jobs go back in the queue
        Wake();
    }

    /// <summary>Stops all work and waits until nothing is running, so the database can be swapped. Not saved: a restart carries on.</summary>
    public async Task SuspendAsync()
    {
        _suspended = true;
        // A lane may just have claimed a job, so look again until both are idle.
        for (var i = 0; _active > 0; i++)
        {
            foreach (var cts in _running.Values) cts.Cancel();
            if (i > 300) { _suspended = false; throw new RestoreException("A background job didn't stop in time. Pause the jobs and try again."); }
            await Task.Delay(100);
        }
    }

    /// <summary>Starts work again on whatever the database now holds.</summary>
    public async Task ContinueAsync()
    {
        using (var scope = scopes.CreateScope()) await PrepareAsync(scope.ServiceProvider, CancellationToken.None);
        _suspended = false;
        Wake();
    }

    private async Task PrepareAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        // Anything that was running when the server stopped starts again.
        await db.Jobs.Where(j => j.Status == JobStatus.Running).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Queued), ct);
        // A speakers job left waiting by an older version of Folio: preparing the book does that work now.
        await db.Jobs.Where(j => j.Status == JobStatus.Queued && j.Kind == JobKinds.RetiredListenAi)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Kind, JobKinds.Prepare).SetProperty(j => j.Input, (string?)null), ct);
        _paused = await services.GetRequiredService<ServerSettings>().GetAsync(PausedKey) == "true";
        await BackfillAsync(services, ct);
    }

    /// <summary>Drops every waiting job of some kinds and stops the ones running: their feature was switched off.</summary>
    public async Task DropAsync(ApplicationDbContext db, IReadOnlyCollection<string> kinds)
    {
        await db.Jobs.Where(j => j.Status == JobStatus.Queued && kinds.Contains(j.Kind)).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.Status, JobStatus.Canceled).SetProperty(j => j.Error, "Switched off on the admin page.").SetProperty(j => j.FinishedAt, DateTimeOffset.UtcNow));
        foreach (var id in await db.Jobs.Where(j => j.Status == JobStatus.Running && kinds.Contains(j.Kind)).Select(j => j.Id).ToListAsync()) Cancel(id);
    }

    /// <summary>Puts running jobs of some kinds back in the queue, to carry on from what they saved with the settings as they are now.</summary>
    public async Task RestartAsync(ApplicationDbContext db, IReadOnlyCollection<string> kinds)
    {
        foreach (var id in await db.Jobs.Where(j => j.Status == JobStatus.Running && kinds.Contains(j.Kind)).Select(j => j.Id).ToListAsync())
            if (_running.TryGetValue(id, out var cts)) cts.Cancel();
    }

    /// <summary>Stops a running job for good (it won't be retried).</summary>
    public bool Cancel(long id)
    {
        if (!_running.TryGetValue(id, out var cts)) return false;
        lock (_cancelRequested) _cancelRequested.Add(id);
        cts.Cancel();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using (var scope = scopes.CreateScope()) await PrepareAsync(scope.ServiceProvider, stoppingToken);
        await Task.WhenAll(Enum.GetValues<JobLane>().Select(lane => LaneAsync(lane, stoppingToken)));
    }

    /// <summary>Books added before the job queue existed, or whose indexing never finished.</summary>
    private static async Task BackfillAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var waiting = await db.Jobs.Where(j => j.Kind == JobKinds.Index && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .Select(j => j.BookId).ToListAsync(ct);
        var pending = await db.Books.Where(b => b.IndexedAt == null).Select(b => b.Id).ToListAsync(ct);
        foreach (var id in pending.Where(id => !waiting.Contains(id)))
            db.Jobs.Add(new Job { Kind = JobKinds.Index, BookId = id, Priority = JobQueue.Low });
        // AI is on but its model isn't here (a new version of Folio can come with a different one): fetch it.
        var ai = await services.GetRequiredService<AiSettings>().GetAsync();
        if (ai.Enabled && !File.Exists(ai.ModelPath) && AiSettings.ValidUrl(ai.ModelUrl)
            && !await db.Jobs.AnyAsync(j => j.Kind == JobKinds.DownloadModel && j.Input == null && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct))
            db.Jobs.Add(new Job { Kind = JobKinds.DownloadModel, Priority = JobQueue.Normal });
        await db.SaveChangesAsync(ct);
    }

    private async Task LaneAsync(JobLane lane, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            Job? job = null;
            try
            {
                Interlocked.Increment(ref _active);
                try
                {
                    if (!_paused && !_suspended) job = await NextAsync(lane, stoppingToken);
                    if (job is not null) await RunAsync(job, stoppingToken);
                }
                finally { Interlocked.Decrement(ref _active); }
                if (job is null)
                {
                    await _signal.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "The {Lane} job lane hit a problem", lane);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task<Job?> NextAsync(JobLane lane, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var kinds = scope.ServiceProvider.GetServices<IJobHandler>().Where(h => h.Lane == lane).Select(h => h.Kind).ToList();
        // Outside AI hours (or while someone listens) only what a reader is waiting for runs in the AI lane.
        var lowest = lane == JobLane.Ai && await scope.ServiceProvider.GetRequiredService<AiSchedule>().HeldAsync() is not null ? JobQueue.RunNow : int.MaxValue;
        // A job claims itself by moving from Queued to Running; another lane can't take it.
        while (true)
        {
            var next = await db.Jobs.Where(j => j.Status == JobStatus.Queued && kinds.Contains(j.Kind) && j.Priority <= lowest)
                .OrderBy(j => j.Priority).ThenBy(j => j.Id).Select(j => j.Id).FirstOrDefaultAsync(ct);
            if (next == 0) return null;
            var claimed = await db.Jobs.Where(j => j.Id == next && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Running), ct);
            if (claimed == 1) return await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == next, ct);
        }
    }

    private async Task RunAsync(Job job, CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var handler = services.GetServices<IJobHandler>().FirstOrDefault(h => h.Kind == job.Kind);
        var tracked = await db.Jobs.FirstAsync(j => j.Id == job.Id, stoppingToken);
        if (handler is null) { await FinishAsync(db, tracked, JobStatus.Failed, error: $"Unknown job kind {job.Kind}."); return; }

        tracked.StartedAt ??= DateTimeOffset.UtcNow;
        tracked.Attempts++;
        tracked.Error = null;
        await db.SaveChangesAsync(stoppingToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _running[job.Id] = cts;
        var lastWrite = DateTimeOffset.MinValue;
        string? lastWritten = null;
        var urgentKinds = services.GetServices<IJobHandler>().Where(h => h.Lane == handler.Lane).Select(h => h.Kind).ToList();
        var schedule = services.GetRequiredService<AiSchedule>();
        string? held = null;   // set when the job has to stop for AI hours or a listener, not for a more urgent job
        var context = new JobContext(
            async (progress, message) =>
            {
                tracked.Progress = progress;
                if (message is not null) tracked.Message = message;
                // Progress on the same step is written once a second at most; a new step is always written, so the
                // page never shows the step before while a long one runs.
                if (DateTimeOffset.UtcNow - lastWrite < TimeSpan.FromSeconds(1) && progress < 1 && tracked.Message == lastWritten) return;
                lastWrite = DateTimeOffset.UtcNow;
                lastWritten = tracked.Message;
                await db.SaveChangesAsync(CancellationToken.None);
            },
            async () =>
            {
                if (handler.Lane == JobLane.Ai && tracked.Priority > JobQueue.RunNow && (held = await schedule.HeldAsync()) is not null) return true;
                return await db.Jobs.AnyAsync(j => j.Status == JobStatus.Queued && j.Priority < tracked.Priority && urgentKinds.Contains(j.Kind));
            });
        try
        {
            var result = await handler.RunAsync(tracked, context, cts.Token);
            tracked.Progress = 1;
            await FinishAsync(db, tracked, JobStatus.Done, result: result);
        }
        catch (JobYieldException)
        {
            tracked.Status = JobStatus.Queued;
            tracked.Message = held ?? "Waiting while a reader's request goes first";
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            bool canceled;
            lock (_cancelRequested) canceled = _cancelRequested.Remove(job.Id);
            if (canceled) await FinishAsync(db, tracked, JobStatus.Canceled, error: "Canceled.");
            else { tracked.Status = JobStatus.Queued; tracked.Message = "Paused"; await db.SaveChangesAsync(CancellationToken.None); }
        }
        catch (OperationCanceledException)
        {
            tracked.Status = JobStatus.Queued; // the server is stopping: carry on next time
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {Id} ({Kind}) failed", job.Id, job.Kind);
            await FinishAsync(db, tracked, JobStatus.Failed, error: ex.Message);
        }
        finally
        {
            _running.TryRemove(job.Id, out _);
        }
    }

    private async Task FinishAsync(ApplicationDbContext db, Job job, JobStatus status, string? error = null, string? result = null)
    {
        job.Status = status;
        job.Error = error;
        job.Result = result ?? job.Result;
        job.FinishedAt = DateTimeOffset.UtcNow;
        if (status == JobStatus.Done) job.Message = null;
        await db.SaveChangesAsync(CancellationToken.None);
        // Keep the history short.
        if (job.Id % 50 == 0)
        {
            var cutoff = await db.Jobs.Where(j => j.FinishedAt != null).OrderByDescending(j => j.Id).Skip(_keepFinished).Select(j => j.Id).FirstOrDefaultAsync();
            if (cutoff > 0) await db.Jobs.Where(j => j.Id <= cutoff && j.FinishedAt != null).ExecuteDeleteAsync();
        }
    }
}

/// <summary>Builds the search index for a book, then lines up the AI work for it.</summary>
public class IndexJob(ApplicationDbContext db, SearchIndex search, AiSettings ai, JobQueue queue) : IJobHandler
{
    public string Kind => JobKinds.Index;
    public JobLane Lane => JobLane.General;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var book = await db.Books.FirstOrDefaultAsync(b => b.Id == job.BookId, ct) ?? throw new InvalidOperationException("The book is gone.");
        await context.ReportAsync(0.1, "Reading the text");
        await search.IndexAsync(book, ct);
        await context.ReportAsync(0.9);
        var config = await ai.GetAsync();
        // "Right away" means all of it: one job reads the book for speakers, voices, summaries and the glossary.
        if (config.SummarizeOnAdd && config.CanPrepare(book.Format))
            await queue.EnqueueAsync(JobKinds.Prepare, book.Id, priority: JobQueue.Low);
        if (config.EmbedReady && book.Format != BookFormat.Cbz)
            await queue.EnqueueAsync(JobKinds.Embed, book.Id, priority: JobQueue.Low);
        // Find the people in a new book right away, so its character list is ready when someone listens.
        if (config.Has(AiFeature.Names) && book.Format == BookFormat.Epub)
            await queue.EnqueueAsync(JobKinds.FindNames, book.Id, priority: JobQueue.Low);
        return null;
    }
}

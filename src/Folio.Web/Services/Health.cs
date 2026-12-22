using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public record LoggedProblem(DateTimeOffset At, string Level, string Source, string Message, string? Detail);

/// <summary>Keeps the latest warnings and errors from Folio's log in memory, for the health page. A restart clears them.</summary>
public sealed class RecentProblems : ILoggerProvider
{
    private const int Keep = 100;
    private readonly LinkedList<LoggedProblem> _items = new();

    public ILogger CreateLogger(string category) => new Logger(this, category);
    public void Dispose() { }

    public List<LoggedProblem> List() { lock (_items) return [.. _items]; }
    public void Clear() { lock (_items) _items.Clear(); }

    private void Add(LoggedProblem p)
    {
        lock (_items) { _items.AddFirst(p); if (_items.Count > Keep) _items.RemoveLast(); }
    }

    private sealed class Logger(RecentProblems owner, string category) : ILogger
    {
        // Errors from anywhere, and Folio's own warnings. Without a mail server the email sender's warnings hold whole
        // messages, reset links included, so those stay in the server log only.
        public bool IsEnabled(LogLevel level) => level is LogLevel.Error or LogLevel.Critical
            || level == LogLevel.Warning && category.StartsWith("Folio.", StringComparison.Ordinal) && category != typeof(EmailSender).FullName;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            owner.Add(new LoggedProblem(DateTimeOffset.UtcNow, level >= LogLevel.Error ? "error" : "warning",
                category[(category.LastIndexOf('.') + 1)..], Text.Truncate(format(state, e), 500)!, e is null ? null : Text.Truncate($"{e.GetType().Name}: {e.Message}", 500)));
        }
    }
}

public record SpaceUse(string Name, long Bytes, int Files);
public record ServiceState(string Name, string State, string Detail);
public record HealthReport(List<SpaceUse> Space, long? DiskFree, long? DiskTotal, List<ServiceState> Services, int FailedJobs, List<LoggedProblem> Problems,
    string Version, DateTimeOffset StartedAt);

/// <summary>What the health page shows: disk space, whether narration and the AI are ready, and recent problems.</summary>
public class HealthService(IOptions<FolioOptions> options, ApplicationDbContext db, NarrationService narration, AiSettings ai, INameFinder names, BackupService backups,
    ServerSettings settings, RecentProblems problems)
{
    private static readonly DateTimeOffset Started = DateTimeOffset.UtcNow;

    public async Task<HealthReport> ReportAsync(CancellationToken ct)
    {
        var root = Path.GetFullPath(options.Value.DataPath);
        List<SpaceUse> space =
        [
            Measure("Books", Path.Combine(root, "books")),
            Measure("Covers", Path.Combine(root, "covers")),
            Measure("Saved audio", Path.Combine(root, "tts-cache")),
            Measure("AI models", Path.Combine(root, "models")),
            Measure("Backups", Path.Combine(root, "backups")),
            Measure("Database", root, "folio.db*", SearchOption.TopDirectoryOnly),
        ];
        var (free, total) = Disk(root);

        var services = new List<ServiceState> { await KokoroAsync(ct) };
        services.AddRange(await AiAsync());
        services.Add(await BackupAsync());
        var failed = await db.Jobs.CountAsync(j => j.Status == JobStatus.Failed, ct);
        var version = typeof(HealthService).Assembly.GetName().Version?.ToString(3) ?? "";
        return new HealthReport(space, free, total, services, failed, problems.List(), version, Started);
    }

    private async Task<ServiceState> KokoroAsync(CancellationToken ct)
    {
        if (await narration.KokoroUrlAsync() is null) return new("Kokoro narration", "off", "No address set. Readers use their device voices.");
        var status = await narration.StatusAsync(fresh: true, ct);
        return status.Available ? new("Kokoro narration", "ok", $"Answering, {status.Voices.Count} voices on.") : new("Kokoro narration", "problem", status.Problem ?? "Not answering.");
    }

    private async Task<List<ServiceState>> AiAsync()
    {
        var c = await ai.GetAsync();
        if (!c.Enabled) return [new("Local AI", "off", "Switched off.")];
        // A last "Run" that failed says more than a file on disk.
        var last = await db.Jobs.Where(j => (j.Kind == JobKinds.Prepare || j.Kind == JobKinds.ListenAi || j.Kind == JobKinds.Summarize || j.Kind == JobKinds.Recap || j.Kind == JobKinds.WhoIs)
            && (j.Status == JobStatus.Done || j.Status == JobStatus.Failed)).OrderByDescending(j => j.FinishedAt).FirstOrDefaultAsync();
        var list = new List<ServiceState>
        {
            !File.Exists(c.ModelPath) ? new("AI model", "problem", $"{c.ModelName} isn't downloaded.")
                : last?.Status == JobStatus.Failed ? new("AI model", "problem", $"{c.ModelName} is here, but its last job failed: {last.Error}")
                : new("AI model", "ok", $"{c.ModelName} is ready.{(last is null ? " It hasn't been used yet." : "")}"),
        };
        if (c.Has(AiFeature.Meaning))
            list.Add(File.Exists(c.EmbedModelPath) ? new("Search by meaning", "ok", $"{c.EmbedModelName} is ready.") : new("Search by meaning", "problem", $"{c.EmbedModelName} isn't downloaded."));
        if (c.Has(AiFeature.Names))
            list.Add(names.Ready ? new("Name finding", "ok", "Ready.") : new("Name finding", "waiting", "Downloads its model with the first book."));
        return list;
    }

    private async Task<ServiceState> BackupAsync()
    {
        var hours = await settings.NumberAsync(NumberSetting.BackupHours);
        var newest = backups.List().FirstOrDefault();
        if (hours == 0) return new("Backups", "off", "Automatic backups are off.");
        if (newest is null) return new("Backups", "waiting", "The first one is made shortly after Folio starts.");
        var age = DateTimeOffset.UtcNow - newest.CreatedAt;
        return age > TimeSpan.FromHours(hours + 2)
            ? new("Backups", "problem", $"The last one is {(age.TotalHours < 48 ? $"{age.TotalHours:0} hours" : $"{age.TotalDays:0} days")} old, but they should run every {hours} hours.")
            : new("Backups", "ok", $"Every {hours} hours, {backups.List().Count} kept.");
    }

    private static SpaceUse Measure(string name, string folder, string pattern = "*", SearchOption depth = SearchOption.AllDirectories)
    {
        long bytes = 0; var files = 0;
        if (Directory.Exists(folder))
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles(pattern, new EnumerationOptions { RecurseSubdirectories = depth == SearchOption.AllDirectories, IgnoreInaccessible = true, AttributesToSkip = 0 }))
                try { bytes += f.Length; files++; } catch (IOException) { } // deleted while counting
        return new SpaceUse(name, bytes, files);
    }

    private static (long? Free, long? Total) Disk(string path)
    {
        try { var d = new DriveInfo(path); return (d.AvailableFreeSpace, d.TotalSize); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return (null, null); }
    }
}

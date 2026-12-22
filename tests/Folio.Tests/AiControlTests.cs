using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>AI controls on the admin page: hours, switches and how sure a speaker must be.</summary>
public class AiControlTests
{
    [Theory]
    [InlineData(22 * 60, 7 * 60, 23 * 60, true)]    // past midnight
    [InlineData(22 * 60, 7 * 60, 6 * 60 + 59, true)]
    [InlineData(22 * 60, 7 * 60, 7 * 60, false)]
    [InlineData(22 * 60, 7 * 60, 12 * 60, false)]
    [InlineData(60, 300, 120, true)]
    [InlineData(60, 300, 300, false)]
    [InlineData(60, 60, 900, true)]                 // same start and end: all day
    public void Hours_can_run_past_midnight(int start, int end, int minute, bool inside) =>
        Assert.Equal(inside, new AiHours(true, start, end, null, false).Contains(minute));

    private static async Task<HttpClient> WithAi(FolioFactory factory)
    {
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl, features = new { meaning = false } })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        return admin;
    }

    private static async Task<Job> QueueAsync(FolioFactory factory, string kind, Guid book)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(kind, book, priority: JobQueue.Low);
    }

    private static JobStatus StatusOf(FolioFactory factory, long id)
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Jobs.Single(j => j.Id == id).Status;
    }

    [Fact]
    public async Task Outside_ai_hours_jobs_wait_unless_told_to_run_now()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await WithAi(factory);
        var book = await JobTests.Add(admin, JobTests.Novel("Anna walked home in the rain."), "a.epub");
        await factory.WaitForJobsAsync();

        // Two hours that start two hours from now.
        var start = DateTime.UtcNow.AddHours(2);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { hoursOn = true, hoursStart = start.ToString("HH:mm"), hoursEnd = start.AddHours(2).ToString("HH:mm"), timeZone = "Etc/UTC" })).EnsureSuccessStatusCode();
        var job = await QueueAsync(factory, JobKinds.Summarize, book);
        await Task.Delay(2500);
        Assert.Equal(JobStatus.Queued, StatusOf(factory, job.Id));
        Assert.Contains("AI hours", (await admin.GetFromJsonAsync<JsonElement>("/api/admin/jobs")).GetProperty("held").GetString());

        (await admin.PostAsync($"/api/admin/jobs/{job.Id}/run-now", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.Equal(JobStatus.Done, StatusOf(factory, job.Id));

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/ai", new { hoursStart = "25:00" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/ai", new { timeZone = "Mars/Olympus" })).StatusCode);
    }

    [Fact]
    public async Task A_running_job_steps_aside_when_someone_listens()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await WithAi(factory);
        // Chapters long enough not to be joined together: the job can step aside before each of them.
        var book = await JobTests.Add(admin, JobTests.Novel([.. Enumerable.Range(1, 6).Select(i => $"Visitor number {i} came up the long road.")]), "a.epub");
        await factory.WaitForJobsAsync();
        (await admin.PutAsJsonAsync("/api/admin/ai", new { pauseWhileListening = true })).EnsureSuccessStatusCode();
        factory.Ai.Delay = TimeSpan.FromMilliseconds(400);
        var job = await QueueAsync(factory, JobKinds.Summarize, book);
        // Someone starts listening while the model is busy with a chapter.
        int Read() { lock (factory.Ai.Readings) return factory.Ai.Readings.Count; }
        for (var i = 0; i < 100 && Read() == 0; i++) await Task.Delay(50);
        factory.Services.GetRequiredService<ListeningMonitor>().Heard();
        for (var i = 0; i < 50 && StatusOf(factory, job.Id) != JobStatus.Queued; i++) await Task.Delay(100);
        await Task.Delay(500);
        Assert.Equal(JobStatus.Queued, StatusOf(factory, job.Id));
        Assert.InRange(Read(), 1, 5);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { pauseWhileListening = false })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.Equal(JobStatus.Done, StatusOf(factory, job.Id));
    }

    [Fact]
    public async Task Switching_a_feature_off_stops_its_jobs_and_hides_it()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await WithAi(factory);
        var book = await JobTests.Add(admin, JobTests.Novel("Anna walked home in the rain."), "a.epub");
        await factory.WaitForJobsAsync();
        (await admin.PostAsync("/api/admin/jobs/pause", null)).EnsureSuccessStatusCode();
        var job = await QueueAsync(factory, JobKinds.Summarize, book);

        var status = await (await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { summaries = false, recaps = false, names = false } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(status.GetProperty("features").GetProperty("summaries").GetBoolean());
        Assert.False(status.GetProperty("features").GetProperty("meaning").GetBoolean());   // switched off earlier, and left alone
        Assert.True(status.GetProperty("features").GetProperty("speakers").GetBoolean());
        Assert.Equal(JobStatus.Canceled, StatusOf(factory, job.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/admin/jobs/{job.Id}/rerun", null)).StatusCode);
        (await admin.PostAsync("/api/admin/jobs/resume", null)).EnsureSuccessStatusCode();

        Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/ai")).GetProperty("features").GetProperty("recaps").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/books/{book}/recap", new { href = "c0.xhtml", offset = 100 })).StatusCode);
        // A new book doesn't get its names found.
        var runs = factory.Names.Runs;
        await JobTests.Add(admin, JobTests.Novel("Tom sat down."), "b.epub");
        await factory.WaitForJobsAsync();
        Assert.Equal(runs, factory.Names.Runs);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { telepathy = true } })).StatusCode);
    }

    [Fact]
    public async Task A_stricter_cutoff_leaves_more_lines_to_the_narrator()
    {
        // Placed by the turns of the conversation, so likely but not certain.
        string[] paras = ["“Where were you?” asked Tom.", "“Out,” said Anna.", "“Out where?”", "“Just out.”", "“That is no answer.”", "“It is the only one you get.”"];
        int Sure(double cutoff) => SpeechRules.Resolve([.. paras], sureEnough: cutoff).Count(q => q.Speaker is not null && q.Via != "nearby");
        Assert.True(Sure(0.6) > Sure(0.999), $"{Sure(0.6)} against {Sure(0.999)}");

        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        Assert.Equal(85, (await admin.GetFromJsonAsync<JsonElement>("/api/admin/ai")).GetProperty("speakerCutoff").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/ai", new { speakerCutoff = 40 })).StatusCode);
        var saved = await (await admin.PutAsJsonAsync("/api/admin/ai", new { speakerCutoff = 70 })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(70, saved.GetProperty("speakerCutoff").GetInt32());
    }
}

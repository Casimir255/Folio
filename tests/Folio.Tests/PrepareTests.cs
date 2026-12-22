using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>"Prepare this book": everything the local models make for a book in one job, read once, starting where the reader is.</summary>
public class PrepareTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Chapters =
    [
        "The harbour lay quiet at dawn.", "The lighthouse keeper woke late.", "The storm came in from the west.",
        "The wreck lay broken on the rocks.", "The rescue took until nightfall.", "The morning after was bright.",
    ];
    private static readonly string[] Words = ["harbour", "lighthouse", "storm", "wreck", "rescue", "morning"];

    [Fact]
    public async Task One_job_gets_a_whole_book_ready_starting_where_the_reader_is()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, JobTests.Novel(Chapters), "sea.epub");
        await factory.WaitForJobsAsync();
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ScoredModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        factory.Ai.Reply = p => p.Contains("reader's glossary") ? "The harbour | place | Where it all starts." : "Notes.";
        factory.Ai.Delay = TimeSpan.FromMilliseconds(20);

        // The reader is in the fifth chapter. Asking twice doesn't start a second job.
        var first = await (await admin.PostAsync($"/api/books/{id}/listen-ai?href=c4.xhtml", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        var again = await (await admin.PostAsync($"/api/books/{id}/listen-ai?href=c1.xhtml", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(first.GetProperty("id").GetInt64(), again.GetProperty("id").GetInt64());
        await factory.WaitForJobsAsync();

        var got = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/listen-ai", Json);
        Assert.Equal("done", got.GetProperty("job").GetProperty("status").GetString());
        Assert.StartsWith("Ready:", got.GetProperty("job").GetProperty("result").GetString());
        Assert.True(got.GetProperty("result").GetProperty("complete").GetBoolean());

        // The same job made the summaries and the glossary: nothing is left for the story panel to start.
        var story = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/story?href=c5.xhtml", Json);
        Assert.False(story.GetProperty("working").GetBoolean());
        Assert.Equal(0, story.GetProperty("missing").GetInt32());
        Assert.Equal(5, story.GetProperty("parts").GetArrayLength());
        Assert.Equal("The harbour", Assert.Single(story.GetProperty("glossary").EnumerateArray()).GetProperty("name").GetString());

        // Each chapter was read once, for its summary and its glossary together.
        var read = factory.Ai.Readings.Where(r => r.Shared.StartsWith("This is from")).ToList();
        Assert.Equal(6, read.Count);
        Assert.All(read, r => Assert.Equal(2, r.Asks));
        // The three chapters before the reader's came first (a recap needs those), then on to the end, then the rest.
        Assert.Equal(["lighthouse", "storm", "wreck", "rescue", "morning", "harbour"], read.Select(r => Words.First(w => r.Shared.Contains(w))));

        // Run again, there is nothing left to do.
        var prompts = factory.Ai.Prompts.Count;
        (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.Equal(prompts, factory.Ai.Prompts.Count);
    }

    [Fact]
    public async Task New_books_are_prepared_right_away_when_the_admin_says_so()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ScoredModelUrl, summarizeOnAdd = true })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();

        var id = await JobTests.Add(admin, JobTests.Novel(Chapters), "sea.epub");
        await factory.WaitForJobsAsync();
        var got = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/listen-ai", Json);
        Assert.Equal("done", got.GetProperty("job").GetProperty("status").GetString());
        Assert.True(got.GetProperty("result").GetProperty("complete").GetBoolean());
        var story = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/story?href=c5.xhtml", Json);
        Assert.Equal(0, story.GetProperty("missing").GetInt32());
    }

    [Fact]
    public async Task A_recap_is_the_story_so_far_from_the_notes_and_the_chapter_from_its_own_text()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, JobTests.Novel(Chapters), "sea.epub");
        await factory.WaitForJobsAsync();
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        factory.Ai.Reply = p => p.Contains("Previously") ? "Previously: the storm came in." : "Notes.";

        // Part-way into the third chapter: the two chapters before it get a summary each. The recap is then the story
        // so far, written from those notes, and what has just happened, written from the chapter's own text up to the
        // reader's place. Nothing past that place is read.
        (await admin.PostAsJsonAsync($"/api/books/{id}/recap", new { href = "c2.xhtml", offset = 500, quote = (string?)null })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        // Two summaries, then the recap's two halves, asked for side by side.
        Assert.Equal(4, factory.Ai.Prompts.Count);
        Assert.Equal(2, factory.Ai.Readings[^1].Asks);
        var (story, chapter) = (factory.Ai.Prompts[^2], factory.Ai.Prompts[^1]);
        Assert.Contains("Notes.", story);
        Assert.DoesNotContain("The storm came in from the west.", story);
        Assert.Contains("The storm came in from the west.", chapter);
        Assert.DoesNotContain("Notes.", chapter);
        Assert.DoesNotContain("wreck", story + chapter);
    }

    private static List<string> Steps(FolioFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().BookInsights.Select(i => i.Kind).Distinct()];
    }

    private static List<Job> Prepared(FolioFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Jobs.Where(j => j.Kind == JobKinds.Prepare).OrderBy(j => j.Id)];
    }

    [Fact]
    public async Task Steps_switched_off_on_the_admin_page_are_left_out()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ScoredModelUrl, speakerPicks = true, features = new { speakers = false, names = false } })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var id = await JobTests.Add(admin, JobTests.Novel(Chapters), "sea.epub");
        await factory.WaitForJobsAsync();

        // Only the summaries and the glossary are made, and readers aren't offered the rest.
        (await admin.PostAsync("/api/admin/jobs/summarize-all", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var job = Assert.Single(Prepared(factory));
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.StartsWith("Ready: summaries", job.Result);
        Assert.Equal(new[] { StoryService.GlossaryKind, PrepareJob.TimesKind }.Order(), Steps(factory).Order());
        Assert.Equal(0, factory.Names.Runs);
        var ai = (await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/listen-ai", Json)).GetProperty("ai");
        Assert.False(ai.GetProperty("enabled").GetBoolean());
        Assert.False(ai.GetProperty("speakerPicks").GetBoolean());   // ticked, but part of finding speakers
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).StatusCode);

        // The other way round: speakers and voices, no more summaries.
        (await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { speakers = true, summaries = false } })).EnsureSuccessStatusCode();
        var read = factory.Ai.Readings.Count(r => r.Shared.StartsWith("This is from"));
        var second = await JobTests.Add(admin, JobTests.Novel("The ferry left late."), "ferry.epub");
        await factory.WaitForJobsAsync();
        (await admin.PostAsync($"/api/books/{second}/listen-ai", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.DoesNotContain("summaries", Prepared(factory)[^1].Result);
        Assert.Contains(ListenAiService.CharactersKind, Steps(factory));
        Assert.Equal(read, factory.Ai.Readings.Count(r => r.Shared.StartsWith("This is from")));

        // With neither there is nothing to prepare: what is waiting is dropped, and nothing new is queued.
        (await admin.PostAsync("/api/admin/jobs/pause", null)).EnsureSuccessStatusCode();
        (await admin.PostAsync("/api/admin/jobs/summarize-all", null)).EnsureSuccessStatusCode();
        Assert.Contains(Prepared(factory), j => j.Status == JobStatus.Queued);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { summarizeOnAdd = true, features = new { speakers = false } })).EnsureSuccessStatusCode();
        var dropped = Prepared(factory);
        Assert.DoesNotContain(dropped, j => j.Status == JobStatus.Queued);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/admin/jobs/summarize-all", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/admin/jobs/{dropped[^1].Id}/rerun", null)).StatusCode);
        (await admin.PostAsync("/api/admin/jobs/resume", null)).EnsureSuccessStatusCode();
        await JobTests.Add(admin, JobTests.Novel("The tide turned."), "tide.epub");
        await factory.WaitForJobsAsync();
        Assert.Equal(dropped.Count, Prepared(factory).Count);
    }

    [Fact]
    public async Task Switching_a_step_off_reaches_a_job_that_is_already_running()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ScoredModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var id = await JobTests.Add(admin, JobTests.Novel(Chapters), "sea.epub");
        await factory.WaitForJobsAsync();
        int Read() { lock (factory.Ai.Readings) return factory.Ai.Readings.Count(r => r.Shared.StartsWith("This is from")); }

        factory.Ai.Delay = TimeSpan.FromMilliseconds(400);
        (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode();
        for (var i = 0; i < 100 && Read() == 0; i++) await Task.Delay(50);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { summaries = false } })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        // It carried on without the summaries, and finished.
        Assert.Equal(JobStatus.Done, Assert.Single(Prepared(factory)).Status);
        Assert.InRange(Read(), 1, 3);
        Assert.Contains(ListenAiService.CharactersKind, Steps(factory));
    }

    [Fact]
    public async Task Moods_are_only_asked_about_while_they_are_switched_on()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ScoredModelUrl, speakerPicks = true, features = new { moods = false, summaries = false } })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        factory.Names.Found = new() { ["Martha"] = 4, ["Tom"] = 2, ["Grizelda"] = 3 };
        var id = await JobTests.Add(admin, ListenAiTests.Story(), "kitchen.epub");
        await factory.WaitForJobsAsync();
        async Task PrepareAsync() { (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode(); await factory.WaitForJobsAsync(); }
        int Asked(string what) => factory.Ai.Choices.Count(c => c.Question.Text.Contains(what));

        await PrepareAsync();
        var who = factory.Ai.Choices.Count;
        Assert.True(who > 0);
        Assert.Equal(0, Asked("How is the speech"));
        // Switched on later, the chapter is gone over again with them; after that there is nothing left to ask.
        (await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { moods = true } })).EnsureSuccessStatusCode();
        await PrepareAsync();
        Assert.True(Asked("How is the speech") > 0);
        var all = factory.Ai.Choices.Count;
        await PrepareAsync();
        Assert.Equal(all, factory.Ai.Choices.Count);
    }

    [Fact]
    public void A_corrected_chapter_is_held_to_the_admins_cutoff()
    {
        List<string> talk = ["“Where were you?” asked Tom.", "“Out,” said Anna.", "“Out where?”", "“Just out.”", "“That is no answer.”", "“It is the only one you get.”"];
        int Sure(double cutoff)
        {
            var study = SpeechRules.StudyBook([talk], sureEnough: cutoff);
            // The correction says what the book says, so only the cutoff decides about the other lines.
            return study.With(new Dictionary<string, string> { [Dialogue.Key("“Out,”")] = "Anna" }).Lines.Values.Count(l => l[2] != "nearby");
        }
        Assert.True(Sure(0.6) > Sure(0.999), $"{Sure(0.6)} against {Sure(0.999)}");
        Assert.Equal(0.75, SpeechRules.AiSureEnoughAt(0.7), 3);   // the model's picks need a little more
    }
}

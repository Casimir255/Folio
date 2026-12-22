using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Services;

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
}

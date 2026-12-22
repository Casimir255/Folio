using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Services;

namespace Folio.Tests;

/// <summary>The story so far, the glossary and "Who's this?": made by the local model, never past the reader's spot.</summary>
public class StoryTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Glossary_lines_must_name_things_in_the_chapter()
    {
        var notes = StoryService.ParseGlossary("Anna | character | A girl who finds a key.\n- Zorblax | place | Made up.\nThe garden | place | Where the key was.\nAnna | character | duplicate\nnonsense",
            "Anna finds a key in the garden.");
        Assert.Equal(["Anna", "The garden"], notes.Select(n => n.Name));
        Assert.Equal("place", notes[1].Type);
    }

    [Fact]
    public async Task Story_glossary_and_whois_only_use_what_the_reader_has_read()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, JobTests.Novel("Anna finds a key in the garden.", "Anna opens the red door.", "Anna meets the fox at midnight.", "The fox betrays everyone."), "n.epub");
        await factory.WaitForJobsAsync();
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();

        factory.Ai.Reply = p =>
            p.Contains("reader's glossary") && p.Contains("red door") ? "Anna | character | Anna opened the red door.\nThe red door | thing | A door Anna opened." :
            p.Contains("reader's glossary") ? "Anna | character | A girl who found a key.\nThe garden | place | Where the key was." :
            p.Contains("Who or what is") ? "Anna is the girl who found the key and opened the red door." : "Notes.";

        // Reading chapter 3: the first look starts the background work.
        var first = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/story?href=c2.xhtml", Json);
        Assert.True(first.GetProperty("working").GetBoolean());
        await factory.WaitForJobsAsync();
        var story = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/story?href=c2.xhtml", Json);
        Assert.False(story.GetProperty("working").GetBoolean());
        Assert.Equal(2, story.GetProperty("parts").GetArrayLength());
        Assert.All(story.GetProperty("parts").EnumerateArray(), p => Assert.Equal("Notes.", p.GetProperty("summary").GetString()));
        Assert.Equal(0, story.GetProperty("missing").GetInt32());

        var glossary = story.GetProperty("glossary").EnumerateArray().ToList();
        Assert.Equal(["Anna", "The garden", "The red door"], glossary.Select(g => g.GetProperty("name").GetString()));
        var anna = glossary[0];
        Assert.Equal("Anna opened the red door.", anna.GetProperty("note").GetString());   // the newest note
        Assert.Equal(2, anna.GetProperty("mentions").GetInt32());

        // Earlier in the book, the later chapter's entries aren't shown.
        var early = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/story?href=c1.xhtml", Json);
        Assert.Equal(["Anna", "The garden"], early.GetProperty("glossary").EnumerateArray().Select(g => g.GetProperty("name").GetString()));

        // Who's this? Only from before the spot.
        var ask = await (await admin.PostAsJsonAsync($"/api/books/{id}/whois", new { name = "Anna", href = "c2.xhtml", offset = 100, quote = (string?)null })).Content.ReadFromJsonAsync<JsonElement>(Json);
        await factory.WaitForJobsAsync();
        var done = await admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{ask.GetProperty("id").GetInt64()}", Json);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.StartsWith("Anna is the girl", done.GetProperty("result").GetProperty("text").GetString());
        Assert.Contains(factory.Ai.Prompts, p => p.Contains("Who or what is") && p.Contains("Glossary note: Anna opened the red door."));

        // A name that hasn't come up yet doesn't need the model.
        var count = factory.Ai.Prompts.Count;
        var bob = await (await admin.PostAsJsonAsync($"/api/books/{id}/whois", new { name = "Bob", href = "c2.xhtml", offset = 100 })).Content.ReadFromJsonAsync<JsonElement>(Json);
        await factory.WaitForJobsAsync();
        var bobDone = await admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{bob.GetProperty("id").GetInt64()}", Json);
        Assert.False(bobDone.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.Equal(count, factory.Ai.Prompts.Count);

        // Nothing from the last chapter (after the reader) ever reached the model.
        Assert.DoesNotContain(factory.Ai.Prompts, p => p.Contains("betrays"));

        var other = await JobTests.SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/books/{id}/story?href=c1.xhtml")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/books/{id}/whois", new { name = "Anna", href = "c1.xhtml", offset = 0 })).StatusCode);
    }
}

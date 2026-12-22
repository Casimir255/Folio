using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Folio.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>The listening AI: who speaks each line, how, what the main characters sound like, and names to respell.</summary>
public class ListenAiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Quote_keys_match_the_reader()
    {
        // Values from quoteKey() in wwwroot/js/speakers.js.
        Assert.Equal("a63q8z.11", Dialogue.Key("“You’re late,”"));
        Assert.Equal("1mdmp6z.13", Dialogue.Key("“Café — naïve? 42!”"));
        Assert.Equal("57gi1u.17", Dialogue.Key("\"Plain quotes here\""));
        // Same quote runs as segment(): apostrophes don't open quotes, unclosed speech runs to the end.
        var text = "“Is it still raining?” Lily asked. ‘Don’t,’ she said. “Unclosed speech runs on";
        Assert.Equal([(0, 22), (35, 43), (54, 78)], Dialogue.Quotes(text));
    }

    [Fact]
    public void Made_up_speakers_are_dropped()
    {
        var known = new Dictionary<string, int> { ["Martha"] = 3 };
        Assert.Equal("Martha", ListenAiService.CleanSpeaker("martha", "", known));
        Assert.Equal("Tom", ListenAiService.CleanSpeaker("Tom", "Tom laughed.", known));
        Assert.Null(ListenAiService.CleanSpeaker("Alireza", "Tom laughed.", known));
        Assert.Null(ListenAiService.CleanSpeaker("unknown", "", known));
        Assert.Null(ListenAiService.CleanSpeaker("She", "She laughed.", known));
        Assert.Equal([(1, "Martha", "angry"), (2, "unknown", "neutral")],
            ListenAiService.ParseLabels("Q1 | Martha | angry\n2 | unknown\nnonsense").ToList());
        Assert.All(["Grizelda", "Hermione", "Daenerys", "Siobhan", "Nkosi"], w => Assert.True(ListenAiService.LooksUnusual(w), w));
        Assert.All(["Martha", "Abbott", "Postman", "Lily", "Tom", "Thomas", "Sarah"], w => Assert.False(ListenAiService.LooksUnusual(w), w));
        Assert.Equal("whisper", ListenAiService.CheckTone("whisper", "“Run,” she whispered."));
        Assert.Equal("neutral", ListenAiService.CheckTone("angry", "“The road was flooded,” said Tom."));
        Assert.Equal("neutral", ListenAiService.CheckTone("bored", "“Fine!”"));
    }

    private static List<RuleQuote> Rules(params string[] paras) => SpeechRules.Resolve([.. paras]);

    [Theory]
    [InlineData("“Where is it?” inquired Harry.")]
    [InlineData("“Where is it?” asked Harry.")]
    [InlineData("“Where is it?” Harry asked.")]
    [InlineData("“Where is it?” Harry inquired quietly.")]
    [InlineData("“Where is it?” Harry quietly asked.")]
    [InlineData("Harry asked, “Where is it?”")]
    [InlineData("“Where is it?” replied Harry.")]
    [InlineData("“Where is it?” muttered Harry.")]
    [InlineData("“Where is it?” exclaimed Harry.")]
    [InlineData("“Where is it?” Harry answered.")]
    [InlineData("“Where is it?” called Harry.")]
    [InlineData("“Where is it?” Harry shouted back.")]
    [InlineData("“Where is it?” queried Mr. Potter.")]
    public void Speech_tags_name_the_speaker_in_either_order(string para)
    {
        var q = Assert.Single(Rules(para));
        Assert.Contains(q.Speaker, new[] { "Harry", "Mr. Potter" });
        Assert.Equal("tag", q.Via);
    }

    [Fact]
    public void Tags_set_the_tone_and_pronouns_go_to_the_nearest_speaker()
    {
        var q = Rules(
            "“Quiet,” whispered Hermione.",
            "Ron looked up from the table.",
            "“Why?” he asked.",
            "“Because,” she snapped.");
        Assert.Equal(("Hermione", "whisper"), (q[0].Speaker, q[0].Tone));
        Assert.Equal(("Ron", "pronoun"), (q[1].Speaker, q[1].Via));   // named in the paragraph before
        Assert.Equal(("Hermione", "angry"), (q[2].Speaker, q[2].Tone));
        // "He" and "The" are never names.
        Assert.Null(Assert.Single(Rules("“Run,” said He.")).Speaker);
    }

    [Fact]
    public void Two_people_take_turns_but_a_third_voice_breaks_the_pattern()
    {
        var q = Rules(
            "“Ready?” asked Tom.",
            "“Almost,” said Martha.",
            "“Now?”",
            "“Yes.”",
            "Martha sighed. “Fine.”");
        Assert.Equal(["Tom", "Martha", "Tom", "Martha", "Martha"], q.Select(x => x.Speaker));
        Assert.Equal(["tag", "tag", "turns", "turns", "beat"], q.Select(x => x.Via));

        // Long narration in between: nobody can tell who's next.
        var gap = Rules("“Ready?” asked Tom.", "“Almost,” said Martha.", new string('x', 300), "“Now?”");
        Assert.Null(gap[^1].Speaker);
    }

    [Fact]
    public async Task A_long_chapter_with_no_speech_tags_is_sent_in_small_pieces()
    {
        using var factory = new FolioFactory();
        var paras = new List<string>();
        for (var i = 0; i < 400; i++) paras.Add(new string('n', 900) + " plain narration.");   // ~360k chars of no dialogue
        for (var i = 0; i < 30; i++) paras.Add($"“Line {i} of a quarrel.”");
        paras.Add(new string('w', 20_000) + " “A quote buried in a huge paragraph.” " + new string('w', 20_000));

        var reply = 0;
        factory.Ai.Reply = p => ++reply == 2 ? throw new InvalidOperationException("llama_decode failed: 'NoKvSlot'") : "1 | Tom | neutral";
        using var scope = factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<ListenAiService>();
        var got = await svc.LabelChapterAsync(paras, new() { ["Tom"] = 5 }, CancellationToken.None);

        var prompts = factory.Ai.Prompts.Where(p => p.Contains("Label Q1")).ToList();
        Assert.True(prompts.Count >= 6, $"{prompts.Count} prompts");
        Assert.All(prompts, p => Assert.True(p.Length < 6_000, $"prompt of {p.Length} chars"));
        Assert.All(prompts, p => Assert.Contains("Possible speakers: Tom", p));
        // One batch failed and was skipped; the rest still came back.
        Assert.NotEmpty(got);
        Assert.True(got.ContainsKey(Dialogue.Key("“Line 0 of a quarrel.”")));
        Assert.False(got.ContainsKey(Dialogue.Key("“Line 6 of a quarrel.”")));
        Assert.True(got.ContainsKey(Dialogue.Key("“Line 12 of a quarrel.”")));
    }

    private static byte[] Story()
    {
        string[][] chapters =
        [
            [
                "The kitchen was warm. Old Martha stood at the stove, a stern woman with a voice like gravel.",
                "“You’re late!”",
                "“The road was flooded,” said Tom.",
                "“Of course it was.”",
                "Grizelda the cat watched from the shelf. Grizelda never moved.",
            ],
            [
                "Morning came slowly. Grizelda yawned on the windowsill.",
                "“Is it still raining?”",
                "“Pouring,” said Tom.",
                "“Then we stay in,” said Martha.",
            ],
        ];
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false)); w.Write(text); }
            using (var w = new StreamWriter(zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())) w.Write("application/epub+zip");
            Add("META-INF/container.xml", """<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
            var items = string.Concat(chapters.Select((_, i) => $"""<item id="c{i}" href="c{i}.xhtml" media-type="application/xhtml+xml"/>"""));
            var spine = string.Concat(chapters.Select((_, i) => $"""<itemref idref="c{i}"/>"""));
            Add("OEBPS/content.opf", $"""<?xml version="1.0" encoding="UTF-8"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="uid">urn:uuid:{Guid.NewGuid()}</dc:identifier><dc:title>Kitchen</dc:title><dc:language>en</dc:language><meta property="dcterms:modified">2026-01-01T00:00:00Z</meta></metadata><manifest><item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>{items}</manifest><spine>{spine}</spine></package>""");
            Add("OEBPS/nav.xhtml", """<?xml version="1.0" encoding="UTF-8"?><html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><head><title>Nav</title></head><body><nav epub:type="toc"><ol><li><a href="c0.xhtml">One</a></li><li><a href="c1.xhtml">Two</a></li></ol></nav></body></html>""");
            for (var i = 0; i < chapters.Length; i++)
                Add($"OEBPS/c{i}.xhtml", $"""<?xml version="1.0" encoding="UTF-8"?><html xmlns="http://www.w3.org/1999/xhtml"><head><title>C</title></head><body>{string.Concat(chapters[i].Select(p => $"<p>{p}</p>"))}</body></html>""");
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Speakers_moods_voices_and_pronunciations_are_found_in_the_background()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, Story(), "kitchen.epub");
        await factory.WaitForJobsAsync();

        // Needs AI on.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).StatusCode);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();

        factory.Ai.Reply = prompt =>
            // The rules place "said Tom" themselves; the model gets the other two lines of chapter 1...
            prompt.Contains("Label Q1 to Q2") && prompt.Contains("You’re late") ? "Q1 | Martha | angry\nQ2 | Zebedee | neutral" :   // Zebedee isn't in the book: dropped
            // ...and the one untagged line of chapter 2.
            prompt.Contains("Label Q1 to Q1") ? "1 | Martha | excited" :
            prompt.StartsWith("Character: Martha") ? "female | old | gravelly" :
            prompt.StartsWith("Character:") ? "male | young | bright" :
            prompt.Contains("Grizelda") ? "Grizelda -> griz-ZEL-duh\nMartha -> ok" : "?";
        (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();

        var got = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/listen-ai", Json);
        Assert.Equal("done", got.GetProperty("job").GetProperty("status").GetString());
        var result = got.GetProperty("result");
        var lines = result.GetProperty("lines");
        Assert.Equal(["Martha", "angry"], lines.GetProperty(Dialogue.Key("“You’re late!”")).EnumerateArray().Select(x => x.GetString()));
        // The model said "excited", but nothing in the text backs that up.
        Assert.Equal(["Martha", "neutral"], lines.GetProperty(Dialogue.Key("“Is it still raining?”")).EnumerateArray().Select(x => x.GetString()));
        // Tagged lines come from the rules; the model never saw them.
        Assert.Equal(["Tom", "neutral"], lines.GetProperty(Dialogue.Key("“Pouring,”")).EnumerateArray().Select(x => x.GetString()));
        Assert.False(lines.TryGetProperty(Dialogue.Key("“Of course it was.”"), out _));
        Assert.DoesNotContain(factory.Ai.Prompts, p => p.Contains("[Q1]“Pouring") || p.Contains("[Q2]“Pouring") || p.Contains("[Q1]“The road"));
        Assert.True(result.GetProperty("complete").GetBoolean());
        // Only characters with a few lines get described: Martha has 3, Tom 2.
        var martha = Assert.Single(result.GetProperty("characters").EnumerateArray());
        Assert.Equal(("Martha", 3, "female", "old", "gravelly"), (martha.GetProperty("name").GetString(), martha.GetProperty("lines").GetInt32(),
            martha.GetProperty("gender").GetString(), martha.GetProperty("age").GetString(), martha.GetProperty("voice").GetString()));
        Assert.Contains(factory.Ai.Prompts, p => p.StartsWith("Character: Martha") && p.Contains("voice like gravel"));
        var tip = Assert.Single(result.GetProperty("pronounce").EnumerateArray());
        Assert.Equal("Grizelda", tip.GetProperty("word").GetString());
        Assert.Equal("griz-ZEL-duh", tip.GetProperty("say").GetString());

        // Running again skips chapters that are done.
        var before = factory.Ai.Prompts.Count(p => p.Contains("Label Q1"));
        (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.Equal(before, factory.Ai.Prompts.Count(p => p.Contains("Label Q1")));

        // Other readers can't see books they have no access to.
        var other = await JobTests.SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/books/{id}/listen-ai")).StatusCode);
    }
}

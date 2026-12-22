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
        // "He" after Hermione spoke and Ron looked up: the only man there, answering her.
        Assert.Equal(("Ron", "pronoun"), (q[1].Speaker, q[1].Via));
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
        // Each line further from a name is a little less sure, and the last ones are only good guesses.
        Assert.Equal(["tag", "tag", "turns", "nearby", "nearby"], q.Select(x => x.Via));
        Assert.True(q[2].Chance > q[3].Chance && q[3].Chance > 0.5);

        // Long narration in between: nobody can tell who's next.
        var gap = Rules("“Ready?” asked Tom.", "“Almost,” said Martha.", new string('x', 300), "“Now?”");
        Assert.Null(gap[^1].Speaker);
    }

    // A passage from a real book where the reader lost track of who was talking.
    internal static readonly string[] Rivals =
    [
        "Libby Rhodes had known Nico de Varona for four years, which was roughly four years too long.",
        "Nico clicked his tongue before sniffing the air, facetious as always. “Hm. Do you smell smoke, Rhodes?”",
        "Very funny. Hilarious.",
        "“Careful, Varona. You know this auditorium’s on a fault line, don’t you?”",
        "“Of course. Have to, seeing as I’ll be working on it next year, won’t I?” he mused, and then peered into the crowd, half a tick of laughter tugging at the corner of his mouth. “Ah, Fowler’s here too, I see.”",
        "Libby bristled at the mention of Ezra. “Why wouldn’t he be here?”",
        "“Oh, no reason. Just thought you might’ve leveled up by now, Rhodes.”",
        "Do not engage, do not engage, do not engage—",
        "“Ezra’s just been promoted, actually,” she said coolly.",
        "“From mediocrity to competence?”",
        "“No, from—”",
        "Libby broke off, tightening one fist and counting silently to three.",
        "“He’s a project manager now.”",
        "“My goodness,” Nico said drily, “how impressive.”",
        "She shot him a glare, and he smiled.",
        "“Your tie’s crooked,” she informed him, giving her voice a lilt of impassivity as his hand reflexively rose to straighten it. “Did Gideon not fix it for you on your way in?”",
        "“He did, but—” Nico broke off, catching himself, while Libby silently congratulated her success. “Very funny, Rhodes.”",
        "“What’s funny?”",
        "“Gideon’s my nanny, hilarious. Something new and different.”",
        "“What, like mocking Ezra is suddenly revolutionary?”",
        "“It’s not my fault the subject of Fowler’s inadequacy is evergreen,” Nico replied, and were it not for the fact that they were in front of all of their",
    ];

    [Fact]
    public void A_two_person_argument_keeps_track_of_who_is_talking()
    {
        var q = SpeechRules.Resolve([.. Rivals]);
        Assert.Equal(
            ["Nico", "Libby", "Nico", "Nico", "Libby", "Nico", "Libby", "Nico", "Libby", "Libby", "Nico", "Nico", "Libby", "Libby",
             "Nico", "Nico", "Libby", "Nico", "Libby", "Nico"],
            q.Select(x => x.Speaker));
        // The surnames are the same two people, not new characters.
        Assert.DoesNotContain(q, x => x.Speaker is "Rhodes" or "Varona" or "Fowler" or "Ezra" or "Gideon");
        var ctx = SpeechRules.Context.Learn(Rivals);
        Assert.Equal(("Libby", "Nico"), (ctx.Canon("Rhodes"), ctx.Canon("Varona")));
    }

    [Fact]
    public async Task The_reader_gets_the_rules_for_the_whole_book_without_ai()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var user = await JobTests.SignedIn(factory, "reader@example.com");
        // The surnames are learned in chapter 1 and used in chapter 2.
        var id = await JobTests.Add(user, Story([[Rivals[0], "“Ready?” asked Libby."], Rivals[1..]]), "rivals.epub");
        var got = await user.GetFromJsonAsync<JsonElement>($"/api/books/{id}/speakers", Json);
        var lines = got.GetProperty("lines");
        Assert.Equal("Libby", lines.GetProperty(Dialogue.Key("“Careful, Varona. You know this auditorium’s on a fault line, don’t you?”"))[0].GetString());
        Assert.Contains(lines.GetProperty(Dialogue.Key("“Careful, Varona. You know this auditorium’s on a fault line, don’t you?”"))[2].GetString(), new[] { "turns", "spoken to" });
        Assert.Equal("Nico", lines.GetProperty(Dialogue.Key("“Oh, no reason. Just thought you might’ve leveled up by now, Rhodes.”"))[0].GetString());
        Assert.Equal(["Nico", "Libby"], got.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"/api/books/{Guid.NewGuid()}/speakers")).StatusCode);
    }

    // From a real book's character list: sentence-start words, surnames, possessives and tag leaks.
    [Theory]
    [InlineData("To Reina", "Reina")]
    [InlineData("Distantly Nico", "Nico")]
    [InlineData("Whereas Nico", "Nico")]
    [InlineData("Atlas’", "Atlas")]
    [InlineData("Atlas’s", "Atlas")]
    [InlineData("Libby Rhodes", "Libby")]
    [InlineData("Rhodes", "Libby")]
    [InlineData("Dalton Ellery", "Dalton")]
    [InlineData("Ellery", "Dalton")]
    [InlineData("She’d", null)]
    [InlineData("Whereas", null)]
    [InlineData("Whoever", null)]
    [InlineData("Briefly", null)]
    [InlineData("Magically", null)]
    [InlineData("Magic", null)]
    [InlineData("Surveillance", null)]
    [InlineData("Layers", null)]
    [InlineData("Kill", null)]
    [InlineData("Very", null)]
    [InlineData("Not", null)]
    [InlineData("Did", null)]
    [InlineData("Something", null)]
    public void Only_real_names_count_as_characters(string raw, string? expected)
    {
        var ctx = SpeechRules.Context.Learn(
        [
            "Libby Rhodes found Dalton Ellery in the archive, where Dalton kept the surveillance logs and Libby kept her distance.",
            "There was magic in the layers of the wards, and the magic felt like a body breathing. Atlas watched, as Atlas always did.",
            "Reina said nothing. Nico laughed, and Libby rolled her eyes at Dalton.",
        ]);
        Assert.Equal(expected, SpeechRules.NameOf(raw, ctx));
    }

    [Fact]
    public void The_book_list_has_only_speakers_busiest_first_with_he_or_she()
    {
        var found = SpeechRules.ResolveBook(
        [
            [.. Rivals],
            [
                "Nico ran a hand through his hair. Reina folded her arms, and she waited.",
                "“Fine,” Reina said. Very well, then. Magic hummed.",
                "Whereas Nico said, “Not today.”",
                "Briefly, she wondered. “Later,” said Reina.",
                "Nico shrugged; he didn’t care. Reina sighed as she sat.",
                "Kill the lights. Something moved.",
            ],
        ]);
        var names = found.People.Select(p => p.Name).ToList();
        Assert.Equal(["Nico", "Libby", "Reina"], names);
        Assert.Equal(found.People.Select(p => p.Lines).OrderDescending(), found.People.Select(p => p.Lines));
        Assert.All(found.People, p => Assert.True(p.Lines > 0));
        Assert.Equal("m", found.People.Single(p => p.Name == "Nico").Gender);
        Assert.Equal("f", found.People.Single(p => p.Name == "Reina").Gender);
    }

    [Fact]
    public void With_the_name_finder_only_its_people_are_names()
    {
        var paras = new List<string> { "Will Turner met Callum Nova at the docks, where the magic was thick. It will pass, they will see, it will end.", "“Go,” said Will.", "“No,” said Magic.", "“Fine,” said Callum." };
        var guess = SpeechRules.Context.Learn(paras);
        var model = SpeechRules.Context.Learn(paras, new Dictionary<string, int> { ["Will Turner"] = 1, ["Will"] = 2, ["Callum Nova"] = 1, ["Callum"] = 3, ["Magic"] = 1 });
        // Without it, "Will" looks like the verb; with it, Will is a person, and a one-off "Magic" isn't.
        Assert.Null(SpeechRules.NameOf("Will", guess));
        Assert.Equal("Will", SpeechRules.NameOf("Will", model));
        Assert.Null(SpeechRules.NameOf("Magic", model));
        Assert.Equal("Callum", SpeechRules.NameOf("Nova", model));
        Assert.Equal(["Will", "Callum"], SpeechRules.ResolveBook([paras], new Dictionary<string, int> { ["Will"] = 2, ["Callum"] = 3 }).People.Select(p => p.Name).Order().Reverse());
    }

    [Fact]
    public async Task With_ai_on_the_name_finder_runs_once_and_its_names_are_used()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, Story([["“Hi,” said Will.", "“Hey,” said Magic.", "Will waved."]]), "names.epub");
        await factory.WaitForJobsAsync();
        // AI off: the rules guess, and the name finder doesn't run.
        await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/speakers", Json);
        await factory.WaitForJobsAsync();
        Assert.Equal(0, factory.Names.Runs);

        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        factory.Names.Found = new() { ["Will"] = 2 };
        await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/speakers", Json);
        await factory.WaitForJobsAsync();
        var got = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/speakers", Json);
        await factory.WaitForJobsAsync();
        Assert.Equal(1, factory.Names.Runs);
        Assert.Equal(["Will"], got.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Starting_over_forgets_what_was_found_and_finds_it_again()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer, AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var id = await JobTests.Add(admin, Story([["“Hi,” said Will.", "Will waved."]]), "reset.epub");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        await admin.GetAsync($"/api/books/{id}/speakers");
        await factory.WaitForJobsAsync();
        Assert.Equal(1, factory.Names.Runs);
        var cast = new { enabled = true, scan = new Dictionary<string, int> { ["Will"] = 1, ["Kill"] = 3 }, gender = new Dictionary<string, string> { ["Kill"] = "m" },
            characters = new Dictionary<string, string> { ["Will"] = "k:am_adam" }, fixes = new Dictionary<string, string> { ["abc"] = "Will" }, narrator = "k:af_heart" };
        (await admin.PutAsJsonAsync($"/api/books/{id}/cast", cast)).EnsureSuccessStatusCode();

        // Keep my picks: the scanned list goes, my voice for Will and my fix stay, and the names are found again.
        (await admin.PostAsync($"/api/books/{id}/listen-ai/reset?keep=true", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var kept = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/cast", Json);
        Assert.False(kept.TryGetProperty("scan", out _));
        Assert.False(kept.TryGetProperty("gender", out _));
        Assert.Equal("k:am_adam", kept.GetProperty("characters").GetProperty("Will").GetString());
        Assert.Equal("Will", kept.GetProperty("fixes").GetProperty("abc").GetString());
        Assert.Equal("k:af_heart", kept.GetProperty("narrator").GetString());
        Assert.Equal(2, factory.Names.Runs);

        // Everything: my picks go too.
        (await admin.PostAsync($"/api/books/{id}/listen-ai/reset?keep=false", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var all = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/cast", Json);
        Assert.False(all.TryGetProperty("characters", out _));
        Assert.False(all.TryGetProperty("fixes", out _));
        Assert.Equal(3, factory.Names.Runs);

        // The admin's every-book reset.
        var r = await admin.PostAsync("/api/admin/jobs/reset-speakers", null);
        r.EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        Assert.Equal(4, factory.Names.Runs);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"/api/books/{Guid.NewGuid()}/listen-ai/reset", null)).StatusCode);
    }

    [Fact]
    public void Only_sentences_that_could_name_someone_go_to_the_name_finder()
    {
        var got = OnnxNameFinder.Candidates(["The rain fell. It was cold. Libby sighed. She looked at Nico.", "The rain fell. However, nobody came."]);
        Assert.Equal(["Libby sighed.", "She looked at Nico."], got.Keys.Order());
        // Repeats are read once and counted twice.
        Assert.Equal(2, OnnxNameFinder.Candidates(["Nico ran.", "Nico ran."])["Nico ran."]);
    }

    // From another real book, told in the first person: "I" is the narrator, M-Bot the one asking.
    internal static readonly string[] Jungle =
    [
        "I pulled on a flight jacket and a pair of combat boots. M-Bot hovered up to eye level in his drone, his grabber arms twitching.",
        "“A jungle?” he asked me. To him, the time I’d spent communing with the delver would have passed in an instant. “Um, Spensa, why are we in a jungle?”",
        "“Not sure,” I said, looking up at the canopy.",
        "“That’s not reassuring,” M-Bot said.",
        "“It wasn’t meant to be.”",
        "“Fine,” M-Bot said. “Then I’ll scout ahead.”",
    ];

    [Fact]
    public void First_person_books_and_hyphenated_names()
    {
        var q = SpeechRules.Resolve([.. Jungle]);
        // "I said" is the narrator (""), and every line is placed for sure: none left to guess.
        Assert.Equal(["M-Bot", "M-Bot", "", "M-Bot", "", "M-Bot", "M-Bot"], q.Select(x => x.Speaker));
        Assert.Equal(["beat", "beat", "tag", "tag", "turns", "tag", "tag"], q.Select(x => x.Via));
        // With the name finder's list too, even though it doesn't know "M-Bot": the book uses it like a name.
        var withNames = SpeechRules.Resolve([.. Jungle], null, SpeechRules.Context.Learn(Jungle, new Dictionary<string, int> { ["Spensa"] = 1 }));   // the real model misses "M-Bot"
        Assert.Equal(["M-Bot", "M-Bot", "", "M-Bot", "", "M-Bot", "M-Bot"], withNames.Select(x => x.Speaker));
        // The narrator isn't a character in the list.
        Assert.Equal(["M-Bot"], SpeechRules.ResolveBook([[.. Jungle]]).People.Select(p => p.Name));
    }

    internal static readonly string[] Angry =
    [
        "I set aside my own concerns and focused on how he sounded. When I’d first found M-Bot in the little drone, his speech had been sluggish and slurred—like he’d been on heavy pain meds. But he was speaking clearly now, and quickly, more like his old self.",
        "He buzzed back and forth in front of me like he was pacing. “I don’t care anymore if the emotions are fake. I don’t care that my routines simulate them. I am angry, Spensa! You abandoned me on Starsight!”",
        "“I had to,” I said. “I had to help Detritus!”",
        "“They ripped my ship apart!” he said, zipping the other direction.",
    ];

    [Fact]
    public void A_he_or_she_action_before_the_quote_points_back_to_the_last_named()
    {
        var q = SpeechRules.Resolve([.. Jungle, .. Angry]);
        var tail = q.Skip(q.Count - 5).Select(x => $"{x.Speaker}|{x.Via}").ToList();
        Assert.Equal(["M-Bot", "", "", "M-Bot"], tail.Skip(1).Select(t => t.Split('|')[0]));
    }

    private static string Who(params string[] paras) => string.Join(" / ", SpeechRules.Resolve([.. paras]).Select(q => $"{q.Speaker ?? "?"}:{q.Via}"));

    [Fact]
    public void An_action_right_after_a_finished_line_names_the_speaker()
    {
        Assert.Equal("Tom:tag / Martha:beat", Who("“Ready?” asked Tom, looking at Martha.", "“Almost.” Martha tied her boots."));
        // Someone not answering is the listener, not the speaker.
        Assert.StartsWith("Tom:tag / Martha:tag / Tom:", Who("“Ready?” asked Tom.", "“No,” said Martha.", "“Are you coming or not?” Martha didn’t answer."));
        // He or she after the line, with only one person it could be.
        Assert.Equal("Martha:tag / Martha:pronoun", Who("Martha looked up. “Late again,” said Martha.", "The kettle boiled over.", "“Typical.” She wiped her hands."));
    }

    [Fact]
    public void A_speech_over_several_paragraphs_stays_with_one_speaker()
    {
        var got = Who(
            "“It began in winter,” said Tom. “We had no wood and less food.",
            "“By spring it was worse. Nobody came.",
            "“And then the river rose.”",
            "“What did you do?” asked Martha.",
            "“We left.”");
        Assert.Equal("Tom:tag / Tom:tag / Tom:continued / Tom:continued / Martha:tag / Tom:nearby", got);
        // Known only at the end: the earlier paragraphs are the same person's too.
        Assert.Equal("Tom:turns / Tom:tag", Who("“It began in winter. We had no wood.", "“Nobody came,” said Tom."));
    }

    [Fact]
    public void Voices_that_are_not_named_characters_break_the_turns()
    {
        var got = Who("“Ready?” asked Tom.", "“Almost,” said Martha.", "“Halt!” the guard shouted.", "“Run.”", "“Stop them!” cried a voice from the wall.");
        Assert.Equal("Tom:tag / Martha:tag / ?: / ?: / ?:", got);
        // Three people: nobody can tell whose the bare line is.
        Assert.Matches("(\\?:|:nearby)$", Who("“One,” said Tom.", "“Two,” said Martha.", "“Three,” said Lily.", "“Four.”"));
    }

    [Fact]
    public void Quoted_words_writing_and_thoughts_are_not_turns()
    {
        // Quoted words and a note are the narrator's (""), and the back-and-forth carries on around them.
        var got = Who(
            "“Ready?” asked Tom.",
            "“Almost,” said Martha.",
            "The so-called “experts” had been wrong before.",
            "The note read, “Gone to the mill.”",
            "“Now?”",
            "“Idiot,” Martha thought.",
            "“Yes.”");
        Assert.Equal("Tom:tag / Martha:tag / :words / :written / Tom:turns / Martha:tag / Martha:nearby", got);
        // A line that only looks short is still speech.
        Assert.Equal("Tom:tag / Martha:tag / Tom:turns", Who("“Ready?” asked Tom.", "“Almost,” said Martha.", "“Good”"));
        // "thought about it" isn't a thought tag.
        Assert.Equal("?:", Who("“We should go.” Tom thought about it for a long while."));
    }

    [Fact]
    public void Two_men_and_a_he_stay_unsure_but_a_woman_and_a_she_do_not()
    {
        string[] scene =
        [
            "Tom rubbed his eyes as he sat. Ron shook his head; he was tired. Martha folded her arms, and she waited.",
            "“One,” said Tom.", "“Two,” said Ron.", "“Three,” said Martha.",
            "“Four,” he said.",
            "“Five,” she said.",
        ];
        var q = SpeechRules.Resolve([.. scene]);
        Assert.NotEqual("pronoun", q[3].Via);                      // Tom or Ron: a guess at best
        Assert.Equal(("Martha", "pronoun"), (q[4].Speaker, q[4].Via));   // the only "she" here
    }

    [Fact]
    public void The_same_words_from_different_people_are_told_apart_by_what_came_before()
    {
        var found = SpeechRules.ResolveBook(
        [[
            "“Ready?” asked Tom.",
            "“Yes,” said Martha.",
            "“Sure?” asked Martha.",
            "“Yes,” said Tom.",
            "“Good,” said Martha.",
        ]]);
        string yes = Dialogue.Key("“Yes,”"), ready = Dialogue.Key("“Ready?”"), sure = Dialogue.Key("“Sure?”");
        // "Yes," has two answers, so it's only known in its place; "Good," has one.
        Assert.False(found.Lines.ContainsKey(yes));
        Assert.Equal("Martha", found.Context[SpeechRules.ContextKey(yes, ready)][0]);
        Assert.Equal("Tom", found.Context[SpeechRules.ContextKey(yes, sure)][0]);
        Assert.Equal("Martha", found.Lines[Dialogue.Key("“Good,”")][0]);
        Assert.Equal("Tom", found.Lines[ready][0]);
        // Said by Tom once and by nobody we know another time: not safe by the words alone.
        var mixed = SpeechRules.ResolveBook([["“No,” said Tom.", new string('x', 300), "“No,” the guard said."]]);
        Assert.False(mixed.Lines.ContainsKey(Dialogue.Key("“No,”")));
        Assert.Equal("Tom", mixed.Context[SpeechRules.ContextKey(Dialogue.Key("“No,”"), null)][0]);
    }

    [Fact]
    public void Surnames_shared_by_a_family_stay_unlinked()
    {
        var ctx = SpeechRules.Context.Learn(["Ron Weasley ate.", "Ginny Weasley laughed.", "Ron ran. Ginny ran. Ron sat. Ginny sat."]);
        Assert.Equal("Weasley", ctx.Canon("Weasley"));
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

    private static byte[] Story(string[][]? chapters = null)
    {
        chapters ??=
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

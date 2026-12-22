using System.Text.Json;
using System.Text.Json.Serialization;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public enum RuleField { Tag, Author, Series, Title, Format, Rating, Status, Added, Year, Pages, Owner, About }

public enum RuleOp
{
    Is, IsNot, Contains, AtLeast, AtMost,
    /// <summary>In the last so many days.</summary>
    Within,
    /// <summary>More than so many days ago.</summary>
    Before,
    /// <summary>Subjects only: a wider or narrower net than <see cref="Is"/>.</summary>
    Loosely, Closely,
}

public record ShelfRule(RuleField Field, RuleOp Op, string Value);

/// <summary>What a smart shelf holds: books that fit all of the rules, or any of them.</summary>
public record ShelfRules(bool Any, IReadOnlyList<ShelfRule> Rules)
{
    public const int MaxRules = 12;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>The comparisons each field allows.</summary>
    private static readonly Dictionary<RuleField, RuleOp[]> Ops = new()
    {
        [RuleField.Tag] = [RuleOp.Is, RuleOp.IsNot],
        [RuleField.Author] = [RuleOp.Contains, RuleOp.IsNot],
        [RuleField.Series] = [RuleOp.Is, RuleOp.IsNot],
        [RuleField.Title] = [RuleOp.Contains],
        [RuleField.Format] = [RuleOp.Is, RuleOp.IsNot],
        [RuleField.Rating] = [RuleOp.AtLeast, RuleOp.AtMost, RuleOp.Is],
        [RuleField.Status] = [RuleOp.Is, RuleOp.IsNot],
        [RuleField.Added] = [RuleOp.Within, RuleOp.Before],
        [RuleField.Year] = [RuleOp.AtLeast, RuleOp.AtMost],
        [RuleField.Pages] = [RuleOp.AtLeast, RuleOp.AtMost],
        [RuleField.Owner] = [RuleOp.Is],
        [RuleField.About] = [RuleOp.Is, RuleOp.Loosely, RuleOp.Closely],
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ShelfRules? FromJson(string? json)
    {
        if (json is null) return null;
        // Rules this version can't read give an empty shelf, never a broken page.
        try { return JsonSerializer.Deserialize<ShelfRules>(json, Json) is { Rules: not null } r ? r : new ShelfRules(false, []); }
        catch (JsonException) { return new ShelfRules(false, []); }
    }

    /// <summary>Tidies the rules, or says what's wrong with them.</summary>
    public static (ShelfRules? Rules, string? Error) Clean(ShelfRules input)
    {
        if (input.Rules is null || input.Rules.Count == 0) return (null, "Add at least one rule.");
        if (input.Rules.Count > MaxRules) return (null, $"A shelf can have up to {MaxRules} rules.");
        var rules = new List<ShelfRule>();
        foreach (var r in input.Rules)
        {
            if (r is null || !Ops.TryGetValue(r.Field, out var ops) || !ops.Contains(r.Op)) return (null, "That rule doesn't make sense.");
            var value = Text.Truncate(Text.Clean(r.Value), 200);
            if (value is null) return (null, "Fill in every rule, or remove the empty ones.");
            var ok = r.Field switch
            {
                RuleField.Format => Enum.TryParse<BookFormat>(value, true, out var f) && Enum.IsDefined(f),
                RuleField.Status => Enum.TryParse<ReadStatus>(value, true, out var s) && Enum.IsDefined(s),
                RuleField.Owner => value is "mine" or "shared",
                RuleField.Rating => int.TryParse(value, out var n) && n is >= 0 and <= 5,
                RuleField.Added or RuleField.Pages => int.TryParse(value, out var n) && n is > 0 and <= 100_000,
                RuleField.Year => int.TryParse(value, out var n) && n is > -5000 and < 3000,
                _ => true,
            };
            if (!ok) return (null, $"\"{value}\" doesn't work for that rule.");
            rules.Add(r with { Value = value });
        }
        return (new ShelfRules(input.Any, rules.Distinct().ToList()), null);
    }

    /// <summary>Whether a book fits. <paramref name="about"/> answers the "about a subject" rules.</summary>
    public bool Matches(BookDto book, DateTimeOffset now, Func<ShelfRule, Guid, bool> about)
    {
        if (Rules.Count == 0) return false;
        bool Fits(ShelfRule r) => r.Field == RuleField.About ? about(r, book.Id) : Fits1(r, book, now);
        return Any ? Rules.Any(Fits) : Rules.All(Fits);
    }

    private static bool Fits1(ShelfRule r, BookDto b, DateTimeOffset now)
    {
        bool Same(string? a) => string.Equals(a, r.Value, StringComparison.OrdinalIgnoreCase);
        bool Has(string? a) => a?.Contains(r.Value, StringComparison.OrdinalIgnoreCase) ?? false;
        var number = int.TryParse(r.Value, out var n) ? n : 0;
        bool Compare(int? x) => x is { } v && (r.Op == RuleOp.AtLeast ? v >= number : r.Op == RuleOp.AtMost ? v <= number : v == number);
        var not = r.Op == RuleOp.IsNot;
        return r.Field switch
        {
            RuleField.Tag => b.Tags.Any(Same) != not,
            RuleField.Author => Has(b.Authors) != not,
            RuleField.Series => Same(b.Series) != not,
            RuleField.Title => Has(b.Title),
            RuleField.Format => Same(b.Format.ToString()) != not,
            RuleField.Status => Same(b.Status.ToString()) != not,
            // "Is 0" means not rated yet; "at most" leaves unrated books out.
            RuleField.Rating => r.Op == RuleOp.Is && number == 0 ? b.Rating is null : Compare(b.Rating),
            RuleField.Added => now - b.AddedAt <= TimeSpan.FromDays(number) != (r.Op == RuleOp.Before),
            RuleField.Year => Compare(b.PublishedYear),
            RuleField.Pages => Compare(b.PageCount),
            RuleField.Owner => b.Mine == (r.Value == "mine"),
            _ => false,
        };
    }

    /// <summary>The rules in words, e.g. "Science fiction · 4 stars or more · unread".</summary>
    public string Describe() => string.Join(Any ? " or " : " · ", Rules.Select(Describe));

    private static string Describe(ShelfRule r)
    {
        var not = r.Op == RuleOp.IsNot ? "not " : "";
        return r.Field switch
        {
            RuleField.Tag => $"{not}tagged {r.Value}",
            RuleField.Author => $"{not}by {r.Value}",
            RuleField.Series => $"{not}in the {r.Value} series",
            RuleField.Title => $"title has “{r.Value}”",
            RuleField.Format => not + r.Value.ToUpperInvariant(),
            RuleField.Status => not + r.Value.ToLowerInvariant() switch { "reading" => "being read", var s => s },
            RuleField.Rating when r.Value == "0" => "not rated",
            RuleField.Rating => $"{r.Value} star{(r.Value == "1" ? "" : "s")}{Bound(r.Op, " or more", " or fewer")}",
            RuleField.Added => r.Op == RuleOp.Within ? $"added in the last {Days(r.Value)}" : $"added over {Days(r.Value)} ago",
            RuleField.Year => $"published {Bound(r.Op, "from", "up to")} {r.Value}",
            RuleField.Pages => $"{Bound(r.Op, "at least", "up to")} {r.Value} pages",
            RuleField.Owner => r.Value == "mine" ? "my own books" : "shared with me",
            RuleField.About => $"{(r.Op == RuleOp.Loosely ? "loosely " : r.Op == RuleOp.Closely ? "closely " : "")}about {r.Value}",
            _ => "",
        };
        static string Bound(RuleOp op, string least, string most) => op == RuleOp.AtLeast ? least : op == RuleOp.AtMost ? most : "";
        static string Days(string value) => value == "1" ? "day" : $"{value} days";
    }
}

/// <summary>What the rules find now, and a note when part of them couldn't be answered yet.</summary>
public record SmartMatch(HashSet<Guid> BookIds, string? Note);

/// <summary>Works out which books belong on a smart shelf. Nothing is stored: the shelf is right the moment a book changes.</summary>
public class SmartShelves(AiSettings ai, Subjects subjects, BookVectors vectors)
{
    public async Task<SmartMatch> MatchAsync(ShelfRules rules, IReadOnlyCollection<BookDto> library, CancellationToken ct = default)
    {
        string? note = null;
        var about = new Dictionary<ShelfRule, IReadOnlySet<Guid>>();
        var asked = rules.Rules.Where(r => r.Field == RuleField.About).ToList();
        if (asked.Count > 0)
        {
            var config = await ai.GetAsync();
            if (!config.EmbedReady) note = "Rules about a subject need the local AI search model. An admin can turn AI on in Server admin.";
            else
                try
                {
                    foreach (var r in asked) about[r] = await subjects.BooksAboutAsync(config.EmbedModelName, r.Value, r.Op, ct);
                    var waiting = await vectors.QueueMissingAsync(config.EmbedModelName, library, ct);
                    if (waiting > 0) note = $"Folio is still reading {waiting} {(waiting == 1 ? "book" : "books")} to learn what {(waiting == 1 ? "it's" : "they're")} about.";
                }
                catch (AiNotReadyException ex) { note = ex.Message; }
        }
        var now = DateTimeOffset.UtcNow;
        var ids = library.Where(b => rules.Matches(b, now, (r, id) => about.TryGetValue(r, out var hits) && hits.Contains(id))).Select(b => b.Id).ToHashSet();
        return new SmartMatch(ids, note);
    }
}

/// <summary>Keeps book vectors complete: lines up reading for books that have none.</summary>
public class BookVectors(ApplicationDbContext db, VectorIndex index, JobQueue queue)
{
    /// <summary>How many of these books have no vector yet. Those not tried in the last day are queued.</summary>
    public async Task<int> QueueMissingAsync(string model, IEnumerable<BookDto> books, CancellationToken ct)
    {
        var have = await index.EmbeddedAsync(model, ct);
        var missing = books.Where(b => b.Format != BookFormat.Cbz && !have.Contains(b.Id)).Select(b => b.Id).ToList();
        if (missing.Count == 0) return 0;
        // One query, however many are missing; a book that failed isn't queued again on every page view.
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        var tried = (await db.Jobs.Where(j => j.Kind == JobKinds.Embed && j.BookId != null
                && (j.CreatedAt > since || j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .Select(j => new { j.BookId, j.Status }).ToListAsync(ct)).ToLookup(j => j.BookId!.Value, j => j.Status);
        foreach (var id in missing.Where(id => !tried.Contains(id)).Take(200)) await queue.EnqueueAsync(JobKinds.Embed, id, priority: JobQueue.Low);
        // Books whose reading failed aren't "still being read".
        return missing.Count(id => !tried.Contains(id) || tried[id].Any(s => s is JobStatus.Queued or JobStatus.Running));
    }
}

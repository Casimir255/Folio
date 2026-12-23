using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>A row the reader placed on their home page. Key is one of <see cref="HomePage.Kinds"/>, or "shelf:" and a shelf's id.</summary>
public record HomeRowChoice(string Key, bool On = true);

public record HomeRow(string Key, string Title, IReadOnlyList<BookDto> Books, string? Link = null, string? Hint = null);

/// <summary>The rows of the home page: what to pick up again, what comes next, and books worth another look.</summary>
public class HomePage(ApplicationDbContext db, Library library, ShelfQueries shelves, AiSettings ai, VectorIndex vectors, TimeProvider clock, ILogger<HomePage> logger)
{
    public const string Continue = "continue", Next = "next", Added = "added", Because = "because", Forgotten = "forgotten", Shelf = "shelf:";
    public const int RowLength = 20, MostRows = 40;
    /// <summary>A book left alone this long moves from "Continue reading" to "Forgotten books".</summary>
    private const int ForgottenDays = 30;

    /// <summary>The built-in rows in their starting order, as they are called in the list for changing them.</summary>
    public static readonly (string Key, string Name)[] Kinds =
        [(Continue, "Continue reading"), (Next, "Next in series"), (Added, "Recently added"), (Because, "Because you liked…"), (Forgotten, "Forgotten books")];

    /// <summary>Every row the reader can have, in their order: rows new to Folio come last, shelves that are gone drop out.</summary>
    public async Task<List<HomeRowChoice>> ChoicesAsync(string userId, IReadOnlyCollection<Guid> shelfIds)
    {
        var json = await db.UserPreferences.Where(p => p.UserId == userId).Select(p => p.HomeJson).FirstOrDefaultAsync();
        List<HomeRowChoice> saved = [];
        try { if (json is not null) saved = JsonSerializer.Deserialize<List<HomeRowChoice>>(json) ?? []; }
        catch (JsonException) { } // start over with the usual rows
        return Tidy(saved, shelfIds);
    }

    private static List<HomeRowChoice> Tidy(IEnumerable<HomeRowChoice> rows, IReadOnlyCollection<Guid> shelfIds)
    {
        var list = rows.Where(r => Kinds.Any(k => k.Key == r.Key) || ShelfId(r.Key) is { } id && shelfIds.Contains(id)).DistinctBy(r => r.Key).Take(MostRows).ToList();
        list.AddRange(Kinds.Where(k => list.All(r => r.Key != k.Key)).Select(k => new HomeRowChoice(k.Key)));
        return list;
    }

    public async Task SaveAsync(string userId, IEnumerable<HomeRowChoice> rows)
    {
        var mine = await db.Shelves.Where(s => s.OwnerId == userId).Select(s => s.Id).ToListAsync();
        var pref = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId);
        if (pref is null) db.UserPreferences.Add(pref = new UserPreference { UserId = userId });
        pref.HomeJson = JsonSerializer.Serialize(Tidy(rows, mine));
        await db.SaveChangesAsync();
    }

    private static Guid? ShelfId(string key) => key.StartsWith(Shelf) && Guid.TryParse(key[Shelf.Length..], out var id) ? id : null;

    public async Task<(List<HomeRow> Rows, List<HomeRowChoice> Choices, List<ShelfDto> Shelves, int Total)> LoadAsync(string userId, CancellationToken ct = default)
    {
        var books = await library.ListAsync(userId);
        var myShelves = await shelves.ListAsync(userId, books);
        var choices = await ChoicesAsync(userId, myShelves.Select(s => s.Id).ToList());
        var rows = new List<HomeRow>();
        var now = clock.GetUtcNow();
        foreach (var choice in choices.Where(c => c.On))
        {
            switch (choice.Key)
            {
                case Continue: rows.Add(new(Continue, "Continue reading", Reading(books, now), "/library?status=Reading&sort=Recent")); break;
                case Next: rows.Add(new(Next, "Next in series", NextInSeries(books), "/series")); break;
                case Added: rows.Add(new(Added, "Recently added", books.OrderByDescending(b => b.AddedAt).Take(RowLength).ToList(), "/library")); break;
                case Because: rows.AddRange(await BecauseAsync(books, now, ct)); break;
                case Forgotten: rows.Add(new(Forgotten, "Forgotten books", ForgottenBooks(books, now), Hint: "Started and left, or waiting a long while. A new pick every day.")); break;
                default:
                    if (myShelves.FirstOrDefault(s => s.Id == ShelfId(choice.Key)) is not { } shelf) break;
                    var byId = books.ToDictionary(b => b.Id);
                    rows.Add(new(choice.Key, shelf.Name, shelf.BookIds.Where(byId.ContainsKey).Select(id => byId[id]).Take(RowLength).ToList(), $"/shelves/{shelf.Id}"));
                    break;
            }
        }
        return (rows.Where(r => r.Books.Count > 0).ToList(), choices, myShelves, books.Count);
    }

    /// <summary>Books being read, latest first. The latest one always shows, however long ago it was.</summary>
    private static List<BookDto> Reading(List<BookDto> books, DateTimeOffset now)
    {
        var reading = books.Where(b => b.Status == ReadStatus.Reading).OrderByDescending(b => b.LastReadAt).ToList();
        return reading.Where((b, i) => i == 0 || now - b.LastReadAt < TimeSpan.FromDays(ForgottenDays)).Take(RowLength).ToList();
    }

    /// <summary>For each series with a finished book and none being read: the one that comes next. The series read last comes first.</summary>
    private static List<BookDto> NextInSeries(List<BookDto> books) =>
        SeriesService.Group(books).Where(g => g.Books.Any(b => b.Status == ReadStatus.Finished) && g.Books.All(b => b.Status != ReadStatus.Reading))
            .Select(g => (Next: SeriesService.NextUp(g.Books), Last: g.Books.Max(b => b.LastReadAt)))
            .Where(x => x.Next is not null).OrderByDescending(x => x.Last).Select(x => x.Next!).Take(RowLength).ToList();

    private static List<BookDto> ForgottenBooks(List<BookDto> books, DateTimeOffset now)
    {
        var showing = Reading(books, now).Select(b => b.Id).ToHashSet();
        var left = books.Where(b => b.Status == ReadStatus.Reading && !showing.Contains(b.Id));
        var waiting = books.Where(b => b.Status == ReadStatus.Unread && now - b.AddedAt > TimeSpan.FromDays(ForgottenDays * 3));
        return left.Concat(waiting).OrderBy(b => Shuffle(b.Id, now)).Take(12).ToList();
    }

    /// <summary>The same mix all day, a new one tomorrow.</summary>
    private static uint Shuffle(Guid id, DateTimeOffset now) => (uint)(id.GetHashCode() ^ (int)(now.UtcTicks / TimeSpan.TicksPerDay)) * 2654435761u;

    /// <summary>Up to two rows of unread books like one the reader loved: rated four stars or more, or else finished lately.</summary>
    private async Task<List<HomeRow>> BecauseAsync(List<BookDto> books, DateTimeOffset now, CancellationToken ct)
    {
        var unread = books.Where(b => b.Status == ReadStatus.Unread).ToList();
        // A rating belongs to the book's owner, so on a shared book it doesn't say this reader liked it.
        var liked = books.Where(b => b.Mine && b.Rating >= 4 && b.Status != ReadStatus.Unread).OrderBy(b => Shuffle(b.Id, now)).ToList();
        var finished = books.Where(b => b.Status == ReadStatus.Finished && !(b.Mine && b.Rating < 3)).OrderByDescending(b => b.LastReadAt).Take(5);
        var rows = new List<HomeRow>();
        var used = new HashSet<Guid>();
        foreach (var seed in liked.Take(6).Concat(finished).DistinctBy(b => b.Id))
        {
            // The rest of its own series is what "Next in series" is for.
            var candidates = unread.Where(b => !used.Contains(b.Id) && (seed.Series is null || b.Series is null || SeriesService.KeyOf(b.Series) != SeriesService.KeyOf(seed.Series))).ToList();
            var like = await LikeAsync(seed, candidates, books, ct);
            if (like.Count < 2) continue;
            used.UnionWith(like.Select(b => b.Id));
            var loved = seed is { Mine: true, Rating: >= 4 };
            rows.Add(new($"{Because}:{seed.Id}", $"Because you {(loved ? "liked" : "read")} {seed.Title}", like, $"/books/{seed.Id}"));
            if (rows.Count == 2) break;
        }
        return rows;
    }

    /// <summary>Books like this one: by meaning when the local search model has read it, or else by shared authors and tags.</summary>
    private async Task<List<BookDto>> LikeAsync(BookDto seed, List<BookDto> candidates, List<BookDto> all, CancellationToken ct)
    {
        if (candidates.Count == 0) return [];
        var byId = candidates.ToDictionary(b => b.Id);
        var config = await ai.GetAsync();
        if (config.EmbedReady)
        {
            try
            {
                // In a small library even the closest books can have little in common: at most the nearest third.
                var similar = await vectors.SimilarAsync(config.EmbedModelName, seed.Id, byId.Keys, Math.Clamp(candidates.Count / 3, 3, 12), ct);
                if (similar.Count > 0) return similar.Select(s => byId[s.BookId]).ToList();
            }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Couldn't look for books like {Title}", seed.Title); }
        }
        // A tag on every book says nothing; a rare one says a lot.
        var spread = all.SelectMany(b => b.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Math.Log((all.Count + 1.0) / g.Count()), StringComparer.OrdinalIgnoreCase);
        var authors = SeriesService.AuthorsOf(seed).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Select(b => (Book: b, Score: b.Tags.Intersect(seed.Tags, StringComparer.OrdinalIgnoreCase).Sum(t => spread[t]) + (SeriesService.AuthorsOf(b).Any(authors.Contains) ? 2 : 0)))
            .Where(x => x.Score > 0.3).OrderByDescending(x => x.Score).ThenByDescending(x => x.Book.AddedAt).Take(12).Select(x => x.Book).ToList();
    }
}

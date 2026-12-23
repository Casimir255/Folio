using System.Globalization;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>One place in a series: a book you have, or one that is missing (with what Open Library knows about it, if it was asked).</summary>
public record SeriesEntry(double? Number, BookDto? Book, string? Title = null, int? Year = null, long? CoverId = null, string? Key = null)
{
    public string? CoverUrl => CoverId is { } id ? $"https://covers.openlibrary.org/b/id/{id}-M.jpg" : null;
}

public record SeriesView(string Name, IReadOnlyList<string> Authors, IReadOnlyList<SeriesEntry> Entries, BookDto? Next, DateTimeOffset? CheckedAt, bool Listed)
{
    public IReadOnlyList<BookDto> Books { get; } = Entries.Where(e => e.Book is not null).Select(e => e.Book!).ToList();
    public int Finished => Books.Count(b => b.Status == ReadStatus.Finished);
    public int Missing => Entries.Count(e => e.Book is null);
    /// <summary>How far through the books you have, counting the one you are in.</summary>
    public double Percent => Books.Count == 0 ? 0 : Books.Sum(b => b.Status == ReadStatus.Finished ? 1 : b.Percent) / Books.Count;
    public DateTimeOffset? LastReadAt => Books.Max(b => b.LastReadAt);
    /// <summary>The missing numbers in words: "3, 7–12".</summary>
    public string MissingText => SeriesService.Ranges(Entries.Where(e => e.Book is null).Select(e => e.Number).OfType<double>());
}

public record AuthorView(string Name, IReadOnlyList<BookDto> Books)
{
    public int Finished => Books.Count(b => b.Status == ReadStatus.Finished);
}

/// <summary>The library by series and by author, worked out from the books' own details.</summary>
public class SeriesService(ApplicationDbContext db, Library library, OpenLibraryClient openLibrary)
{
    /// <summary>A gap this long is more likely an odd number on one book (a year, an issue number) than a hundred missing books.</summary>
    private const int MostGaps = 200;

    public static string KeyOf(string name) => string.Join(' ', name.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static IReadOnlyList<string> AuthorsOf(BookDto book) =>
        (book.Authors ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<List<SeriesView>> ListAsync(string userId)
    {
        var groups = Group(await library.ListAsync(userId));
        var found = await db.SeriesInfos.AsNoTracking().ToDictionaryAsync(s => s.Key);
        return groups.Select(g => View(g.Name, g.Books, found.GetValueOrDefault(KeyOf(g.Name))))
            .OrderBy(s => Text.SortTitle(s.Name), StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<SeriesView?> GetAsync(string userId, string name)
    {
        var key = KeyOf(name);
        var group = Group(await library.ListAsync(userId)).FirstOrDefault(g => KeyOf(g.Name) == key);
        return group.Books is null ? null : View(group.Name, group.Books, await db.SeriesInfos.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key));
    }

    public async Task<List<AuthorView>> AuthorsAsync(string userId) =>
        (await library.ListAsync(userId)).SelectMany(b => AuthorsOf(b).Select(a => (Author: a, Book: b)))
            .GroupBy(x => x.Author, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AuthorView(g.First().Author, InOrder(g.Select(x => x.Book)).ToList()))
            .OrderBy(a => Library.AuthorSortKey(a.Name), StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Asks Open Library which books the series has, and keeps the answer. Throws when Open Library can't be reached.</summary>
    public async Task<SeriesView?> CheckAsync(string userId, string name, CancellationToken ct)
    {
        if (await GetAsync(userId, name) is not { } series) return null;
        var works = await openLibrary.SeriesAsync(series.Name, series.Authors.FirstOrDefault(), ct);
        var key = KeyOf(series.Name);
        var info = await db.SeriesInfos.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (info is null) db.SeriesInfos.Add(info = new SeriesInfo { Key = key, Json = "[]" });
        info.Json = JsonSerializer.Serialize(works);
        info.CheckedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return await GetAsync(userId, name);
    }

    private static List<(string Name, List<BookDto> Books)> Group(IEnumerable<BookDto> books) =>
        books.Where(b => !string.IsNullOrWhiteSpace(b.Series)).GroupBy(b => KeyOf(b.Series!))
            // The spelling most of the books use.
            .Select(g => (g.GroupBy(b => b.Series!.Trim()).OrderByDescending(n => n.Count()).First().Key, InOrder(g).ToList())).ToList();

    private static IEnumerable<BookDto> InOrder(IEnumerable<BookDto> books) =>
        books.OrderBy(b => b.SeriesIndex ?? double.MaxValue).ThenBy(b => b.PublishedYear ?? int.MaxValue).ThenBy(b => b.SortTitle ?? b.Title, StringComparer.OrdinalIgnoreCase);

    public static SeriesView View(string name, List<BookDto> books, SeriesInfo? info)
    {
        var entries = books.Select(b => new SeriesEntry(b.SeriesIndex, b)).ToList();
        var have = books.Select(b => b.SeriesIndex).OfType<double>().ToHashSet();
        var titles = books.Select(b => LibraryTools.Key(b.Title, null)).ToHashSet();
        var works = info is null ? [] : JsonSerializer.Deserialize<List<SeriesWork>>(info.Json) ?? [];

        // What Open Library lists and you don't have, by number or by title.
        foreach (var w in works.Where(w => !have.Contains(w.Position) && !titles.Contains(LibraryTools.Key(w.Title, null))))
        {
            entries.Add(new SeriesEntry(w.Position, null, w.Title, w.Year, w.CoverId, w.Key));
            have.Add(w.Position);
        }
        // Numbers skipped between the books you do have. Known without asking anyone.
        var owned = books.Select(b => b.SeriesIndex).OfType<double>().ToList();
        // A book you have under a title Open Library numbers, but without a number of its own, fills that place.
        var placed = works.Where(w => titles.Contains(LibraryTools.Key(w.Title, null))).Select(w => w.Position).ToHashSet();
        if (owned.Count > 0 && owned.Max() is var last and <= int.MaxValue)
        {
            var gaps = new List<double>();
            for (var n = 1; n < last && gaps.Count <= MostGaps; n++)
                if (!have.Contains(n) && !placed.Contains(n)) gaps.Add(n);
            if (gaps.Count <= MostGaps) entries.AddRange(gaps.Select(n => new SeriesEntry(n, null)));
        }

        var ordered = entries.OrderBy(e => e.Number ?? double.MaxValue).ToList(); // books without a number keep their order, at the end
        var authors = books.SelectMany(AuthorsOf).GroupBy(a => a, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.First()).ToList();
        return new SeriesView(name, authors, ordered, NextUp(books), info?.CheckedAt, works.Count > 0);
    }

    /// <summary>
    /// The book to read next: the one you're in, or else the first unread one after the last you finished.
    /// Null when nothing is left. Books must be in series order.
    /// </summary>
    public static BookDto? NextUp(IReadOnlyList<BookDto> books)
    {
        if (books.Where(b => b.Status == ReadStatus.Reading).MaxBy(b => b.LastReadAt) is { } current) return current;
        var last = -1;
        for (var i = 0; i < books.Count; i++) if (books[i].Status == ReadStatus.Finished) last = i;
        return books.Skip(last + 1).FirstOrDefault(b => b.Status == ReadStatus.Unread) ?? books.FirstOrDefault(b => b.Status == ReadStatus.Unread);
    }

    /// <summary>1, 2, 3, 7 as "1–3, 7".</summary>
    public static string Ranges(IEnumerable<double> numbers)
    {
        var parts = new List<(double From, double To)>();
        foreach (var n in numbers.Distinct().Order())
            if (parts.Count > 0 && n == parts[^1].To + 1) parts[^1] = (parts[^1].From, n);
            else parts.Add((n, n));
        static string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
        return string.Join(", ", parts.Select(p => p.From == p.To ? F(p.From) : p.To == p.From + 1 ? $"{F(p.From)}, {F(p.To)}" : $"{F(p.From)}–{F(p.To)}"));
    }
}

using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public record BookDto(
    Guid Id, BookFormat Format, string Title, string? SortTitle, string? Authors, string? Description,
    string? Publisher, string? Language, string? Series, double? SeriesIndex, string? Isbn, int? PublishedYear,
    int? Rating, int? PageCount, long FileSize, bool HasCover, DateTimeOffset AddedAt,
    double Percent, DateTimeOffset? LastReadAt, IReadOnlyList<string> Tags, IReadOnlyList<Guid> ShelfIds,
    bool Shared = false, bool Mine = true, string? SharedBy = null, bool InFolder = false)
{
    public ReadStatus Status => Percent >= 0.99 ? ReadStatus.Finished : LastReadAt is null ? ReadStatus.Unread : ReadStatus.Reading;
    public string SeriesLabel => Series is null ? "" : SeriesIndex is { } i ? $"{Series} #{i:0.##}" : Series;
}

public enum ReadStatus { Unread, Reading, Finished }

public enum LibrarySort { Added, Title, Author, Series, Recent, Progress, Rating }

/// <summary>Library queries shared by the API and the pages.</summary>
public class Library(ApplicationDbContext db)
{
    public IQueryable<BookDto> Query(string userId, Guid? id = null) =>
        db.Books.Where(b => (b.OwnerId == userId || b.Shared) && (id == null || b.Id == id)).Select(b => new BookDto(
            b.Id, b.Format, b.Title, b.SortTitle, b.Authors, b.Description, b.Publisher, b.Language,
            b.Series, b.SeriesIndex, b.Isbn, b.PublishedYear, b.Rating, b.PageCount, b.FileSize,
            b.CoverContentType != null, b.AddedAt,
            b.Progress.Where(p => p.UserId == userId).Select(p => p.Percent).FirstOrDefault(),
            b.Progress.Where(p => p.UserId == userId).Select(p => (DateTimeOffset?)p.UpdatedAt).FirstOrDefault(),
            b.Tags.OrderBy(t => t.Name).Select(t => t.Name).ToList(),
            b.Shelves.Where(s => s.Shelf!.OwnerId == userId && !s.Excluded).Select(s => s.ShelfId).ToList(),
            b.Shared, b.OwnerId == userId,
            b.OwnerId == userId ? null : db.Users.Where(u => u.Id == b.OwnerId).Select(u => u.UserName).FirstOrDefault(),
            b.LinkedPath != null));

    public Task<BookDto?> GetAsync(string userId, Guid id) => Query(userId, id).AsSplitQuery().FirstOrDefaultAsync();

    public async Task<List<BookDto>> ListAsync(string userId, string? q = null, string? tag = null, ReadStatus? status = null,
        LibrarySort sort = LibrarySort.Added, bool descending = false, bool? mine = null)
    {
        var books = await Query(userId).AsSplitQuery().ToListAsync();
        IEnumerable<BookDto> result = books;
        if (mine is { } m) result = result.Where(b => b.Mine == m);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            result = result.Where(b => terms.All(t =>
                b.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                (b.Authors?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (b.Series?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false) ||
                b.Tags.Any(x => x.Contains(t, StringComparison.OrdinalIgnoreCase))));
        }
        if (!string.IsNullOrWhiteSpace(tag)) result = result.Where(b => b.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
        if (status is { } s) result = result.Where(b => b.Status == s);
        return Sort(result, sort, descending).ToList();
    }

    public static IEnumerable<BookDto> Sort(IEnumerable<BookDto> books, LibrarySort sort, bool descending = false)
    {
        var sorted = sort switch
        {
            LibrarySort.Title => books.OrderBy(b => b.SortTitle ?? b.Title, StringComparer.OrdinalIgnoreCase),
            LibrarySort.Author => books.OrderBy(b => AuthorSortKey(b.Authors), StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Series ?? "~").ThenBy(b => b.SeriesIndex).ThenBy(b => b.SortTitle ?? b.Title),
            LibrarySort.Series => books.OrderBy(b => b.Series is null).ThenBy(b => b.Series, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.SeriesIndex).ThenBy(b => b.SortTitle ?? b.Title),
            LibrarySort.Recent => books.OrderByDescending(b => b.LastReadAt ?? DateTimeOffset.MinValue),
            LibrarySort.Progress => books.OrderByDescending(b => b.Percent),
            LibrarySort.Rating => books.OrderByDescending(b => b.Rating ?? -1).ThenBy(b => b.SortTitle ?? b.Title),
            _ => books.OrderByDescending(b => b.AddedAt),
        };
        return descending ? sorted.Reverse() : sorted;
    }

    /// <summary>"Ursula K. Le Guin" sorts as "Le Guin" (last name of the first author).</summary>
    public static string AuthorSortKey(string? authors)
    {
        if (string.IsNullOrWhiteSpace(authors)) return "~";
        var first = authors.Split(',')[0].Trim();
        var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 1 ? first : $"{parts[^1]} {string.Join(' ', parts[..^1])}";
    }

    public async Task<List<(string Name, int Count)>> TagsAsync(string userId) =>
        (await db.BookTags.Where(t => t.Book!.OwnerId == userId || t.Book!.Shared)
            .GroupBy(t => t.Name).Select(g => new { g.Key, Count = g.Count() }).ToListAsync())
        .OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).Select(t => (t.Key, t.Count)).ToList();
}

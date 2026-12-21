using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public record BulkAction(List<Guid> BookIds, string Action, Guid? ShelfId = null, string? Tag = null);
public record BulkResult(int Changed, int Skipped, string? Message = null);
public record DuplicateGroup(string Key, string Reason, List<BookDto> Books);

/// <summary>Bulk edits, duplicate finding and merging.</summary>
public partial class LibraryTools(ApplicationDbContext db, Library library, BookStorage storage, SearchIndex search)
{
    public async Task<BulkResult> BulkAsync(string userId, BulkAction body)
    {
        var ids = body.BookIds.Distinct().Take(2000).ToList();
        var books = await db.Books.Include(b => b.Tags)
            .Where(b => ids.Contains(b.Id) && (b.OwnerId == userId || b.Shared)).ToListAsync();
        var owned = books.Where(b => b.OwnerId == userId).ToList();
        int changed = 0;

        switch (body.Action)
        {
            case "addToShelf":
            case "removeFromShelf":
            {
                var shelf = await db.Shelves.Include(s => s.Books).FirstOrDefaultAsync(s => s.Id == body.ShelfId && s.OwnerId == userId);
                if (shelf is null) return new(0, ids.Count, "Shelf not found.");
                var position = shelf.Books.Count == 0 ? 0 : shelf.Books.Max(x => x.Position) + 1;
                foreach (var b in books)
                {
                    var link = shelf.Books.FirstOrDefault(x => x.BookId == b.Id);
                    if (body.Action == "addToShelf" && link is null) { shelf.Books.Add(new ShelfBook { ShelfId = shelf.Id, BookId = b.Id, Position = position++ }); changed++; }
                    if (body.Action == "removeFromShelf" && link is not null) { shelf.Books.Remove(link); changed++; }
                }
                break;
            }
            case "addTag":
            case "removeTag":
            {
                var tag = Text.Clean(body.Tag);
                if (tag is null) return new(0, ids.Count, "Enter a tag.");
                foreach (var b in owned)
                {
                    var names = b.Tags.Select(t => t.Name).ToList();
                    var has = names.Contains(tag, StringComparer.OrdinalIgnoreCase);
                    if (body.Action == "addTag" && !has) { BookEndpoints.SetTags(b, names.Append(tag)); changed++; }
                    if (body.Action == "removeTag" && has) { BookEndpoints.SetTags(b, names.Where(n => !n.Equals(tag, StringComparison.OrdinalIgnoreCase))); changed++; }
                }
                return await Save(changed, ids.Count - changed);
            }
            case "markFinished":
            case "markUnread":
            {
                var progress = await db.ReadingProgress.Where(p => p.UserId == userId && ids.Contains(p.BookId)).ToListAsync();
                foreach (var b in books)
                {
                    var p = progress.FirstOrDefault(x => x.BookId == b.Id);
                    if (body.Action == "markUnread") { if (p is not null) { db.ReadingProgress.Remove(p); changed++; } continue; }
                    if (p is null) { p = new ReadingProgress { UserId = userId, BookId = b.Id }; db.ReadingProgress.Add(p); }
                    p.Percent = 1;
                    p.UpdatedAt = DateTimeOffset.UtcNow;
                    p.FinishedAt ??= p.UpdatedAt;
                    changed++;
                }
                break;
            }
            case "share":
            case "unshare":
                foreach (var b in owned.Where(b => b.Shared != (body.Action == "share"))) { b.Shared = body.Action == "share"; changed++; }
                return await Save(changed, ids.Count - owned.Count);
            case "delete":
                foreach (var b in owned)
                {
                    db.Books.Remove(b);
                    changed++;
                }
                await db.SaveChangesAsync();
                foreach (var b in owned) { await search.RemoveAsync(b.Id); storage.Delete(b.Id); }
                return new(changed, ids.Count - changed);
            default:
                return new(0, ids.Count, "Unknown action.");
        }
        return await Save(changed, ids.Count - books.Count);
    }

    private async Task<BulkResult> Save(int changed, int skipped)
    {
        await db.SaveChangesAsync();
        return new(changed, Math.Max(0, skipped));
    }

    // ---------- duplicates ----------

    /// <summary>Title without articles, punctuation, accents or a subtitle, plus the first author's last name.</summary>
    public static string Key(string title, string? authors)
    {
        var t = title.Split(':', 2)[0];
        t = Regex.Replace(RemoveAccents(t).ToLowerInvariant(), @"[^\p{L}\p{N} ]", " ");
        t = Regex.Replace(t, @"^(the|a|an)\s+", "");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        var a = Library.AuthorSortKey(authors).Split(' ')[0].ToLowerInvariant();
        return $"{t}|{RemoveAccents(a)}";
    }

    private static string RemoveAccents(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public async Task<List<DuplicateGroup>> DuplicatesAsync(string userId)
    {
        var books = await library.ListAsync(userId, mine: true);
        var dismissed = (await db.DismissedDuplicates.Where(d => d.OwnerId == userId).Select(d => d.Key).ToListAsync()).ToHashSet();
        var groups = new List<DuplicateGroup>();
        var used = new HashSet<Guid>();

        foreach (var g in books.Where(b => b.Isbn is { Length: >= 10 }).GroupBy(b => b.Isbn!).Where(g => g.Count() > 1))
        {
            var key = "isbn:" + g.Key;
            if (dismissed.Contains(key)) continue;
            groups.Add(new DuplicateGroup(key, "Same ISBN", g.OrderBy(b => b.AddedAt).ToList()));
            used.UnionWith(g.Select(b => b.Id));
        }
        foreach (var g in books.Where(b => !used.Contains(b.Id)).GroupBy(b => Key(b.Title, b.Authors)).Where(g => g.Count() > 1))
        {
            if (dismissed.Contains(g.Key)) continue;
            groups.Add(new DuplicateGroup(g.Key, "Same title and author", g.OrderBy(b => b.AddedAt).ToList()));
        }
        return groups;
    }

    public async Task DismissAsync(string userId, string key)
    {
        if (!await db.DismissedDuplicates.AnyAsync(d => d.OwnerId == userId && d.Key == key))
        {
            db.DismissedDuplicates.Add(new DismissedDuplicate { OwnerId = userId, Key = Text.Truncate(key, 600)! });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Folds the other books into the one to keep: shelves, tags, missing details, everyone's progress,
    /// notes and reading time move over, then the others are deleted.
    /// </summary>
    public async Task<bool> MergeAsync(string userId, Guid keepId, List<Guid> mergeIds)
    {
        mergeIds = mergeIds.Where(id => id != keepId).Distinct().ToList();
        var keep = await db.Books.Include(b => b.Tags).FirstOrDefaultAsync(b => b.Id == keepId && b.OwnerId == userId);
        var others = await db.Books.Include(b => b.Tags).Where(b => mergeIds.Contains(b.Id) && b.OwnerId == userId).ToListAsync();
        if (keep is null || others.Count == 0) return false;
        var otherIds = others.Select(o => o.Id).ToList();

        foreach (var o in others)
        {
            keep.Series ??= o.Series;
            keep.SeriesIndex ??= o.SeriesIndex;
            keep.Description ??= o.Description;
            keep.Publisher ??= o.Publisher;
            keep.Isbn ??= o.Isbn;
            keep.PublishedYear ??= o.PublishedYear;
            keep.Language ??= o.Language;
            keep.Rating = new[] { keep.Rating, o.Rating }.Max();
            keep.Shared |= o.Shared;
            if (keep.CoverContentType is null && o.CoverContentType is not null && File.Exists(storage.CoverPath(o.Id)))
            {
                File.Copy(storage.CoverPath(o.Id), storage.CoverPath(keep.Id), overwrite: true);
                keep.CoverContentType = o.CoverContentType;
            }
            BookEndpoints.SetTags(keep, keep.Tags.Select(t => t.Name).Concat(o.Tags.Select(t => t.Name)));
        }

        // Shelves
        var links = await db.ShelfBooks.Where(x => otherIds.Contains(x.BookId) || x.BookId == keepId).ToListAsync();
        foreach (var link in links.Where(l => l.BookId != keepId))
        {
            if (!links.Any(l => l.BookId == keepId && l.ShelfId == link.ShelfId))
            {
                var moved = new ShelfBook { ShelfId = link.ShelfId, BookId = keepId, Position = link.Position, AddedAt = link.AddedAt };
                db.ShelfBooks.Add(moved);
                links.Add(moved);
            }
        }

        // Progress: keep whoever got furthest. A position in another format can't be reused, only the percentage.
        var progress = await db.ReadingProgress.Where(p => otherIds.Contains(p.BookId) || p.BookId == keepId).ToListAsync();
        foreach (var userGroup in progress.GroupBy(p => p.UserId))
        {
            var current = userGroup.FirstOrDefault(p => p.BookId == keepId);
            var best = userGroup.Where(p => p.BookId != keepId).OrderByDescending(p => p.Percent).FirstOrDefault();
            if (best is null || (current is not null && current.Percent >= best.Percent)) continue;
            var sameFormat = others.First(o => o.Id == best.BookId).Format == keep.Format;
            if (current is null) { current = new ReadingProgress { UserId = userGroup.Key, BookId = keepId }; db.ReadingProgress.Add(current); }
            current.Percent = best.Percent;
            current.Location = sameFormat ? best.Location : null;
            current.UpdatedAt = best.UpdatedAt;
            current.FinishedAt ??= best.FinishedAt;
        }

        // Notes and reading time move over.
        await db.Annotations.Where(a => otherIds.Contains(a.BookId)).ExecuteUpdateAsync(s => s.SetProperty(a => a.BookId, keepId));
        var days = await db.ReadingDays.Where(d => otherIds.Contains(d.BookId) || d.BookId == keepId).ToListAsync();
        foreach (var d in days.Where(d => d.BookId != keepId).ToList())
        {
            var target = days.FirstOrDefault(x => x.BookId == keepId && x.UserId == d.UserId && x.Date == d.Date);
            if (target is null)
            {
                target = new ReadingDay { UserId = d.UserId, Date = d.Date, BookId = keepId };
                db.ReadingDays.Add(target);
                days.Add(target);
            }
            target.Seconds += d.Seconds;
            target.Pages += d.Pages;
        }

        db.Books.RemoveRange(others);
        await db.SaveChangesAsync();
        foreach (var id in otherIds) { await search.RemoveAsync(id); storage.Delete(id); }
        return true;
    }
}

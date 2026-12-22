using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Pages.Shared;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record ShelfDto(Guid Id, string Name, string? Description, string Wood, string Decor, ShelfSort Sort, int Position, IReadOnlyList<Guid> BookIds)
{
    /// <summary>What fills a smart shelf; null for a shelf filled by hand.</summary>
    public ShelfRules? Rules { get; init; }
    public string? RulesText => Rules?.Describe();
    /// <summary>Why a smart shelf may be missing books right now, e.g. books still being read.</summary>
    public string? Note { get; init; }
    /// <summary>On a smart shelf, the books the reader added by hand, and the ones they took off.</summary>
    public IReadOnlyList<Guid> Added { get; init; } = [];
    public IReadOnlyList<Guid> Removed { get; init; } = [];
}
/// <summary>Rules make a smart shelf. A shelf stays the kind it was made as.</summary>
public record ShelfInput(string? Name, string? Description, string? Wood, ShelfSort? Sort, string? Decor = null, ShelfRules? Rules = null);
public record ShelfPreviewBook(Guid Id, string Title, string? Authors, string Color, int Width, int Height);
public record ShelfPreview(int Count, string Text, string? Note, IReadOnlyList<ShelfPreviewBook> Books);

public static class ShelfEndpoints
{
    public static readonly string[] Woods = ["oak", "walnut", "cherry", "maple", "white", "black"];

    public static void MapShelfApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/shelves");
        api.MapGet("/", async (ClaimsPrincipal user, ShelfQueries shelves) => Results.Ok(await shelves.ListAsync(user.UserId())));
        api.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, ShelfQueries shelves) =>
            await shelves.GetAsync(user.UserId(), id) is { } s ? Results.Ok(s) : Results.NotFound());
        api.MapPost("/", CreateAsync);
        api.MapPost("/preview", PreviewAsync);
        // What the rule editor offers while you type.
        api.MapGet("/choices", async (ClaimsPrincipal user, Library library) =>
        {
            var books = await library.ListAsync(user.UserId());
            static List<string> Names(IEnumerable<string> names) => names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            return Results.Ok(new
            {
                tags = Names(books.SelectMany(b => b.Tags)),
                authors = Names(books.SelectMany(b => b.Authors?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [])),
                series = Names(books.Where(b => b.Series is not null).Select(b => b.Series!)),
            });
        });
        api.MapPatch("/{id:guid}", UpdateAsync);
        api.MapDelete("/{id:guid}", DeleteAsync);
        api.MapPut("/order", ReorderShelvesAsync);
        api.MapPut("/{id:guid}/books/{bookId:guid}", AddBookAsync);
        api.MapDelete("/{id:guid}/books/{bookId:guid}", RemoveBookAsync);
        api.MapPut("/{id:guid}/books", ReorderBooksAsync);
    }

    private static async Task<IResult> CreateAsync(ShelfInput body, ClaimsPrincipal user, ApplicationDbContext db, ShelfQueries shelves)
    {
        var name = Text.Clean(body.Name);
        if (name is null) return Results.BadRequest(new { error = "Give the shelf a name." });
        if (body.Decor is not null && !BookcaseModel.Decors.Contains(body.Decor)) return Results.BadRequest(new { error = "Unknown decoration." });
        ShelfRules? rules = null;
        if (body.Rules is not null)
        {
            (rules, var error) = ShelfRules.Clean(body.Rules);
            if (rules is null) return Results.BadRequest(new { error });
        }
        var userId = user.UserId();
        var position = await db.Shelves.Where(s => s.OwnerId == userId).Select(s => (int?)s.Position).MaxAsync() ?? -1;
        var shelf = new Shelf
        {
            OwnerId = userId,
            Name = Text.Truncate(name, 100)!,
            Description = Text.Truncate(Text.Clean(body.Description), 1000),
            Wood = Woods.Contains(body.Wood) ? body.Wood! : Woods[(position + 1) % 4],
            Sort = SortFor(rules is not null, body.Sort ?? ShelfSort.Manual),
            RulesJson = rules?.ToJson(),
            Decor = body.Decor ?? "auto",
            Position = position + 1,
        };
        db.Shelves.Add(shelf);
        await db.SaveChangesAsync();
        return Results.Created($"/api/shelves/{shelf.Id}", await shelves.GetAsync(userId, shelf.Id));
    }

    /// <summary>Books come and go on a smart shelf, so there's no order to arrange by hand: it starts out by author.</summary>
    private static ShelfSort SortFor(bool smart, ShelfSort sort) => smart && sort == ShelfSort.Manual ? ShelfSort.Author : sort;

    /// <summary>What a smart shelf with these rules would hold, for the shelf editor.</summary>
    private static async Task<IResult> PreviewAsync(ShelfRules body, ClaimsPrincipal user, Library library, SmartShelves smart, CancellationToken ct)
    {
        var (rules, error) = ShelfRules.Clean(body);
        if (rules is null) return Results.BadRequest(new { error });
        var all = await library.ListAsync(user.UserId());
        var match = await smart.MatchAsync(rules, all, ct);
        var books = Library.Sort(all.Where(b => match.BookIds.Contains(b.Id)), LibrarySort.Author).Take(40)
            .Select(b => new ShelfPreviewBook(b.Id, b.Title, b.Authors, BookcaseModel.Color(b), BookcaseModel.Width(b), BookcaseModel.Height(b))).ToList();
        return Results.Ok(new ShelfPreview(match.BookIds.Count, rules.Describe(), match.Note, books));
    }

    private static async Task<IResult> UpdateAsync(Guid id, ShelfInput body, ClaimsPrincipal user, ApplicationDbContext db, ShelfQueries shelves)
    {
        var shelf = await db.Shelves.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == user.UserId());
        if (shelf is null) return Results.NotFound();
        if (body.Name is not null)
        {
            if (Text.Clean(body.Name) is not { } name) return Results.BadRequest(new { error = "Give the shelf a name." });
            shelf.Name = Text.Truncate(name, 100)!;
        }
        if (body.Description is not null) shelf.Description = Text.Truncate(Text.Clean(body.Description), 1000);
        if (body.Wood is not null)
        {
            if (!Woods.Contains(body.Wood)) return Results.BadRequest(new { error = "Unknown wood." });
            shelf.Wood = body.Wood;
        }
        if (body.Decor is not null)
        {
            if (!BookcaseModel.Decors.Contains(body.Decor)) return Results.BadRequest(new { error = "Unknown decoration." });
            shelf.Decor = body.Decor;
        }
        if (body.Rules is not null)
        {
            if (shelf.RulesJson is null) return Results.BadRequest(new { error = "This shelf is filled by hand. Make a new smart shelf for rules." });
            var (rules, error) = ShelfRules.Clean(body.Rules);
            if (rules is null) return Results.BadRequest(new { error });
            shelf.RulesJson = rules.ToJson();
        }
        if (body.Sort is not null) shelf.Sort = SortFor(shelf.RulesJson is not null, body.Sort.Value);
        await db.SaveChangesAsync();
        return Results.Ok(await shelves.GetAsync(user.UserId(), id));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var shelf = await db.Shelves.FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == user.UserId());
        if (shelf is null) return Results.NotFound();
        db.Shelves.Remove(shelf); // books stay in the library
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ReorderShelvesAsync(List<Guid> ids, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var shelves = await db.Shelves.Where(s => s.OwnerId == user.UserId()).ToListAsync();
        foreach (var s in shelves)
        {
            var i = ids.IndexOf(s.Id);
            s.Position = i >= 0 ? i : ids.Count + s.Position;
        }
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> AddBookAsync(Guid id, Guid bookId, ClaimsPrincipal user, ShelfQueries shelves) =>
        await shelves.PlaceAsync(user.UserId(), id, [bookId], on: true) is null ? Results.NotFound() : Results.NoContent();

    private static async Task<IResult> RemoveBookAsync(Guid id, Guid bookId, ClaimsPrincipal user, ShelfQueries shelves) =>
        await shelves.PlaceAsync(user.UserId(), id, [bookId], on: false) is null or 0 ? Results.NotFound() : Results.NoContent();

    /// <summary>Sets the manual order of books on a shelf.</summary>
    private static async Task<IResult> ReorderBooksAsync(Guid id, List<Guid> bookIds, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var shelf = await db.Shelves.Include(s => s.Books).FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == user.UserId());
        if (shelf is null) return Results.NotFound();
        if (shelf.RulesJson is not null) return Results.BadRequest(new { error = "A smart shelf can't be arranged by hand. Pick a sort order instead." });
        foreach (var link in shelf.Books)
        {
            var i = bookIds.IndexOf(link.BookId);
            link.Position = i >= 0 ? i : bookIds.Count + link.Position;
        }
        shelf.Sort = ShelfSort.Manual;
        await db.SaveChangesAsync();
        return Results.NoContent();
    }
}

/// <summary>Shelf queries shared by the API and pages.</summary>
public class ShelfQueries(ApplicationDbContext db, Library library, SmartShelves smart)
{
    /// <summary>All the reader's shelves. Pass the library when it's already loaded; smart shelves are worked out from it.</summary>
    public Task<List<ShelfDto>> ListAsync(string userId, IReadOnlyCollection<BookDto>? books = null) =>
        LoadAsync(userId, db.Shelves.Where(s => s.OwnerId == userId), books);

    /// <summary>Only the shelves filled by hand: the ones a menu can put a book on.</summary>
    public Task<List<ShelfDto>> ListManualAsync(string userId) =>
        LoadAsync(userId, db.Shelves.Where(s => s.OwnerId == userId && s.RulesJson == null), null);

    public async Task<ShelfDto?> GetAsync(string userId, Guid id, IReadOnlyCollection<BookDto>? books = null) =>
        (await LoadAsync(userId, db.Shelves.Where(s => s.OwnerId == userId && s.Id == id), books)).FirstOrDefault();

    private async Task<List<ShelfDto>> LoadAsync(string userId, IQueryable<Shelf> query, IReadOnlyCollection<BookDto>? books)
    {
        var shelves = await query.AsNoTracking().Include(s => s.Books).OrderBy(s => s.Position).ToListAsync();
        var result = new List<ShelfDto>();
        foreach (var s in shelves)
        {
            var byHand = s.Books.Where(b => !b.Excluded).OrderBy(b => b.Position).Select(b => b.BookId).ToList();
            var dto = new ShelfDto(s.Id, s.Name, s.Description, s.Wood, s.Decor, s.Sort, s.Position, byHand);
            if (ShelfRules.FromJson(s.RulesJson) is { } rules)
            {
                books ??= await library.ListAsync(userId);
                var removed = s.Books.Where(b => b.Excluded).Select(b => b.BookId).ToHashSet();
                var match = await smart.MatchAsync(rules, books);
                dto = dto with
                {
                    // Oldest first, as on a shelf filled by hand, where new books go at the end.
                    BookIds = books.Where(b => (match.BookIds.Contains(b.Id) && !removed.Contains(b.Id)) || byHand.Contains(b.Id))
                        .OrderBy(b => b.AddedAt).Select(b => b.Id).ToList(),
                    Rules = rules, Note = match.Note, Added = byHand, Removed = removed.ToList(),
                };
            }
            result.Add(dto);
        }
        return result;
    }

    /// <summary>
    /// Puts books on a shelf or takes them off, and says how many that changed (null: no such shelf or book).
    /// On a smart shelf this overrides the rules for those books: one taken off stays off, one added stays on.
    /// </summary>
    public async Task<int?> PlaceAsync(string userId, Guid shelfId, IReadOnlyCollection<Guid> bookIds, bool on)
    {
        var shelf = await db.Shelves.Include(s => s.Books).FirstOrDefaultAsync(s => s.Id == shelfId && s.OwnerId == userId);
        if (shelf is null) return null;
        var visible = await db.Books.Where(b => bookIds.Contains(b.Id) && (b.OwnerId == userId || b.Shared)).Select(b => b.Id).ToListAsync();
        // A book that's no longer shared can still be taken off.
        var ids = on ? visible : visible.Union(shelf.Books.Select(b => b.BookId).Where(bookIds.Contains)).ToList();
        if (ids.Count == 0) return null;
        var found = ShelfRules.FromJson(shelf.RulesJson) is { } rules
            ? (await smart.MatchAsync(rules, await library.ListAsync(userId))).BookIds : [];

        var position = shelf.Books.Count == 0 ? 0 : shelf.Books.Max(x => x.Position) + 1;
        var changed = 0;
        foreach (var id in ids)
        {
            var link = shelf.Books.FirstOrDefault(x => x.BookId == id);
            var was = link is null ? found.Contains(id) : !link.Excluded;
            if (was == on) continue;
            changed++;
            // Only a choice that differs from the rules needs remembering.
            if (found.Contains(id) == on) { if (link is not null) shelf.Books.Remove(link); }
            else if (link is not null) link.Excluded = !on;
            else shelf.Books.Add(new ShelfBook { ShelfId = shelfId, BookId = id, Position = position++, Excluded = !on });
        }
        await db.SaveChangesAsync();
        return changed;
    }

    /// <summary>The shelf's books in the shelf's own order.</summary>
    public static List<BookDto> BooksOn(ShelfDto shelf, IEnumerable<BookDto> library)
    {
        var byId = library.ToDictionary(b => b.Id);
        var books = shelf.BookIds.Where(byId.ContainsKey).Select(id => byId[id]);
        return shelf.Sort switch
        {
            ShelfSort.Manual => books.ToList(),
            ShelfSort.Title => Library.Sort(books, LibrarySort.Title).ToList(),
            ShelfSort.Author => Library.Sort(books, LibrarySort.Author).ToList(),
            ShelfSort.Series => Library.Sort(books, LibrarySort.Series).ToList(),
            ShelfSort.Recent => Library.Sort(books, LibrarySort.Recent).ToList(),
            ShelfSort.Progress => Library.Sort(books, LibrarySort.Progress).ToList(),
            ShelfSort.Rating => Library.Sort(books, LibrarySort.Rating).ToList(),
            _ => books.Reverse().ToList(), // Added: newest on shelf first
        };
    }
}

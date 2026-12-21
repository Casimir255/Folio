using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Pages.Shared;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record ShelfDto(Guid Id, string Name, string? Description, string Wood, string Decor, ShelfSort Sort, int Position, IReadOnlyList<Guid> BookIds);
public record ShelfInput(string? Name, string? Description, string? Wood, ShelfSort? Sort, string? Decor = null);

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
        var userId = user.UserId();
        var position = await db.Shelves.Where(s => s.OwnerId == userId).Select(s => (int?)s.Position).MaxAsync() ?? -1;
        var shelf = new Shelf
        {
            OwnerId = userId,
            Name = Text.Truncate(name, 100)!,
            Description = Text.Truncate(Text.Clean(body.Description), 1000),
            Wood = Woods.Contains(body.Wood) ? body.Wood! : Woods[(position + 1) % 4],
            Sort = body.Sort ?? ShelfSort.Manual,
            Decor = body.Decor ?? "auto",
            Position = position + 1,
        };
        db.Shelves.Add(shelf);
        await db.SaveChangesAsync();
        return Results.Created($"/api/shelves/{shelf.Id}", await shelves.GetAsync(userId, shelf.Id));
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
        if (body.Sort is not null) shelf.Sort = body.Sort.Value;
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

    private static async Task<IResult> AddBookAsync(Guid id, Guid bookId, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        if (!await db.Shelves.AnyAsync(s => s.Id == id && s.OwnerId == userId) ||
            !await db.Books.AnyAsync(b => b.Id == bookId && (b.OwnerId == userId || b.Shared)))
            return Results.NotFound();
        if (!await db.ShelfBooks.AnyAsync(x => x.ShelfId == id && x.BookId == bookId))
        {
            var position = await db.ShelfBooks.Where(x => x.ShelfId == id).Select(x => (int?)x.Position).MaxAsync() ?? -1;
            db.ShelfBooks.Add(new ShelfBook { ShelfId = id, BookId = bookId, Position = position + 1 });
            await db.SaveChangesAsync();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveBookAsync(Guid id, Guid bookId, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var link = await db.ShelfBooks.FirstOrDefaultAsync(x => x.ShelfId == id && x.BookId == bookId && x.Shelf!.OwnerId == user.UserId());
        if (link is null) return Results.NotFound();
        db.ShelfBooks.Remove(link);
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    /// <summary>Sets the manual order of books on a shelf.</summary>
    private static async Task<IResult> ReorderBooksAsync(Guid id, List<Guid> bookIds, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var shelf = await db.Shelves.Include(s => s.Books).FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == user.UserId());
        if (shelf is null) return Results.NotFound();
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
public class ShelfQueries(ApplicationDbContext db)
{
    private IQueryable<ShelfDto> Query(string userId, Guid? id = null) =>
        db.Shelves.Where(s => s.OwnerId == userId && (id == null || s.Id == id)).OrderBy(s => s.Position)
            .Select(s => new ShelfDto(s.Id, s.Name, s.Description, s.Wood, s.Decor, s.Sort, s.Position,
                s.Books.OrderBy(b => b.Position).Select(b => b.BookId).ToList()));

    public Task<List<ShelfDto>> ListAsync(string userId) => Query(userId).ToListAsync();
    public Task<ShelfDto?> GetAsync(string userId, Guid id) => Query(userId, id).FirstOrDefaultAsync();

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

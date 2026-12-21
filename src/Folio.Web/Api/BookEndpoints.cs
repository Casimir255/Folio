using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record BookDto(
    Guid Id, string Title, string? Authors, string? Description, string? Publisher, string? Language,
    long FileSize, bool HasCover, DateTimeOffset AddedAt, double Percent, DateTimeOffset? LastReadAt);

public record ProgressDto(string? Location, double Percent, DateTimeOffset? UpdatedAt);

public static class BookEndpoints
{
    public static RouteGroupBuilder MapBookApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/books")
            .RequireAuthorization(AuthSetup.ApiPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>();

        api.MapGet("/", ListAsync);
        api.MapGet("/{id:guid}", GetAsync);
        api.MapPost("/", UploadAsync).DisableAntiforgery(); // validated by CookieAntiforgeryFilter instead
        api.MapDelete("/{id:guid}", DeleteAsync);
        api.MapGet("/{id:guid}/file", FileAsync);
        api.MapGet("/{id:guid}/cover", CoverAsync);
        api.MapGet("/{id:guid}/progress", GetProgressAsync);
        api.MapPut("/{id:guid}/progress", PutProgressAsync);
        return api;
    }

    private static string UserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("No user id.");

    public static IQueryable<BookDto> Project(IQueryable<Book> books, string userId) =>
        books.Select(b => new BookDto(
            b.Id, b.Title, b.Authors, b.Description, b.Publisher, b.Language, b.FileSize,
            b.CoverContentType != null, b.AddedAt,
            b.Progress.Where(p => p.UserId == userId).Select(p => p.Percent).FirstOrDefault(),
            b.Progress.Where(p => p.UserId == userId).Select(p => (DateTimeOffset?)p.UpdatedAt).FirstOrDefault()));

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, ApplicationDbContext db, string? q)
    {
        var userId = UserId(user);
        var books = db.Books.Where(b => b.OwnerId == userId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = $"%{q.Trim()}%";
            books = books.Where(b => EF.Functions.Like(b.Title, term) || EF.Functions.Like(b.Authors!, term));
        }
        return Results.Ok(await Project(books.OrderByDescending(b => b.AddedAt), userId).ToListAsync());
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = UserId(user);
        var book = await Project(db.Books.Where(b => b.Id == id && b.OwnerId == userId), userId).FirstOrDefaultAsync();
        return book is null ? Results.NotFound() : Results.Ok(book);
    }

    private static async Task<IResult> UploadAsync(HttpRequest request, ClaimsPrincipal user, BookImportService importer, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return Results.BadRequest(new { error = "Send the files as multipart/form-data." });

        var form = await request.ReadFormAsync(ct);
        if (form.Files.Count == 0)
            return Results.BadRequest(new { error = "No files were sent." });

        var userId = UserId(user);
        var results = new List<ImportResult>();
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            results.Add(await importer.ImportAsync(userId, stream, file.FileName, ct));
        }
        return Results.Ok(results);
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage)
    {
        var userId = UserId(user);
        var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == userId);
        if (book is null) return Results.NotFound();
        db.Books.Remove(book);
        await db.SaveChangesAsync();
        storage.Delete(id);
        return Results.NoContent();
    }

    private static async Task<IResult> FileAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage)
    {
        var userId = UserId(user);
        var book = await db.Books.Where(b => b.Id == id && b.OwnerId == userId).Select(b => new { b.FileName }).FirstOrDefaultAsync();
        var path = storage.BookPath(id);
        if (book is null || !File.Exists(path)) return Results.NotFound();
        return Results.File(path, "application/epub+zip", book.FileName, enableRangeProcessing: true);
    }

    private static async Task<IResult> CoverAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage)
    {
        var userId = UserId(user);
        var type = await db.Books.Where(b => b.Id == id && b.OwnerId == userId).Select(b => b.CoverContentType).FirstOrDefaultAsync();
        var path = storage.CoverPath(id);
        if (type is null || !File.Exists(path)) return Results.NotFound();
        return Results.File(path, type);
    }

    private static async Task<IResult> GetProgressAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = UserId(user);
        if (!await db.Books.AnyAsync(b => b.Id == id && b.OwnerId == userId)) return Results.NotFound();
        var p = await db.ReadingProgress.FirstOrDefaultAsync(x => x.BookId == id && x.UserId == userId);
        return Results.Ok(p is null ? new ProgressDto(null, 0, null) : new ProgressDto(p.Location, p.Percent, p.UpdatedAt));
    }

    private static async Task<IResult> PutProgressAsync(Guid id, ProgressDto body, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = UserId(user);
        if (!await db.Books.AnyAsync(b => b.Id == id && b.OwnerId == userId)) return Results.NotFound();
        if (body.Location is { Length: > 2000 }) return Results.BadRequest(new { error = "Location is too long." });

        var p = await db.ReadingProgress.FirstOrDefaultAsync(x => x.BookId == id && x.UserId == userId);
        if (p is null)
        {
            p = new ReadingProgress { UserId = userId, BookId = id };
            db.ReadingProgress.Add(p);
        }
        p.Location = body.Location;
        p.Percent = Math.Clamp(double.IsFinite(body.Percent) ? body.Percent : 0, 0, 1);
        p.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return Results.Ok(new ProgressDto(p.Location, p.Percent, p.UpdatedAt));
    }
}

using System.Security.Claims;
using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record AnnotationDto(Guid Id, Guid BookId, AnnotationKind Kind, string Location, string? Quote, string? Note,
    string Color, string? Chapter, double Percent, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public record AnnotationInput(AnnotationKind? Kind, string? Location, string? Quote, string? Note, string? Color, string? Chapter, double? Percent);

public static class AnnotationEndpoints
{
    public static readonly string[] Colors = ["yellow", "green", "blue", "pink", "purple"];

    public static void MapAnnotationApi(this IEndpointRouteBuilder app)
    {
        var books = app.MapApi("/api/books/{bookId:guid}");
        books.MapGet("/annotations", ListAsync);
        books.MapPost("/annotations", CreateAsync);
        books.MapGet("/annotations.md", ExportBookAsync);

        var api = app.MapApi("/api/annotations");
        api.MapGet("/", async (ClaimsPrincipal user, ApplicationDbContext db) =>
            Results.Ok(await Project(db.Annotations.Where(a => a.UserId == user.UserId())).OrderByDescending(a => a.CreatedAt).Take(500).ToListAsync()));
        api.MapPatch("/{id:guid}", UpdateAsync);
        api.MapDelete("/{id:guid}", DeleteAsync);
        app.MapApi("/api").MapGet("/annotations.md", ExportAllAsync);
    }

    private static IQueryable<AnnotationDto> Project(IQueryable<Annotation> q) =>
        q.Select(a => new AnnotationDto(a.Id, a.BookId, a.Kind, a.Location, a.Quote, a.Note, a.Color, a.Chapter, a.Percent, a.CreatedAt, a.UpdatedAt));

    private static async Task<IResult> ListAsync(Guid bookId, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        if (!await db.Books.AnyAsync(b => b.Id == bookId && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
        var list = await Project(db.Annotations.Where(a => a.BookId == bookId && a.UserId == userId)).ToListAsync();
        return Results.Ok(list.OrderBy(a => a.Percent).ThenBy(a => a.CreatedAt));
    }

    private static async Task<IResult> CreateAsync(Guid bookId, AnnotationInput body, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        if (!await db.Books.AnyAsync(b => b.Id == bookId && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(body.Location) || body.Location.Length > 2000)
            return Results.BadRequest(new { error = "A location is required." });
        if (body.Kind is null) return Results.BadRequest(new { error = "Kind is required." });

        var a = new Annotation
        {
            UserId = userId,
            BookId = bookId,
            Kind = body.Kind.Value,
            Location = body.Location,
            Quote = Text.Truncate(Text.Clean(body.Quote), 4000),
            Note = Text.Truncate(Text.Clean(body.Note), 8000),
            Color = Colors.Contains(body.Color) ? body.Color! : "yellow",
            Chapter = Text.Truncate(Text.Clean(body.Chapter), 300),
            Percent = Math.Clamp(body.Percent is { } p && double.IsFinite(p) ? p : 0, 0, 1),
        };
        db.Annotations.Add(a);
        await db.SaveChangesAsync();
        return Results.Created($"/api/annotations/{a.Id}", (await Project(db.Annotations.Where(x => x.Id == a.Id)).FirstAsync()));
    }

    private static async Task<IResult> UpdateAsync(Guid id, AnnotationInput body, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var a = await db.Annotations.FirstOrDefaultAsync(x => x.Id == id && x.UserId == user.UserId());
        if (a is null) return Results.NotFound();
        if (body.Note is not null) a.Note = Text.Truncate(Text.Clean(body.Note), 8000);
        if (body.Color is not null && Colors.Contains(body.Color)) a.Color = body.Color;
        if (body.Kind is not null) a.Kind = body.Kind.Value;
        a.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return Results.Ok(await Project(db.Annotations.Where(x => x.Id == id)).FirstAsync());
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var a = await db.Annotations.FirstOrDefaultAsync(x => x.Id == id && x.UserId == user.UserId());
        if (a is null) return Results.NotFound();
        db.Annotations.Remove(a);
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ExportBookAsync(Guid bookId, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        var book = await db.Books.Where(b => b.Id == bookId && (b.OwnerId == userId || b.Shared)).Select(b => new { b.Id, b.Title, b.Authors }).FirstOrDefaultAsync();
        if (book is null) return Results.NotFound();
        var notes = await db.Annotations.Where(a => a.BookId == bookId && a.UserId == userId).ToListAsync();
        var sb = new StringBuilder();
        WriteBook(sb, book.Title, book.Authors, notes, headingLevel: 1);
        return Markdown(sb.ToString(), book.Title);
    }

    private static async Task<IResult> ExportAllAsync(ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        var notes = await db.Annotations.Where(a => a.UserId == userId).Include(a => a.Book).ToListAsync();
        var sb = new StringBuilder("# My highlights and notes\n\n");
        foreach (var group in notes.GroupBy(a => a.Book!).OrderBy(g => g.Key.SortTitle ?? g.Key.Title))
            WriteBook(sb, group.Key.Title, group.Key.Authors, group.ToList(), headingLevel: 2);
        return Markdown(sb.ToString(), "folio-highlights");
    }

    public static void WriteBook(StringBuilder sb, string title, string? authors, List<Annotation> notes, int headingLevel)
    {
        var h = new string('#', headingLevel);
        sb.Append($"{h} {title}\n\n");
        if (authors is not null) sb.Append($"*{authors}*\n\n");
        if (notes.Count == 0) { sb.Append("_No highlights or notes yet._\n\n"); return; }

        string? chapter = null;
        foreach (var a in notes.OrderBy(a => a.Percent).ThenBy(a => a.CreatedAt))
        {
            if (a.Chapter is not null && a.Chapter != chapter)
            {
                chapter = a.Chapter;
                sb.Append($"{h}# {chapter}\n\n");
            }
            var where = $"{Math.Round(a.Percent * 100)}%";
            switch (a.Kind)
            {
                case AnnotationKind.Bookmark:
                    sb.Append($"- 🔖 Bookmark at {where}");
                    if (a.Quote is not null) sb.Append($": “{a.Quote}”");
                    sb.Append('\n');
                    if (a.Note is not null) sb.Append($"  - {a.Note}\n");
                    sb.Append('\n');
                    break;
                default:
                    if (a.Quote is not null)
                        foreach (var line in a.Quote.Split('\n')) sb.Append($"> {line}\n");
                    if (a.Note is not null) sb.Append(a.Quote is null ? $"{a.Note}\n" : $"\n**Note:** {a.Note}\n");
                    sb.Append($"\n<sub>{where} · {a.CreatedAt:yyyy-MM-dd}</sub>\n\n");
                    break;
            }
        }
    }

    private static IResult Markdown(string text, string name)
    {
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' ? c : '_').ToArray()).Trim();
        return Results.File(Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8", $"{(safe.Length > 0 ? safe : "notes")}.md");
    }
}

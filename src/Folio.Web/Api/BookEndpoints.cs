using Microsoft.AspNetCore.Http.Features;
using System.IO.Compression;
using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

public record ProgressDto(string? Location, double Percent, DateTimeOffset? UpdatedAt);

/// <summary>Fields to change on a book. Null means "leave as is"; an empty string clears a text field.</summary>
public record BookUpdate(
    string? Title, string? Authors, string? Description, string? Publisher, string? Language,
    string? Series, double? SeriesIndex, bool? ClearSeriesIndex, string? Isbn, int? PublishedYear, int? Rating,
    List<string>? Tags, bool? Shared = null);

public record ApplyMetadata(
    string? Key, string? Title, string? Authors, int? Year, string? Isbn, string? Publisher,
    long? CoverId, List<string>? Subjects, bool Description = true, bool Cover = true);

public static class BookEndpoints
{
    public static void MapBookApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/books");

        api.MapGet("/", ListAsync);
        api.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, Library library) =>
            await library.GetAsync(user.UserId(), id) is { } b ? Results.Ok(b) : Results.NotFound());
        api.MapPost("/", UploadAsync);
        api.MapPatch("/{id:guid}", UpdateAsync);
        api.MapDelete("/{id:guid}", DeleteAsync);
        api.MapGet("/{id:guid}/file", FileAsync);
        api.MapGet("/{id:guid}/cover", CoverAsync);
        api.MapPut("/{id:guid}/cover", PutCoverAsync);
        api.MapGet("/{id:guid}/pages", PageCountAsync);
        api.MapGet("/{id:guid}/pages/{n:int}", PageAsync);
        api.MapGet("/{id:guid}/locations", GetLocationsAsync);
        api.MapPut("/{id:guid}/locations", PutLocationsAsync);
        api.MapGet("/{id:guid}/progress", GetProgressAsync);
        api.MapPut("/{id:guid}/progress", PutProgressAsync);
        api.MapGet("/{id:guid}/search", async (Guid id, string q, ClaimsPrincipal user, SearchIndex index) =>
            Results.Ok(await index.SearchAsync(user.UserId(), q, 100, id)));
        api.MapPost("/{id:guid}/metadata", ApplyMetadataAsync);
    }

    /// <summary>A book the user owns (can change or delete).</summary>
    private static async Task<Book?> Owned(ApplicationDbContext db, ClaimsPrincipal user, Guid id) =>
        await db.Books.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == user.UserId());

    /// <summary>A book the user can read: their own, or one shared on the server.</summary>
    private static async Task<Book?> Visible(ApplicationDbContext db, ClaimsPrincipal user, Guid id)
    {
        var userId = user.UserId();
        return await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, Library library,
        string? q, string? tag, ReadStatus? status, LibrarySort? sort, bool? desc, bool? mine) =>
        Results.Ok(await library.ListAsync(user.UserId(), q, tag, status, sort ?? LibrarySort.Added, desc ?? false, mine));

    private static async Task<IResult> UploadAsync(HttpRequest request, ClaimsPrincipal user, BookImportService importer, ServerSettings settings, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return Results.BadRequest(new { error = "Send the files as multipart/form-data." });

        // Several books can come in one request; each file is checked against the limit on its own as it is imported.
        var limit = FolioOptions.RequestLimit(await settings.NumberAsync(NumberSetting.MaxUploadMb));
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body) body.MaxRequestBodySize = limit;
        var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = limit }, ct);
        if (form.Files.Count == 0)
            return Results.BadRequest(new { error = "No files were sent." });

        var results = new List<ImportResult>();
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            results.Add(await importer.ImportAsync(user.UserId(), stream, file.FileName, ct));
        }
        return Results.Ok(results);
    }

    private static string? Field(string? value, int max) =>
        value is null ? null : Text.Truncate(value.Trim(), max);

    private static async Task<IResult> UpdateAsync(Guid id, BookUpdate body, ClaimsPrincipal user, ApplicationDbContext db, Library library)
    {
        var book = await db.Books.Include(b => b.Tags).FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == user.UserId());
        if (book is null) return Results.NotFound();

        if (body.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(body.Title)) return Results.BadRequest(new { error = "Title can't be empty." });
            book.Title = Field(body.Title, 500)!;
            book.SortTitle = Text.SortTitle(book.Title);
        }
        if (body.Authors is not null) book.Authors = Text.Clean(Field(body.Authors, 500));
        if (body.Description is not null) book.Description = Text.Clean(Field(body.Description, 8000));
        if (body.Publisher is not null) book.Publisher = Text.Clean(Field(body.Publisher, 300));
        if (body.Language is not null) book.Language = Text.Clean(Field(body.Language, 20));
        if (body.Series is not null) book.Series = Text.Clean(Field(body.Series, 300));
        if (body.SeriesIndex is not null) book.SeriesIndex = body.SeriesIndex;
        if (body.ClearSeriesIndex == true) book.SeriesIndex = null;
        if (body.Isbn is not null) book.Isbn = Text.Clean(Field(body.Isbn, 20));
        if (body.PublishedYear is not null) book.PublishedYear = body.PublishedYear is > 0 and < 3000 ? body.PublishedYear : null;
        if (body.Rating is not null) book.Rating = body.Rating is >= 1 and <= 5 ? body.Rating : null;
        if (body.Tags is not null) SetTags(book, body.Tags);
        if (body.Shared is not null) book.Shared = body.Shared.Value;

        await db.SaveChangesAsync();
        return Results.Ok(await library.GetAsync(user.UserId(), id));
    }

    public static void SetTags(Book book, IEnumerable<string> tags)
    {
        var wanted = tags.Select(t => Text.Truncate(t.Trim(), 60)!).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        book.Tags.RemoveAll(t => !wanted.Contains(t.Name, StringComparer.OrdinalIgnoreCase));
        foreach (var t in wanted.Where(t => !book.Tags.Any(x => x.Name.Equals(t, StringComparison.OrdinalIgnoreCase))))
            book.Tags.Add(new BookTag { BookId = book.Id, Name = t });
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, SearchIndex search)
    {
        var book = await Owned(db, user, id);
        if (book is null) return Results.NotFound();
        db.Books.Remove(book);
        await db.SaveChangesAsync();
        await search.RemoveAsync(id);
        storage.Delete(id);
        return Results.NoContent();
    }

    private static async Task<IResult> FileAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, FormatRegistry formats)
    {
        var book = await Visible(db, user, id);
        if (book is null) return Results.NotFound();
        var path = storage.BookPath(book);
        if (!File.Exists(path)) return Results.NotFound();
        return Results.File(path, formats.For(book.Format).ContentType, book.FileName, enableRangeProcessing: true);
    }

    /// <summary>The book's cover. size=small gives a JPEG at most 400 px wide, for shelves, grids and lists.</summary>
    private static async Task<IResult> CoverAsync(Guid id, string? size, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, CoverThumbs thumbs, HttpContext http, CancellationToken ct)
    {
        var userId = user.UserId();
        var type = await db.Books.Where(b => b.Id == id && (b.OwnerId == userId || b.Shared)).Select(b => b.CoverContentType).FirstOrDefaultAsync(ct);
        var path = storage.CoverPath(id);
        if (type is null || !File.Exists(path)) return Results.NotFound();
        // A picture that can't be made smaller is sent as it is.
        if (size == "small" && await thumbs.SmallAsync(id, ct) is { } small) (path, type) = (small, "image/jpeg");
        http.Response.Headers.CacheControl = "private, max-age=300";
        return Results.File(path, type, lastModified: File.GetLastWriteTimeUtc(path), enableRangeProcessing: false);
    }

    private static readonly string[] CoverTypes = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    /// <summary>Replace the cover. Send the image as the request body with an image content type.</summary>
    private static async Task<IResult> PutCoverAsync(Guid id, HttpRequest request, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, CancellationToken ct)
    {
        var book = await Owned(db, user, id);
        if (book is null) return Results.NotFound();
        var type = request.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null || !CoverTypes.Contains(type))
            return Results.BadRequest(new { error = "Send a JPEG, PNG, WebP or GIF image." });

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > 10 * 1024 * 1024) return Results.BadRequest(new { error = "Cover images must be under 10 MB." });
        }
        if (ms.Length == 0) return Results.BadRequest(new { error = "The image is empty." });

        await storage.SaveCoverAsync(id, ms.ToArray(), ct);
        book.CoverContentType = type;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>
    /// A comic's page images in reading order, by name. Sorting a big archive's entries for every page shown is
    /// wasted work, so the order is remembered for as long as the file stays the same.
    /// </summary>
    private static string[] PageNames(IMemoryCache cache, Guid id, string path, ZipArchive zip)
    {
        var file = new FileInfo(path);
        return cache.GetOrCreate($"cbz-pages:{id}:{file.Length}:{file.LastWriteTimeUtc.Ticks}", e =>
        {
            e.SlidingExpiration = TimeSpan.FromMinutes(30);
            return CbzHandler.Pages(zip).Select(p => p.FullName).ToArray();
        })!;
    }

    private static async Task<IResult> PageCountAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, IMemoryCache cache)
    {
        var book = await Visible(db, user, id);
        if (book is null || book.Format != BookFormat.Cbz) return Results.NotFound();
        var path = storage.BookPath(book);
        if (!File.Exists(path)) return Results.NotFound();
        using var zip = ZipFile.OpenRead(path);
        return Results.Ok(new { count = PageNames(cache, id, path, zip).Length });
    }

    /// <summary>One page image of a comic, numbered from 1.</summary>
    private static async Task<IResult> PageAsync(Guid id, int n, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, IMemoryCache cache, HttpContext http)
    {
        var book = await Visible(db, user, id);
        if (book is null || book.Format != BookFormat.Cbz) return Results.NotFound();
        var path = storage.BookPath(book);
        if (!File.Exists(path)) return Results.NotFound();
        using var zip = ZipFile.OpenRead(path);
        var pages = PageNames(cache, id, path, zip);
        if (n < 1 || n > pages.Length || zip.GetEntry(pages[n - 1]) is not { } entry) return Results.NotFound();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue / 2));
        await using (var s = entry.Open()) await s.CopyToAsync(ms);
        http.Response.Headers.CacheControl = "private, max-age=86400";
        return Results.Bytes(ms.ToArray(), CbzHandler.ImageContentType(entry.FullName));
    }

    private const string LocationsKind = "locations";
    /// <summary>The reader splits a book every so many characters to tell how far along a spot is; the positions depend on that number.</summary>
    private const string LocationsKey = "1200";

    /// <summary>
    /// An EPUB's reading positions, which the page slider and percentages need. Working them out means reading the whole
    /// book in the browser, so the first device to open a book does it and saves them here for every other device and reader.
    /// </summary>
    private static async Task<IResult> GetLocationsAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db, HttpContext http)
    {
        var userId = user.UserId();
        var json = await db.BookInsights.Where(i => i.BookId == id && i.Kind == LocationsKind && i.Key == LocationsKey && (i.Book!.OwnerId == userId || i.Book.Shared))
            .Select(i => i.Json).FirstOrDefaultAsync();
        if (json is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, max-age=86400";
        return Results.Text(json, "application/json");
    }

    private static async Task<IResult> PutLocationsAsync(Guid id, List<string> body, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var book = await Visible(db, user, id);
        if (book is null || book.Format != BookFormat.Epub) return Results.NotFound();
        if (body.Count is 0 or > 50_000 || body.Any(l => l is null || l.Length > 400 || !l.StartsWith("epubcfi(", StringComparison.Ordinal) || !l.EndsWith(')')))
            return Results.BadRequest(new { error = "Those aren't reading positions." });
        // The first one saved stays: the positions are the same whoever works them out.
        if (!await db.BookInsights.AnyAsync(i => i.BookId == id && i.Kind == LocationsKind && i.Key == LocationsKey))
        {
            db.BookInsights.Add(new BookInsight { BookId = id, Kind = LocationsKind, Key = LocationsKey, Json = System.Text.Json.JsonSerializer.Serialize(body), Model = "reader" });
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException) { } // another device saved them at the same moment
        }
        return Results.NoContent();
    }

    private static async Task<IResult> GetProgressAsync(Guid id, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        if (!await db.Books.AnyAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
        var p = await db.ReadingProgress.FirstOrDefaultAsync(x => x.BookId == id && x.UserId == userId);
        return Results.Ok(p is null ? new ProgressDto(null, 0, null) : new ProgressDto(p.Location, p.Percent, p.UpdatedAt));
    }

    private static async Task<IResult> PutProgressAsync(Guid id, ProgressDto body, ClaimsPrincipal user, ApplicationDbContext db)
    {
        var userId = user.UserId();
        if (!await db.Books.AnyAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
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
        if (p.Percent >= 0.99) p.FinishedAt ??= p.UpdatedAt;
        await db.SaveChangesAsync();
        return Results.Ok(new ProgressDto(p.Location, p.Percent, p.UpdatedAt));
    }

    /// <summary>Applies a result picked from the Open Library search to a book.</summary>
    private static async Task<IResult> ApplyMetadataAsync(Guid id, ApplyMetadata body, ClaimsPrincipal user,
        ApplicationDbContext db, OpenLibraryClient openLibrary, BookStorage storage, Library library, CancellationToken ct)
    {
        var book = await db.Books.Include(b => b.Tags).FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == user.UserId(), ct);
        if (book is null) return Results.NotFound();

        if (Text.Clean(body.Title) is { } title) { book.Title = Text.Truncate(title, 500)!; book.SortTitle = Text.SortTitle(book.Title); }
        if (Text.Clean(body.Authors) is { } authors) book.Authors = Text.Truncate(authors, 500);
        if (body.Year is > 0 and < 3000) book.PublishedYear = body.Year;
        if (Text.Clean(body.Isbn) is { } isbn) book.Isbn = Text.Truncate(isbn, 20);
        if (Text.Clean(body.Publisher) is { } publisher) book.Publisher = Text.Truncate(publisher, 300);
        if (body.Subjects is { Count: > 0 } && book.Tags.Count == 0) SetTags(book, body.Subjects.Take(5));

        string? warning = null;
        try
        {
            if (body.Description && body.Key is not null && await openLibrary.DescriptionAsync(body.Key, ct) is { } description)
                book.Description = Text.Truncate(description.Trim(), 8000);
            if (body.Cover && body.CoverId is { } coverId && await openLibrary.CoverAsync(coverId, ct) is { } cover)
            {
                await storage.SaveCoverAsync(book.Id, cover, ct);
                book.CoverContentType = "image/jpeg";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            warning = "Open Library didn't answer, so the cover or description wasn't updated.";
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(new { book = await library.GetAsync(user.UserId(), id), warning });
    }
}

using System.Globalization;
using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

/// <summary>Library folders: places on the server whose books show up in Folio.</summary>
public static class FolderEndpoints
{
    /// <summary>OwnerId left out means the admin's own library.</summary>
    public record NewFolder(string? Path, string? OwnerId, bool Shared);
    public record FolderChange(string? Path, bool? Shared);

    public static void MapFolderApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/admin/folders")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

        api.MapGet("/", ListAsync);
        api.MapPost("/", AddAsync);
        api.MapPatch("/{id:int}", ChangeAsync);
        api.MapDelete("/{id:int}", RemoveAsync);
        api.MapPost("/{id:int}/scan", ScanAsync);
        api.MapGet("/{id:int}/files", FilesAsync);
        api.MapDelete("/{id:int}/missing", RemoveMissingAsync);
    }

    private static async Task<IResult> ListAsync(ApplicationDbContext db)
    {
        var folders = await db.LibraryFolders.AsNoTracking().OrderBy(f => f.Path)
            .Select(f => new { f, Owner = db.Users.Where(u => u.Id == f.OwnerId).Select(u => u.Email).FirstOrDefault() }).ToListAsync();
        var counts = await db.FolderFiles.GroupBy(f => new { f.FolderId, f.State, Removed = f.BookId == null, Missing = f.MissingSince != null })
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var scans = await db.Jobs.AsNoTracking().Where(j => j.Kind == JobKinds.ScanFolder && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToListAsync();
        return Results.Ok(folders.Select(x =>
        {
            int Count(Func<FolderFileState, bool, bool, bool> which) => counts.Where(c => c.Key.FolderId == x.f.Id && which(c.Key.State, c.Key.Removed, c.Key.Missing)).Sum(c => c.Count);
            var scan = scans.FirstOrDefault(j => j.Input == x.f.Id.ToString(CultureInfo.InvariantCulture));
            return new
            {
                x.f.Id, x.f.Path, x.Owner, x.f.Shared, x.f.ScannedAt, x.f.Problem,
                books = Count((s, removed, _) => s == FolderFileState.Book && !removed),
                missing = Count((s, removed, gone) => s == FolderFileState.Book && !removed && gone),
                skipped = Count((s, removed, _) => s != FolderFileState.Book || removed),
                scan = scan is null ? null : new { progress = scan.Progress, message = scan.Status == JobStatus.Queued ? "Waiting to start" : scan.Message },
            };
        }));
    }

    private static async Task<IResult> AddAsync(NewFolder body, ClaimsPrincipal me, ApplicationDbContext db, LibraryFolders folders, FolderWatcher watcher, ActivityLog activity)
    {
        var owner = string.IsNullOrEmpty(body.OwnerId) ? me.UserId() : body.OwnerId;
        if (!await db.Users.AnyAsync(u => u.Id == owner)) return Results.BadRequest(new { error = "That person doesn't have an account any more." });
        var (path, error) = await folders.CheckPathAsync(body.Path, owner);
        if (path is null) return Results.BadRequest(new { error });
        var folder = new LibraryFolder { Path = path, OwnerId = owner, Shared = body.Shared };
        db.LibraryFolders.Add(folder);
        await db.SaveChangesAsync();
        await activity.AdminAsync($"Added the library folder {path}");
        await folders.EnqueueAsync(folder.Id);
        watcher.Refresh();
        return Results.Ok(new { folder.Id, folder.Path });
    }

    private static async Task<IResult> ChangeAsync(int id, FolderChange body, ApplicationDbContext db, LibraryFolders folders, FolderWatcher watcher, ActivityLog activity)
    {
        var folder = await db.LibraryFolders.FindAsync(id);
        if (folder is null) return Results.NotFound();
        if (body.Path is not null)
        {
            var (path, error) = await folders.CheckPathAsync(body.Path, folder.OwnerId, except: id);
            if (path is null) return Results.BadRequest(new { error });
            if (path != folder.Path)
            {
                await activity.AdminAsync($"Moved the library folder {folder.Path} to {path}");
                await folders.MoveAsync(folder, path);
                await folders.EnqueueAsync(id);
                watcher.Refresh();
            }
        }
        if (body.Shared is { } shared && shared != folder.Shared)
        {
            folder.Shared = shared;
            await db.SaveChangesAsync();
            var ids = folders.BookIds(id);
            await db.Books.Where(b => ids.Contains(b.Id)).ExecuteUpdateAsync(s => s.SetProperty(b => b.Shared, shared));
            await activity.AdminAsync(shared ? $"Shared the books in {folder.Path} with everyone" : $"Stopped sharing the books in {folder.Path}");
        }
        return Results.Ok(new { folder.Id, folder.Path, folder.Shared });
    }

    /// <summary>Takes the folder and its books off Folio. The files stay.</summary>
    private static async Task<IResult> RemoveAsync(int id, ApplicationDbContext db, LibraryFolders folders, FolderWatcher watcher, JobRunner runner, ActivityLog activity)
    {
        var folder = await db.LibraryFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id);
        if (folder is null) return Results.NotFound();
        var input = id.ToString(CultureInfo.InvariantCulture);
        await db.Jobs.Where(j => j.Kind == JobKinds.ScanFolder && j.Input == input && j.Status == JobStatus.Queued).ExecuteDeleteAsync();
        foreach (var job in await db.Jobs.Where(j => j.Kind == JobKinds.ScanFolder && j.Input == input && j.Status == JobStatus.Running).Select(j => j.Id).ToListAsync())
        {
            runner.Cancel(job);
            for (var i = 0; i < 50 && runner.RunningIds.Contains(job); i++) await Task.Delay(100);   // so it can't add one more book
        }
        var books = await folders.RemoveBooksAsync(await folders.BookIds(id).ToListAsync());
        await db.LibraryFolders.Where(f => f.Id == id).ExecuteDeleteAsync();
        await activity.AdminAsync($"Took the library folder {folder.Path} off Folio, with {books} books");
        watcher.Refresh();
        return Results.Ok(new { books });
    }

    /// <summary>Looks through the folder now. again=true also gives another chance to files that were skipped or removed in Folio.</summary>
    private static async Task<IResult> ScanAsync(int id, bool? again, ApplicationDbContext db, LibraryFolders folders)
    {
        if (!await db.LibraryFolders.AnyAsync(f => f.Id == id)) return Results.NotFound();
        if (again == true) await db.FolderFiles.Where(f => f.FolderId == id && (f.State != FolderFileState.Book || f.BookId == null)).ExecuteDeleteAsync();
        await folders.EnqueueAsync(id);
        return Results.Accepted();
    }

    /// <summary>The files that need a look: missing, skipped, or removed in Folio.</summary>
    private static async Task<IResult> FilesAsync(int id, ApplicationDbContext db) =>
        Results.Ok((await db.FolderFiles.AsNoTracking().Include(f => f.Book)
                .Where(f => f.FolderId == id && (f.State != FolderFileState.Book || f.BookId == null || f.MissingSince != null || f.Note != null))
                .OrderBy(f => f.Path).Take(500).ToListAsync())
            .Select(f => new
            {
                f.Path, f.BookId, title = f.Book?.Title,
                state = f.State == FolderFileState.Rejected ? "rejected" : f.BookId is null ? "removed" : f.MissingSince is not null ? "missing" : f.State == FolderFileState.Duplicate ? "duplicate" : "problem",
                f.Note, f.MissingSince,
            }));

    private static async Task<IResult> RemoveMissingAsync(int id, ApplicationDbContext db, LibraryFolders folders, ActivityLog activity)
    {
        var folder = await db.LibraryFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id);
        if (folder is null) return Results.NotFound();
        if (!Directory.Exists(folder.Path)) return Results.Conflict(new { error = "Folio can't reach this folder right now, so it can't tell which books are really gone." });
        var rows = await db.FolderFiles.AsNoTracking().Where(f => f.FolderId == id && f.State == FolderFileState.Book && f.MissingSince != null).ToListAsync();
        rows.RemoveAll(f => File.Exists(Path.Combine(folder.Path, f.Path)));   // back since the last look
        var books = await folders.RemoveBooksAsync([.. rows.Where(f => f.BookId is not null).Select(f => f.BookId!.Value)]);
        foreach (var some in rows.Select(f => f.Path).Chunk(200)) await db.FolderFiles.Where(f => f.FolderId == id && some.Contains(f.Path)).ExecuteDeleteAsync();
        if (books > 0) await activity.AdminAsync($"Removed {books} books whose files are gone from {folder.Path}");
        return Results.Ok(new { books });
    }
}

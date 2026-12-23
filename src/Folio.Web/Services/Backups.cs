using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public record BackupInfo(string Name, long Size, DateTimeOffset CreatedAt);

/// <summary>Database snapshots and full-server backup archives.</summary>
public class BackupService(IOptions<FolioOptions> options, ServerSettings settings, ApplicationDbContext db, ILogger<BackupService> logger)
{
    private string DataPath => Path.GetFullPath(options.Value.DataPath);
    public string BackupFolder => Path.Combine(DataPath, "backups");

    public List<BackupInfo> List()
    {
        if (!Directory.Exists(BackupFolder)) return [];
        return new DirectoryInfo(BackupFolder).GetFiles("folio-*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupInfo(f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)))
            .ToList();
    }

    public string? PathFor(string name)
    {
        // Only plain names that List() would return; no paths.
        if (name.Contains('/') || name.Contains('\\') || !name.StartsWith("folio-") || !name.EndsWith(".db")) return null;
        var path = Path.Combine(BackupFolder, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Copies the live database into a consistent snapshot file.</summary>
    public async Task SnapshotDatabaseAsync(string destination)
    {
        var source = (SqliteConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString());
            await dest.OpenAsync();
            source.BackupDatabase(dest);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <param name="label">Marks a backup made for a reason, e.g. "before-restore". Those don't push older ones out.</param>
    public async Task<BackupInfo> CreateAsync(string? label = null)
    {
        Directory.CreateDirectory(BackupFolder);
        var name = $"folio-{DateTime.UtcNow:yyyyMMdd-HHmmss}{(label is null ? "" : "-" + label)}.db";
        var path = Path.Combine(BackupFolder, name);
        await SnapshotDatabaseAsync(path);
        if (label is null) await PruneAsync();
        logger.LogInformation("Database backed up to {Path}", path);
        var info = new FileInfo(path);
        return new BackupInfo(name, info.Length, DateTimeOffset.UtcNow);
    }

    private async Task PruneAsync()
    {
        foreach (var old in List().Skip(await settings.NumberAsync(NumberSetting.BackupKeep)))
            File.Delete(Path.Combine(BackupFolder, old.Name));
    }

    /// <summary>
    /// A zip of everything needed to restore the server: a database snapshot plus every book file and cover.
    /// Written to a temporary file that is deleted when the returned stream is closed.
    /// </summary>
    public async Task<FileStream> FullArchiveAsync()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"folio-snap-{Guid.NewGuid():N}.db");
        var tempZip = Path.Combine(Path.GetTempPath(), $"folio-full-{Guid.NewGuid():N}.zip");
        try
        {
            await SnapshotDatabaseAsync(tempDb);
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(tempDb, "folio.db", CompressionLevel.Optimal);
                foreach (var folder in new[] { "books", "covers", "fonts" })
                {
                    var dir = Path.Combine(DataPath, folder);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.EnumerateFiles(dir))
                        zip.CreateEntryFromFile(file, $"{folder}/{Path.GetFileName(file)}", CompressionLevel.NoCompression);
                }
                var readme = zip.CreateEntry("RESTORE.txt");
                await using var w = new StreamWriter(readme.Open());
                await w.WriteAsync("To restore: stop Folio, put folio.db, books/, covers/ and fonts/ into the data folder (Folio:DataPath), then start Folio.\nOr sign in to a running Folio as an admin and choose this zip under Server admin, Health and backups, Restore.\n");
            }
            return new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }
}

/// <summary>Takes a database snapshot every so many hours (set on the admin page; 0 turns it off).</summary>
public class AutomaticBackupService(IServiceScopeFactory scopes, ILogger<AutomaticBackupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var backups = scope.ServiceProvider.GetRequiredService<BackupService>();
                var hours = await scope.ServiceProvider.GetRequiredService<ServerSettings>().NumberAsync(NumberSetting.BackupHours);
                var newest = backups.List().FirstOrDefault();
                if (hours > 0 && (newest is null || DateTimeOffset.UtcNow - newest.CreatedAt >= TimeSpan.FromHours(hours)))
                    await backups.CreateAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Automatic backup failed");
            }
            await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
        }
    }
}

/// <summary>Exports one user's library: their book files, custom covers, and all their data as JSON and Markdown.</summary>
public class LibraryExporter(ApplicationDbContext db, BookStorage storage)
{
    public async Task<FileStream> ExportAsync(string userId, string userName)
    {
        var books = await db.Books.Where(b => b.OwnerId == userId).Include(b => b.Tags).OrderBy(b => b.SortTitle ?? b.Title).ToListAsync();
        var shelves = await db.Shelves.Where(s => s.OwnerId == userId).Include(s => s.Books).OrderBy(s => s.Position).ToListAsync();
        var progress = await db.ReadingProgress.Where(p => p.UserId == userId).ToListAsync();
        var notes = await db.Annotations.Where(a => a.UserId == userId).Include(a => a.Book).ToListAsync();
        var days = await db.ReadingDays.Where(d => d.UserId == userId).ToListAsync();

        var temp = Path.Combine(Path.GetTempPath(), $"folio-export-{Guid.NewGuid():N}.zip");
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new Dictionary<Guid, string>();
            foreach (var b in books)
            {
                var path = storage.BookPath(b.Id, b.Format);
                if (!File.Exists(path)) continue;
                var name = UniqueName(names, $"{SafeName(b.Authors?.Split(',')[0] ?? "Unknown")} - {SafeName(b.Title)}", "." + b.Format.ToString().ToLowerInvariant());
                fileNames[b.Id] = "books/" + name;
                zip.CreateEntryFromFile(path, "books/" + name, CompressionLevel.NoCompression);
                var cover = storage.CoverPath(b.Id);
                if (File.Exists(cover) && b.CoverContentType is not null)
                    zip.CreateEntryFromFile(cover, $"covers/{b.Id:N}{CoverExtension(b.CoverContentType)}", CompressionLevel.NoCompression);
            }

            var data = new
            {
                exportedAt = DateTimeOffset.UtcNow,
                user = userName,
                books = books.Select(b => new
                {
                    b.Id, file = fileNames.GetValueOrDefault(b.Id), format = b.Format.ToString(), b.Title, b.Authors, b.Series, b.SeriesIndex,
                    b.Description, b.Publisher, b.Language, b.Isbn, b.PublishedYear, b.Rating, b.PageCount, b.AddedAt, b.Shared,
                    tags = b.Tags.Select(t => t.Name),
                    progress = progress.Where(p => p.BookId == b.Id).Select(p => new { p.Location, p.Percent, p.UpdatedAt, p.FinishedAt }).FirstOrDefault(),
                }),
                shelves = shelves.Select(s => new { s.Name, s.Description, s.Wood, s.Decor, sort = s.Sort.ToString(), books = s.Books.Where(x => !x.Excluded).OrderBy(x => x.Position).Select(x => x.BookId),
                    rules = ShelfRules.FromJson(s.RulesJson), keptOff = s.Books.Where(x => x.Excluded).Select(x => x.BookId) }),
                annotations = notes.Select(a => new { a.BookId, kind = a.Kind.ToString(), a.Location, a.Quote, a.Note, a.Color, a.Chapter, a.Percent, a.CreatedAt }),
                readingDays = days.Select(d => new { d.Date, d.BookId, d.Seconds, d.Pages }),
            };
            var json = zip.CreateEntry("library.json");
            await using (var s = json.Open())
                await JsonSerializer.SerializeAsync(s, data, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });

            var md = new StringBuilder("# My highlights and notes\n\n");
            foreach (var group in notes.GroupBy(a => a.Book!).OrderBy(g => g.Key.SortTitle ?? g.Key.Title))
                AnnotationEndpoints.WriteBook(md, group.Key.Title, group.Key.Authors, group.ToList(), headingLevel: 2);
            var notesEntry = zip.CreateEntry("notes.md");
            await using (var w = new StreamWriter(notesEntry.Open()))
                await w.WriteAsync(md.ToString());
        }
        return new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
    }

    private static string CoverExtension(string type) => type switch { "image/png" => ".png", "image/webp" => ".webp", "image/gif" => ".gif", _ => ".jpg" };

    public static string SafeName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat([':', '*', '?', '"', '<', '>', '|', '/', '\\']).ToHashSet();
        var clean = new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return clean.Length > 80 ? clean[..80] : clean.Length == 0 ? "untitled" : clean;
    }

    private static string UniqueName(HashSet<string> used, string stem, string ext)
    {
        var name = stem + ext;
        for (var i = 2; !used.Add(name); i++) name = $"{stem} ({i}){ext}";
        return name;
    }
}

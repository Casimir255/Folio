using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services.Kindle;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>What one look through a folder did. Waiting counts files that were still being copied.</summary>
public record ScanResult(int Added, int Updated, int Moved, int Missing, int Waiting, string? Problem = null)
{
    public override string ToString() => Problem ?? $"{Added} added, {Updated} updated, {Moved} moved, {Missing} missing";
}

/// <summary>
/// Folders on the server whose books show up in Folio. Folio only ever reads them: books are opened where they are, and
/// removing one in Folio leaves its file alone. Kindle books are turned into EPUBs, which are kept in Folio's own storage.
/// </summary>
public class LibraryFolders(ApplicationDbContext db, BookStorage storage, FormatRegistry formats, JobQueue jobs, SearchIndex search,
    IOptions<FolioOptions> options, ILogger<LibraryFolders> logger)
{
    /// <summary>A file changed this recently may still be on its way in.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);
    private const long MaxCoverBytes = 10 * 1024 * 1024;

    // Links are skipped: they could lead out of the folder, or round in circles.
    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    private static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Inside(string path, string folder) =>
        (path + Path.DirectorySeparatorChar).StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, PathCase);

    /// <summary>The folder's full path, or why it can't be used.</summary>
    public async Task<(string? Path, string? Error)> CheckPathAsync(string? typed, string ownerId, int? except = null)
    {
        typed = typed?.Trim();
        if (string.IsNullOrEmpty(typed) || typed.Length > 1000 || typed.Contains('\0') || !Path.IsPathFullyQualified(typed))
            return (null, "Enter the folder's full path, like /books.");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(typed));
        if (!Directory.Exists(path))
            return (null, $"Folio can't see a folder at {path}. In Docker, add it to the volumes in docker-compose.yml first, then use the path on the right of the colon.");
        var real = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Value.DataPath));
        if (Inside(real, data) || Inside(data, real)) return (null, "That folder holds Folio's own data. Pick one with only your books.");
        foreach (var other in await db.LibraryFolders.AsNoTracking().Where(f => f.OwnerId == ownerId && f.Id != except).ToListAsync())
            if (Inside(path, other.Path) || Inside(other.Path, path)) return (null, $"That overlaps with {other.Path}, which is already a library folder.");
        return (path, null);
    }

    public Task<Job> EnqueueAsync(int folderId) =>
        jobs.EnqueueAsync(JobKinds.ScanFolder, input: folderId.ToString(CultureInfo.InvariantCulture), priority: JobQueue.Low);

    /// <summary>The books that came from a folder.</summary>
    public IQueryable<Guid> BookIds(int folderId) =>
        db.FolderFiles.Where(f => f.FolderId == folderId && f.State == FolderFileState.Book && f.BookId != null).Select(f => f.BookId!.Value);

    /// <summary>Points a folder's books at a new place, for when the folder itself was moved.</summary>
    public async Task MoveAsync(LibraryFolder folder, string path)
    {
        folder.Path = path;
        folder.Problem = null;
        var files = await db.FolderFiles.Include(f => f.Book).Where(f => f.FolderId == folder.Id && f.State == FolderFileState.Book && f.BookId != null).ToListAsync();
        foreach (var f in files) f.Book!.LinkedPath = Path.Combine(path, f.Path);
        await db.SaveChangesAsync();
    }

    /// <summary>Takes books out of Folio, with everyone's place and notes in them. Files in a library folder stay.</summary>
    public async Task<int> RemoveBooksAsync(IReadOnlyList<Guid> ids)
    {
        foreach (var some in ids.Chunk(200))
        {
            await db.Books.Where(b => some.Contains(b.Id)).ExecuteDeleteAsync();
            foreach (var id in some) { await search.RemoveAsync(id); storage.Delete(id); }
        }
        return ids.Count;
    }

    public async Task<ScanResult> ScanAsync(int folderId, JobContext context, CancellationToken ct)
    {
        var folder = await db.LibraryFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == folderId, ct);
        if (folder is null) return new(0, 0, 0, 0, 0, "The folder was taken off Folio.");
        await context.ReportAsync(0, "Looking for books");

        var rows = await db.FolderFiles.AsNoTracking().Where(f => f.FolderId == folderId).ToDictionaryAsync(f => f.Path, ct);
        var known = rows.Values.Count(r => r is { State: FolderFileState.Book, BookId: not null, MissingSince: null });

        List<FileInfo> files;
        try
        {
            files = [.. new DirectoryInfo(folder.Path).EnumerateFiles("*", Walk).Where(f => formats.ForFileName(f.Name) is not null)];
            files = WithoutExtraKindle(files, f => rows.GetValueOrDefault(Path.GetRelativePath(folder.Path, f.FullName)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return await DoneAsync(new(0, 0, 0, 0, 0, e is UnauthorizedAccessException ? "Folio isn't allowed to read this folder." : "Folio can't reach this folder. If it's on another disk, check that it's connected."));
        }
        // An unplugged disk often leaves an empty folder behind. That mustn't look like every book was deleted.
        if (files.Count == 0 && known > 0)
            return await DoneAsync(new(0, 0, 0, 0, 0, "There are no books in this folder any more. If it's on another disk, check that it's connected. Nothing was changed in Folio."));

        var seen = new HashSet<string>();
        int added = 0, updated = 0, moved = 0, missing = 0, waiting = 0, n = 0;
        foreach (var file in files.OrderBy(f => f.FullName, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            n++;
            var path = Path.GetRelativePath(folder.Path, file.FullName);
            seen.Add(path);
            long size, changed;
            try { (size, changed) = (file.Length, file.LastWriteTimeUtc.Ticks); }
            catch (IOException) { continue; }   // gone again since the list was made

            var row = rows.GetValueOrDefault(path);
            if (row is not null && row.Size == size && row.Changed == changed)
            {
                // The EPUB made from a Kindle book can be gone, for instance after restoring only the database.
                if (row is { State: FolderFileState.Book, BookId: { } made } && KindleConverter.IsKindle(path) && !File.Exists(storage.OwnPath(made, BookFormat.Epub)))
                {
                    try { await ConvertAsync(made, file.FullName, ct); updated++; }
                    catch (Exception e) when (e is InvalidBookException or IOException or UnauthorizedAccessException) { logger.LogWarning(e, "Couldn't convert {File} again", file.FullName); }
                }
                if (row.MissingSince is null) continue;
                row.MissingSince = null;
                await SaveAsync(row, isNew: false);
                continue;
            }
            var age = DateTime.UtcNow.Ticks - changed;
            if (age >= 0 && age < Settle.Ticks) { waiting++; continue; }

            // A long first scan lets newly uploaded books be indexed in between; it carries on from here afterwards.
            if (await context.UrgentWaitingAsync()) throw JobContext.Yield();
            await context.ReportAsync((double)n / files.Count, $"Reading {file.Name}");
            var isNew = row is null;
            row ??= new FolderFile { FolderId = folderId, Path = path };
            (row.Size, row.Changed, row.MissingSince) = (size, changed, null);
            try
            {
                if (row is { State: FolderFileState.Book, BookId: null } && !isNew) await SaveAsync(row, isNew);   // removed in Folio: leave it out
                else if (!isNew && row is { State: FolderFileState.Book, BookId: { } id }) { if (await UpdateAsync(row, id, file, ct)) updated++; }
                else switch (await AddAsync(folder, row, isNew, file, ct))
                {
                    case Outcome.Added: added++; break;
                    case Outcome.Moved: moved++; break;
                }
                rows[path] = row;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Tried again on every scan, since fixing permissions doesn't change the file.
                row.Changed = 0;
                if (row.State != FolderFileState.Book || isNew) row.State = FolderFileState.Rejected;
                row.Note = e is UnauthorizedAccessException ? "Folio isn't allowed to read this file." : "This file couldn't be read.";
                await SaveAsync(row, isNew);
            }
        }

        foreach (var row in await db.FolderFiles.AsNoTracking().Where(f => f.FolderId == folderId).ToListAsync(ct))
        {
            if (seen.Contains(row.Path)) continue;
            if (row is not { State: FolderFileState.Book, BookId: { } id }) { await RemoveRowAsync(row); continue; }
            // Another copy of the same file is still here: read that one.
            var copy = rows.Values.FirstOrDefault(r => r.State == FolderFileState.Duplicate && r.BookId == id && seen.Contains(r.Path));
            if (copy is not null)
            {
                await RemoveRowAsync(row);
                (copy.State, copy.Note) = (FolderFileState.Book, null);
                await LinkAsync(id, Path.Combine(folder.Path, copy.Path));
                await SaveAsync(copy, isNew: false);
                moved++;
            }
            else if (row.MissingSince is null)
            {
                row.MissingSince = DateTimeOffset.UtcNow;
                await SaveAsync(row, isNew: false);
                missing++;
            }
        }
        return await DoneAsync(new(added, updated, moved, missing, waiting));

        async Task<ScanResult> DoneAsync(ScanResult result)
        {
            await db.LibraryFolders.Where(f => f.Id == folderId).ExecuteUpdateAsync(s => s
                .SetProperty(f => f.ScannedAt, DateTimeOffset.UtcNow).SetProperty(f => f.Problem, result.Problem), CancellationToken.None);
            if (result.Problem is not null) logger.LogWarning("Library folder {Path}: {Problem}", folder.Path, result.Problem);
            return result;
        }
    }

    private enum Outcome { Added, Moved, Skipped }

    private static async Task<string> HashAsync(FileInfo file, CancellationToken ct)
    {
        await using var s = file.OpenRead();
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }

    private async Task<Outcome> AddAsync(LibraryFolder folder, FolderFile row, bool isNew, FileInfo file, CancellationToken ct)
    {
        var hash = await HashAsync(file, ct);
        var same = await db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.OwnerId == folder.OwnerId && b.Sha256 == hash, ct);
        if (same is not null)
        {
            row.BookId = same.Id;
            if (same.LinkedPath != file.FullName && File.Exists(storage.SourcePath(same)))
            {
                (row.State, row.Note) = (FolderFileState.Duplicate, $"The same file as “{same.Title}”, which is already in the library.");
                await SaveAsync(row, isNew);
                return Outcome.Skipped;
            }
            // The same book somewhere else: it was moved or renamed, or its stored file was lost. Its notes and places stay.
            await db.FolderFiles.Where(f => f.BookId == same.Id && f.State == FolderFileState.Book && !(f.FolderId == row.FolderId && f.Path == row.Path)).ExecuteDeleteAsync(ct);
            if (KindleConverter.IsKindle(file.Name) && !File.Exists(storage.OwnPath(same.Id, BookFormat.Epub)))
            {
                try { await ConvertAsync(same.Id, file.FullName, ct); }
                catch (InvalidBookException e) { logger.LogWarning(e, "Couldn't convert {File} again", file.FullName); }
            }
            await LinkAsync(same.Id, file.FullName);
            (row.State, row.Note) = (FolderFileState.Book, null);
            await SaveAsync(row, isNew);
            return Outcome.Moved;
        }

        var handler = formats.ForFileName(file.Name)!;
        BookMetadata meta;
        var id = Guid.NewGuid();
        try
        {
            var path = KindleConverter.IsKindle(file.Name) ? await ConvertAsync(id, file.FullName, ct) : file.FullName;
            meta = await handler.ReadMetadataAsync(path, Path.GetFileNameWithoutExtension(file.Name));
        }
        catch (InvalidBookException e)
        {
            storage.Delete(id);
            (row.State, row.BookId, row.Note) = (FolderFileState.Rejected, null, e.Message);
            await SaveAsync(row, isNew);
            return Outcome.Skipped;
        }

        var (side, tags) = Sidecar(file, meta);
        var book = BookImportService.NewBook(folder.OwnerId, handler.Format, side, file.Name, file.Length, hash);
        book.Id = id;
        book.LinkedPath = file.FullName;
        book.Shared = folder.Shared;
        foreach (var t in tags) book.Tags.Add(new BookTag { BookId = book.Id, Name = t });
        if (side.Cover is not null) await storage.SaveCoverAsync(book.Id, side.Cover, ct);
        (row.State, row.BookId, row.Note) = (FolderFileState.Book, book.Id, null);
        db.Books.Add(book);
        try { await SaveAsync(row, isNew); }
        catch { storage.Delete(book.Id); throw; }
        finally
        {
            foreach (var t in book.Tags.ToList()) db.Entry(t).State = EntityState.Detached;
            db.Entry(book).State = EntityState.Detached;
        }
        await jobs.EnqueueAsync(JobKinds.Index, book.Id, priority: JobQueue.Low);
        return Outcome.Added;
    }

    /// <summary>The file was replaced or edited. Details people may have changed in Folio are kept.</summary>
    private async Task<bool> UpdateAsync(FolderFile row, Guid bookId, FileInfo file, CancellationToken ct)
    {
        row.Note = null;
        var hash = await HashAsync(file, ct);
        var book = await db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, ct);
        var changed = book is not null && book.Sha256 != hash;
        if (changed)
        {
            // Two books with the same contents can't both be in one library; this one keeps its old fingerprint.
            var taken = await db.Books.AnyAsync(b => b.OwnerId == book!.OwnerId && b.Sha256 == hash, ct);
            int? pages = null;
            try
            {
                var path = KindleConverter.IsKindle(file.Name) ? await ConvertAsync(bookId, file.FullName, ct) : file.FullName;
                pages = (await formats.For(book!.Format).ReadMetadataAsync(path, book.Title)).PageCount;
            }
            catch (InvalidBookException e) { row.Note = e.Message; }
            await db.Books.Where(b => b.Id == bookId).ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Sha256, b => taken ? b.Sha256 : hash)
                .SetProperty(b => b.FileSize, file.Length)
                .SetProperty(b => b.PageCount, b => pages ?? b.PageCount), ct);
            if (row.Note is null) await jobs.EnqueueAsync(JobKinds.Index, bookId, priority: JobQueue.Low);
        }
        await SaveAsync(row, isNew: false);
        return changed;
    }

    private Task LinkAsync(Guid bookId, string path) => db.Books.Where(b => b.Id == bookId).ExecuteUpdateAsync(s => s
        .SetProperty(b => b.LinkedPath, path).SetProperty(b => b.FileName, BookImportService.StoredName(Path.GetFileName(path))));

    /// <summary>Makes the EPUB that a Kindle book is read from, replacing an earlier one only once it is complete.</summary>
    private async Task<string> ConvertAsync(Guid bookId, string kindlePath, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"folio-{Guid.NewGuid():N}.epub");
        try
        {
            await KindleConverter.ConvertAsync(kindlePath, temp, ct);
            await storage.SaveBookAsync(bookId, BookFormat.Epub, temp, ct);
            return storage.OwnPath(bookId, BookFormat.Epub);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>
    /// Calibre often keeps the same book as an EPUB and for Kindle, side by side. One of them is enough: the EPUB, or else
    /// the newest Kindle format. Files Folio already knows stay, so nobody's place or notes in them go missing,
    /// and one it couldn't read (a copy-protected AZW, say) doesn't stand in the way of one it can.
    /// </summary>
    private static List<FileInfo> WithoutExtraKindle(List<FileInfo> files, Func<FileInfo, FolderFile?> row)
    {
        static string Stem(FileInfo f) => Path.Combine(f.DirectoryName!, Path.GetFileNameWithoutExtension(f.Name));
        static int Rank(FileInfo f) => KindleConverter.IsKindle(f.Name) ? 1 + KindleConverter.Extensions.ToList().FindIndex(e => f.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) : 0;
        static bool Counts(FileInfo f) => KindleConverter.IsKindle(f.Name) || f.Name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);
        var best = files.Where(f => Counts(f) && row(f)?.State != FolderFileState.Rejected).GroupBy(Stem, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Min(Rank), StringComparer.OrdinalIgnoreCase);
        return [.. files.Where(f => !KindleConverter.IsKindle(f.Name) || row(f) is not null || Rank(f) == best[Stem(f)])];
    }

    /// <summary>Saves one row, and lets go of it again so a big folder doesn't slow every later save down.</summary>
    private async Task SaveAsync(FolderFile row, bool isNew)
    {
        db.Entry(row).State = isNew ? EntityState.Added : EntityState.Modified;
        try { await db.SaveChangesAsync(CancellationToken.None); }
        finally { db.Entry(row).State = EntityState.Detached; }
    }

    private Task<int> RemoveRowAsync(FolderFile row) => db.FolderFiles.Where(f => f.FolderId == row.FolderId && f.Path == row.Path).ExecuteDeleteAsync();

    /// <summary>
    /// Calibre keeps each book in a folder of its own, with the details in metadata.opf and the cover in cover.jpg. Those
    /// are what the person sees in Calibre, so they win over what is inside the file.
    /// </summary>
    private (BookMetadata Meta, List<string> Tags) Sidecar(FileInfo file, BookMetadata meta)
    {
        var none = (meta, new List<string>());
        try
        {
            var dir = file.DirectoryName!;
            var opf = new FileInfo(Path.Combine(dir, "metadata.opf"));
            if (!opf.Exists || opf.Length > 2 * 1024 * 1024) return none;
            // Only when the folder holds one book (perhaps in several formats): otherwise whose details are they?
            if (Directory.EnumerateFiles(dir).Where(f => formats.ForFileName(f) is not null).Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) return none;

            using var reader = XmlReader.Create(opf.FullName, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var all = XDocument.Load(reader).Descendants().ToList();
            string? One(string name) => Text.Clean(all.FirstOrDefault(e => e.Name.LocalName == name)?.Value);
            string? Meta(string name) => Text.Clean(all.FirstOrDefault(e => e.Name.LocalName == "meta" && (string?)e.Attribute("name") == name)?.Attribute("content")?.Value);
            var authors = all.Where(e => e.Name.LocalName == "creator" && (e.Attributes().FirstOrDefault(a => a.Name.LocalName == "role")?.Value ?? "aut") == "aut")
                .Select(e => Text.Clean(e.Value)).Where(a => a is not null).Distinct().ToList();
            var isbn = all.Where(e => e.Name.LocalName == "identifier" && e.Attributes().Any(a => a.Name.LocalName == "scheme" && a.Value.Equals("ISBN", StringComparison.OrdinalIgnoreCase)))
                .Select(e => new string([.. e.Value.Where(c => char.IsDigit(c) || c == 'X')])).FirstOrDefault(i => i.Length is 10 or 13);
            var tags = all.Where(e => e.Name.LocalName == "subject").Select(e => Text.Truncate(Text.Clean(e.Value), 60)).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
            var series = Meta("calibre:series");

            var cover = new FileInfo(Path.Combine(dir, "cover.jpg"));
            var hasCover = cover.Exists && cover.Length is > 0 and <= MaxCoverBytes && !cover.Attributes.HasFlag(FileAttributes.ReparsePoint);
            return (meta with
            {
                Title = Text.Truncate(One("title"), 500) ?? meta.Title,
                Authors = authors.Count > 0 ? Text.Truncate(string.Join(", ", authors), 500) : meta.Authors,
                Description = Text.Truncate(Text.StripTags(One("description")), 8000) ?? meta.Description,
                Publisher = Text.Truncate(One("publisher"), 300) ?? meta.Publisher,
                Language = Text.Truncate(One("language"), 20) ?? meta.Language,
                Series = Text.Truncate(series, 300) ?? meta.Series,
                SeriesIndex = series is null ? meta.SeriesIndex : Text.Number(Meta("calibre:series_index")),
                Isbn = isbn ?? meta.Isbn,
                // Calibre writes the year 101 when it doesn't know the date.
                PublishedYear = Text.Year(One("date")) is { } year and > 101 ? year : meta.PublishedYear,
                Cover = hasCover ? File.ReadAllBytes(cover.FullName) : meta.Cover,
                CoverContentType = hasCover ? "image/jpeg" : meta.CoverContentType,
            }, tags);
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(e, "Couldn't read the details next to {File}", file.FullName);
            return none;
        }
    }
}

/// <summary>Looks through one library folder in the background.</summary>
public class ScanFolderJob(LibraryFolders folders, FolderWatcher watcher) : IJobHandler
{
    public string Kind => JobKinds.ScanFolder;
    public JobLane Lane => JobLane.General;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var id = int.Parse(job.Input!, CultureInfo.InvariantCulture);
        var result = await folders.ScanAsync(id, context, ct);
        if (result.Waiting > 0) watcher.Touch(id);   // come back for the files that were still being copied
        return result.ToString();
    }
}

/// <summary>
/// Notices changes in library folders and lines up a scan once things go quiet. Folders on a network disk often don't
/// tell, so every folder is also looked through on a timer.
/// </summary>
public class FolderWatcher(IServiceScopeFactory scopes, ILogger<FolderWatcher> logger) : BackgroundService
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(8), AtMost = TimeSpan.FromMinutes(2), Reload = TimeSpan.FromMinutes(1);
    private readonly Dictionary<int, (string Path, FileSystemWatcher Watcher)> _watchers = [];
    private readonly HashSet<int> _broken = [];
    private readonly HashSet<string> _cantWatch = [];
    private readonly Dictionary<int, (DateTime First, DateTime Last)> _touched = [];
    private volatile bool _stale = true;

    /// <summary>Something changed in a folder.</summary>
    public void Touch(int folderId)
    {
        var now = DateTime.UtcNow;
        lock (_touched) _touched[folderId] = _touched.TryGetValue(folderId, out var t) ? (t.First, now) : (now, now);
    }

    /// <summary>The list of folders changed.</summary>
    public void Refresh() => _stale = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var loaded = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_stale || DateTime.UtcNow - loaded > Reload)
                {
                    _stale = false;
                    loaded = DateTime.UtcNow;
                    await LoadAsync(stoppingToken);
                }
                await ScanTouchedAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogError(e, "Watching library folders hit a problem"); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { }
        }
        foreach (var w in _watchers.Values) w.Watcher.Dispose();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().LibraryFolders.AsNoTracking().ToListAsync(ct);
        foreach (var (id, w) in _watchers.ToList())
            if (all.All(f => f.Id != id || f.Path != w.Path) || !Directory.Exists(w.Path)) Drop(id);
        foreach (var f in all.Where(f => !_watchers.ContainsKey(f.Id) && Directory.Exists(f.Path))) Watch(f.Id, f.Path);

        if (all.Count == 0) return;
        var minutes = await scope.ServiceProvider.GetRequiredService<ServerSettings>().NumberAsync(NumberSetting.FolderScanMinutes);
        var folders = scope.ServiceProvider.GetRequiredService<LibraryFolders>();
        foreach (var f in all.Where(f => f.ScannedAt is null || minutes > 0 && DateTimeOffset.UtcNow - f.ScannedAt >= TimeSpan.FromMinutes(minutes)))
            await folders.EnqueueAsync(f.Id);
    }

    private void Watch(int id, string path)
    {
        FileSystemWatcher? w = null;
        try
        {
            w = new FileSystemWatcher(path) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            w.Created += (_, _) => Touch(id);
            w.Changed += (_, _) => Touch(id);
            w.Deleted += (_, _) => Touch(id);
            w.Renamed += (_, _) => Touch(id);
            // Too much at once, or the folder went away: look at everything, and watch afresh.
            w.Error += (_, _) => { Touch(id); lock (_broken) _broken.Add(id); };
            w.EnableRaisingEvents = true;
            _watchers[id] = (path, w);
            _cantWatch.Remove(path);
            Touch(id);   // for whatever changed before the watching began, like while Folio was off
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            w?.Dispose();
            // Said once: a big library can go past the system's limit on watched folders, and the timer still covers it.
            if (_cantWatch.Add(path)) logger.LogWarning(e, "Can't watch {Path} for changes, so new books there show up at the next regular scan", path);
        }
    }

    private void Drop(int id)
    {
        if (_watchers.Remove(id, out var w)) w.Watcher.Dispose();
    }

    private async Task ScanTouchedAsync(CancellationToken ct)
    {
        int[] broken;
        lock (_broken) { broken = [.. _broken]; _broken.Clear(); }
        foreach (var id in broken) { Drop(id); _stale = true; }

        var now = DateTime.UtcNow;
        List<int> due;
        lock (_touched) due = [.. _touched.Where(t => now - t.Value.Last > Quiet || now - t.Value.First > AtMost).Select(t => t.Key)];
        if (due.Count == 0) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var running = await db.Jobs.Where(j => j.Kind == JobKinds.ScanFolder && j.Status == JobStatus.Running).Select(j => j.Input).ToListAsync(ct);
        foreach (var id in due)
        {
            // A scan under way may already have passed the new file, so wait for it and look again.
            if (running.Contains(id.ToString(CultureInfo.InvariantCulture))) continue;
            lock (_touched) _touched.Remove(id);
            if (await db.LibraryFolders.AnyAsync(f => f.Id == id, ct)) await scope.ServiceProvider.GetRequiredService<LibraryFolders>().EnqueueAsync(id);
        }
    }
}

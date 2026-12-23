using System.IO.Compression;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>A backup that can't be used, with a reason an admin can read.</summary>
public class RestoreException(string message, Exception? inner = null) : Exception(message, inner);

public record RestoreResult(string SafetyBackup, int Files, int MissingBooks);

/// <summary>
/// Puts a backup back while the server runs. The current database is backed up first, and comes back by itself if
/// anything goes wrong. Book files are only ever added, never removed.
/// </summary>
public partial class RestoreService(IOptions<FolioOptions> options, IServiceScopeFactory scopes, BackupService backups, JobRunner jobs, VectorIndex vectors, SettingsCache settings, ILogger<RestoreService> logger)
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    // Exactly the names BookStorage writes, so nothing in a zip can land anywhere else.
    [GeneratedRegex(@"^(books/[0-9a-f]{32}\.(epub|pdf|cbz)|(covers|fonts)/[0-9a-f]{32})$")]
    private static partial Regex StoredFile();

    /// <summary>Restores from a file: a database snapshot, or the zip made by "Download full backup".</summary>
    public async Task<RestoreResult> RestoreAsync(string file, CancellationToken ct)
    {
        if (!await OneAtATime.WaitAsync(0, ct)) throw new RestoreException("Another restore is running.");
        // Worked on as a copy, so the backup itself is never changed.
        var work = Path.Combine(Path.GetTempPath(), $"folio-restore-{Guid.NewGuid():N}.db");
        try
        {
            using var zip = OpenZip(file);
            if (zip is null) File.Copy(file, work);
            else (zip.GetEntry("folio.db") ?? throw new RestoreException("That zip isn't a full Folio backup: it has no folio.db.")).ExtractToFile(work);
            await CheckAsync(work, ct);

            // From here on it runs to the end, even if the admin closes the page.
            await jobs.SuspendAsync();
            try
            {
                var safety = await backups.CreateAsync("before-restore");
                try
                {
                    await PutBackAsync(work);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Restoring a backup failed; putting the database back as it was");
                    await PutBackAsync(backups.PathFor(safety.Name)!);
                    throw new RestoreException("The backup couldn't be restored. Everything is as it was before.", e);
                }
                var files = zip is null ? 0 : CopyFiles(zip);
                vectors.Invalidate();
                logger.LogInformation("Restored a backup; the database from before is in {Name}", safety.Name);
                return new RestoreResult(safety.Name, files, await MissingBooksAsync());
            }
            // The settings in memory belong to the database from before (or it was put back): read them again.
            finally { settings.Clear(); await jobs.ContinueAsync(); }
        }
        catch (Exception e) when (e is InvalidDataException or SqliteException) { throw new RestoreException("That file is damaged or isn't a Folio backup.", e); }
        finally
        {
            foreach (var f in new[] { work, work + "-wal", work + "-shm" }) File.Delete(f);
            OneAtATime.Release();
        }
    }

    private static ZipArchive? OpenZip(string file)
    {
        using (var s = File.OpenRead(file))
        {
            var head = new byte[2];
            if (s.ReadAtLeast(head, 2, throwOnEndOfStream: false) < 2 || head[0] != 'P' || head[1] != 'K') return null;
        }
        return ZipFile.OpenRead(file);
    }

    private static SqliteConnection Open(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString());

    /// <summary>Is it whole, is it Folio's, is it no newer than this version, and does it have an account to sign in with?</summary>
    private async Task CheckAsync(string path, CancellationToken ct)
    {
        await using var conn = Open(path);
        await conn.OpenAsync(ct);
        async Task<List<string>> ReadAsync(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<string>();
            while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
            return list;
        }
        if ((await ReadAsync("PRAGMA quick_check")).FirstOrDefault() != "ok") throw new RestoreException("That backup is damaged.");
        var tables = await ReadAsync("SELECT name FROM sqlite_master WHERE type = 'table'");
        if (!new[] { "__EFMigrationsHistory", "AspNetUsers", "Books" }.All(tables.Contains)) throw new RestoreException("That file isn't a Folio backup.");
        using var scope = scopes.CreateScope();
        var known = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetMigrations().ToHashSet();
        if ((await ReadAsync("SELECT MigrationId FROM __EFMigrationsHistory")).Any(m => !known.Contains(m)))
            throw new RestoreException("That backup was made by a newer version of Folio. Update Folio first.");
        // With no accounts, the next visitor to sign up would become the admin.
        if ((await ReadAsync("SELECT Id FROM AspNetUsers LIMIT 1")).Count == 0) throw new RestoreException("That backup has no accounts in it.");
    }

    /// <summary>Copies a snapshot over the live database in one step, then brings it up to this version.</summary>
    private async Task PutBackAsync(string snapshot)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using (var source = Open(snapshot))
        {
            await source.OpenAsync();
            var live = (SqliteConnection)db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            try
            {
                await using (var wait = live.CreateCommand())
                {
                    wait.CommandText = "PRAGMA busy_timeout = 15000";   // let requests in progress finish
                    await wait.ExecuteNonQueryAsync();
                }
                source.BackupDatabase(live);
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        SqliteConnection.ClearAllPools();
        await db.Database.MigrateAsync();
        await AccountSetup.EnsureAdminAsync(scope.ServiceProvider);
    }

    private int CopyFiles(ZipArchive zip)
    {
        var root = Path.GetFullPath(options.Value.DataPath);
        var count = 0;
        foreach (var entry in zip.Entries.Where(e => StoredFile().IsMatch(e.FullName)))
        {
            var target = Path.Combine(root, entry.FullName);
            // A book file never changes once stored; covers can.
            if (!entry.FullName.StartsWith("covers/") && File.Exists(target) && new FileInfo(target).Length == entry.Length) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target + ".part", overwrite: true);
            File.Move(target + ".part", target, overwrite: true);
            count++;
        }
        return count;
    }

    /// <summary>Books in the restored database whose file is gone (deleted after the backup was made).</summary>
    private async Task<int> MissingBooksAsync()
    {
        using var scope = scopes.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<BookStorage>();
        var books = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Books.AsNoTracking().ToListAsync();
        return books.Count(b => !File.Exists(storage.BookPath(b)));
    }
}

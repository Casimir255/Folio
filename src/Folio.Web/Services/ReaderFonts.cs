using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public record ReaderFontDto(Guid Id, string Name, long Size);

/// <summary>Fonts people upload for their own reading. The files live in the data folder under "fonts".</summary>
public class ReaderFonts(ApplicationDbContext db, IOptions<FolioOptions> options)
{
    public const int MaxBytes = 10 * 1024 * 1024, MaxPerPerson = 20;

    private string Folder => Path.Combine(Path.GetFullPath(options.Value.DataPath), "fonts");
    private string PathFor(Guid id) => Path.Combine(Folder, $"{id:N}");

    public Task<List<ReaderFontDto>> ListAsync(string userId) =>
        db.ReaderFonts.Where(f => f.UserId == userId).OrderBy(f => f.Name).Select(f => new ReaderFontDto(f.Id, f.Name, f.Size)).ToListAsync();

    /// <summary>The font's file and type, when it is this person's.</summary>
    public async Task<(string Path, string ContentType)?> FileAsync(string userId, Guid id)
    {
        var type = await db.ReaderFonts.Where(f => f.Id == id && f.UserId == userId).Select(f => f.ContentType).FirstOrDefaultAsync();
        return type is not null && File.Exists(PathFor(id)) ? (PathFor(id), type) : null;
    }

    /// <summary>Saves a font, or says what is wrong with it.</summary>
    public async Task<(ReaderFontDto? Font, string? Error)> AddAsync(string userId, string fileName, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length > MaxBytes) return (null, "Fonts must be under 10 MB.");
        if (TypeOf(bytes) is not { } type) return (null, "That isn't a font Folio can use. Pick a TTF, OTF, WOFF or WOFF2 file.");
        if (await db.ReaderFonts.CountAsync(f => f.UserId == userId, ct) >= MaxPerPerson) return (null, $"You can keep {MaxPerPerson} fonts. Remove one first.");

        var name = Text.Truncate(Text.Clean(Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Replace('-', ' ')), 80) ?? "My font";
        var font = new ReaderFont { UserId = userId, Name = name, ContentType = type, Size = bytes.Length };
        Directory.CreateDirectory(Folder);
        await File.WriteAllBytesAsync(PathFor(font.Id), bytes, ct);
        db.ReaderFonts.Add(font);
        try { await db.SaveChangesAsync(ct); }
        catch { File.Delete(PathFor(font.Id)); throw; }
        return (new ReaderFontDto(font.Id, font.Name, font.Size), null);
    }

    public async Task<bool> RemoveAsync(string userId, Guid id)
    {
        if (await db.ReaderFonts.Where(f => f.Id == id && f.UserId == userId).ExecuteDeleteAsync() == 0) return false;
        File.Delete(PathFor(id));
        return true;
    }

    public async Task RemoveAllAsync(string userId)
    {
        foreach (var font in await ListAsync(userId)) await RemoveAsync(userId, font.Id);
    }

    /// <summary>What kind of font a file is by its first bytes, or null when it isn't one.</summary>
    public static string? TypeOf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) return null;
        if (bytes.StartsWith("wOF2"u8)) return "font/woff2";
        if (bytes.StartsWith("wOFF"u8)) return "font/woff";
        if (bytes.StartsWith("OTTO"u8)) return "font/otf";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0, 1, 0, 0]) || bytes.StartsWith("true"u8)) return "font/ttf";
        return null;
    }
}

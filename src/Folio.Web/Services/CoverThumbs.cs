using SkiaSharp;

namespace Folio.Web.Services;

/// <summary>
/// Small covers for shelves, grids and lists. A book's cover is kept as it came (up to 10 MB); drawing a page
/// of those is slow, so each also gets a small JPEG, made the first time it's asked for and kept on disk.
/// </summary>
public class CoverThumbs(BookStorage storage, ILogger<CoverThumbs> logger)
{
    /// <summary>Wide enough for a cover in the grid on a sharp phone or laptop screen.</summary>
    public const int Width = 400;
    private const int Quality = 82;
    // Decoding a large picture takes memory and a moment of one core: a page of new covers takes turns.
    private static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>The small cover's file, or null when the book has no cover or the picture can't be read (the caller then sends the original).</summary>
    public async Task<string?> SmallAsync(Guid id, CancellationToken ct)
    {
        var cover = new FileInfo(storage.CoverPath(id));
        if (!cover.Exists) return null;
        var path = storage.ThumbPath(id);
        var thumb = new FileInfo(path);
        // An empty file marks a picture that couldn't be read, so it isn't tried on every view.
        if (thumb.Exists && thumb.LastWriteTimeUtc >= cover.LastWriteTimeUtc) return thumb.Length > 0 ? path : null;

        await Gate.WaitAsync(ct);
        try
        {
            thumb.Refresh();
            if (thumb.Exists && thumb.LastWriteTimeUtc >= cover.LastWriteTimeUtc) return thumb.Length > 0 ? path : null;
            var bytes = await Task.Run(() => Shrink(cover.FullName), ct);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, bytes ?? [], ct);
            File.Move(temp, path, overwrite: true);
            return bytes is null ? null : path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Could not save a small cover for {Book}", id);
            return null;
        }
        finally { Gate.Release(); }
    }

    /// <summary>The picture as a JPEG at most <see cref="Width"/> wide, or null when it can't be read.</summary>
    public static byte[]? Shrink(string file)
    {
        try
        {
            using var codec = SKCodec.Create(file);
            if (codec is null) return null;
            var size = codec.Info.Size;
            if (size.Width <= 0 || size.Height <= 0) return null;
            using var full = SKBitmap.Decode(codec);
            if (full is null) return null;
            var width = Math.Min(Width, size.Width);
            var height = Math.Max(1, (int)Math.Round((double)size.Height * width / size.Width));
            using var small = width == size.Width ? full : full.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if (small is null) return null;
            // JPEG has no see-through parts: put the picture on white.
            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            surface.Canvas.Clear(SKColors.White);
            using var picture = SKImage.FromBitmap(small);
            surface.Canvas.DrawImage(picture, 0, 0, SKSamplingOptions.Default);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, Quality);
            return data?.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }
}

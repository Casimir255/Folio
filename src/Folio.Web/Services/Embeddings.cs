using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Folio.Web.Domain;
using LLama;
using LLama.Common;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>Turns text into a vector of numbers, where texts about similar things get similar vectors.</summary>
public interface ITextEmbedder
{
    /// <summary>A unit-length vector for the text. query: true for something a reader typed, false for book text.</summary>
    Task<float[]> EmbedAsync(string text, bool query, CancellationToken ct);
}

/// <summary>
/// Runs a small embedding model (bge-small by default, about 35 MB) in-process with LLamaSharp.
/// Loaded on first use; one request at a time.
/// </summary>
public sealed class LlamaEmbedderService(IServiceScopeFactory scopes, ILogger<LlamaEmbedderService> logger) : ITextEmbedder, IDisposable
{
    // bge models want this in front of a search query (not in front of the passages).
    private const string QueryPrefix = "Represent this sentence for searching relevant passages: ";
    private const int MaxTokens = 512;    // the most the model reads at once
    private const int MaxChars = 1_600;   // about 400 tokens of ordinary prose
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LLamaWeights? _weights;
    private LLamaEmbedder? _embedder;
    private string? _key;

    public async Task<float[]> EmbedAsync(string text, bool query, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            AiConfig config;
            using (var scope = scopes.CreateScope()) config = await scope.ServiceProvider.GetRequiredService<AiSettings>().GetAsync();
            if (!config.Enabled) throw new AiNotReadyException("AI features are turned off. An admin can turn them on in Server admin.");
            if (!File.Exists(config.EmbedModelPath)) throw new AiNotReadyException("The search model hasn't been downloaded yet.");
            var key = $"{config.EmbedModelPath}|{config.GpuLayers}";
            if (_embedder is null || _key != key)
            {
                _embedder?.Dispose(); _weights?.Dispose();
                var p = new ModelParams(config.EmbedModelPath)
                {
                    ContextSize = MaxTokens, BatchSize = MaxTokens, UBatchSize = MaxTokens, Embeddings = true, GpuLayerCount = config.GpuLayers,
                    Threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1)),
                };
                logger.LogInformation("Loading embedding model {Model}", config.EmbedModelPath);
                _weights = await LLamaWeights.LoadFromFileAsync(p, ct);
                _embedder = new LLamaEmbedder(_weights, p);
                _key = key;
            }
            if (text.Length > MaxChars) text = text[..MaxChars];
            if (query) text = QueryPrefix + text;
            // Lists of names, formulas and some languages take far more tokens than prose, and the model refuses a text that's too long.
            for (int tokens; (tokens = _weights!.Tokenize(text, true, true, Encoding.UTF8).Length) > MaxTokens;)
                text = text[..Math.Min(text.Length - 1, text.Length * (MaxTokens - 8) / tokens)];
            var vectors = await _embedder.GetEmbeddings(text, ct);
            // Some models give one vector per token: average them.
            var dim = vectors[0].Length;
            var sum = new float[dim];
            foreach (var v in vectors) for (var i = 0; i < dim; i++) sum[i] += v[i];
            return Vectors.Normalize(sum);
        }
        finally { _gate.Release(); }
    }

    public async Task UnloadAsync()
    {
        await _gate.WaitAsync();
        try { _embedder?.Dispose(); _weights?.Dispose(); _embedder = null; _weights = null; _key = null; }
        finally { _gate.Release(); }
    }

    public void Dispose() { _embedder?.Dispose(); _weights?.Dispose(); }
}

public static class Vectors
{
    public static float[] Normalize(float[] v)
    {
        double n = 0;
        foreach (var x in v) n += x * x;
        var len = (float)Math.Sqrt(n);
        if (len > 0) for (var i = 0; i < v.Length; i++) v[i] /= len;
        return v;
    }

    public static float Dot(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        float s = 0;
        for (var i = 0; i < n; i++) s += a[i] * b[i];
        return s;
    }

    public static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();
    public static float[] FromBytes(byte[] b) => MemoryMarshal.Cast<byte, float>(b).ToArray();
}

public record MeaningHit(Guid BookId, double Score, string? Snippet, string? Href, string? Chapter);

/// <summary>
/// Vectors for every book (and for passages inside it), kept in memory for quick search by meaning
/// and "More like this". A book's own vector is kept whole. Its passages (up to 80 a book) are kept as one
/// byte per number instead of four, without their text: about 31 KB a book instead of some 170 KB. The text of a
/// passage is fetched from the database only for the few results shown.
/// </summary>
public class VectorIndex(IServiceScopeFactory scopes)
{
    /// <summary>A book's passages packed together: passage i is Bytes[i*Dim .. (i+1)*Dim], each number divided by Scales[i].</summary>
    private sealed record Entry(float[] Book, int Dim, sbyte[] Bytes, float[] Scales, long[] RowIds)
    {
        public static Entry From(float[] book, IReadOnlyList<(long RowId, float[] V)> passages)
        {
            var dim = book.Length;
            var kept = passages.Where(p => p.V.Length == dim).ToList();
            var bytes = new sbyte[kept.Count * dim];
            var scales = new float[kept.Count];
            for (var i = 0; i < kept.Count; i++)
            {
                var v = kept[i].V;
                var max = 0f;
                foreach (var x in v) max = Math.Max(max, Math.Abs(x));
                var scale = max > 0 ? 127f / max : 1f;
                for (var k = 0; k < dim; k++) bytes[i * dim + k] = (sbyte)MathF.Round(v[k] * scale);
                scales[i] = scale;
            }
            return new Entry(book, dim, bytes, scales, [.. kept.Select(p => p.RowId)]);
        }

        /// <summary>The passage closest to the query: its place in the book and how close it is, or (-1, lowest) when there are none.</summary>
        public (int At, float Score) Best(float[] query)
        {
            var best = (At: -1, Score: float.MinValue);
            if (query.Length != Dim) return best;
            for (var i = 0; i < Scales.Length; i++)
            {
                var row = Bytes.AsSpan(i * Dim, Dim);
                float sum = 0;
                for (var k = 0; k < row.Length; k++) sum += query[k] * row[k];
                var score = sum / Scales[i];
                if (score > best.Score) best = (i, score);
            }
            return best;
        }
    }

    private Dictionary<Guid, Entry>? _entries;
    private string? _model;
    private readonly SemaphoreSlim _load = new(1, 1);

    public void Invalidate() => _entries = null;

    private static async Task<Entry?> ReadBookAsync(ApplicationDbContext db, string model, Guid bookId, CancellationToken ct)
    {
        var rows = await db.BookVectors.AsNoTracking().Where(v => v.Model == model && v.BookId == bookId)
            .OrderBy(v => v.Ordinal).Select(v => new { v.Id, v.Ordinal, v.Vector }).ToListAsync(ct);
        var book = rows.FirstOrDefault(r => r.Ordinal < 0);
        return book is null ? null : Entry.From(Vectors.FromBytes(book.Vector), [.. rows.Where(r => r.Ordinal >= 0).Select(r => (r.Id, Vectors.FromBytes(r.Vector)))]);
    }

    private async Task<Dictionary<Guid, Entry>> EntriesAsync(string model, CancellationToken ct)
    {
        if (_entries is { } e && _model == model) return e;
        await _load.WaitAsync(ct);
        try
        {
            if (_entries is { } again && _model == model) return again;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // One book at a time, so the full-size vectors of the whole library are never in memory together.
            var map = new Dictionary<Guid, Entry>();
            foreach (var id in await db.BookVectors.Where(v => v.Model == model && v.Ordinal < 0).Select(v => v.BookId).Distinct().ToListAsync(ct))
                if (await ReadBookAsync(db, model, id, ct) is { } entry) map[id] = entry;
            _entries = map; _model = model;
            return map;
        }
        finally { _load.Release(); }
    }

    /// <summary>
    /// Takes in one book that was just read (or read again), leaving the rest as it is. The books then live in a
    /// new dictionary, so answers kept for the library as it was (see <see cref="BooksAsync"/>) are dropped.
    /// </summary>
    public async Task RefreshAsync(string model, Guid bookId, CancellationToken ct)
    {
        await _load.WaitAsync(ct);
        try
        {
            // Nothing loaded yet (or another model): the next question loads everything anyway.
            if (_entries is not { } current || _model != model) { _entries = null; return; }
            using var scope = scopes.CreateScope();
            var entry = await ReadBookAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), model, bookId, ct);
            var next = new Dictionary<Guid, Entry>(current);
            if (entry is null) next.Remove(bookId); else next[bookId] = entry;
            _entries = next;
        }
        finally { _load.Release(); }
    }

    public async Task<HashSet<Guid>> EmbeddedAsync(string model, CancellationToken ct) => (await EntriesAsync(model, ct)).Keys.ToHashSet();

    /// <summary>Books whose passages are closest in meaning to the query, best passage first.</summary>
    public async Task<List<MeaningHit>> SearchAsync(string model, float[] query, ICollection<Guid> allowed, int take, CancellationToken ct)
    {
        var found = new List<(Guid BookId, double Score, long? RowId)>();
        foreach (var (id, e) in await EntriesAsync(model, ct))
        {
            if (!allowed.Contains(id)) continue;
            // The book's score is its best passage, nudged by how well the whole book matches.
            var whole = Vectors.Dot(query, e.Book) * 0.9f;
            var (at, score) = e.Best(query);
            found.Add(at >= 0 && score > whole ? (id, score, e.RowIds[at]) : (id, whole, null));
        }
        var top = found.OrderByDescending(h => h.Score).Take(take).ToList();

        // The words of the winning passages, for the results shown.
        var rowIds = top.Where(h => h.RowId is not null).Select(h => h.RowId!.Value).ToList();
        var texts = new Dictionary<long, (string? Snippet, string? Href, string? Chapter)>();
        if (rowIds.Count > 0)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var r in await db.BookVectors.AsNoTracking().Where(v => rowIds.Contains(v.Id)).Select(v => new { v.Id, v.Snippet, v.Href, v.Chapter }).ToListAsync(ct))
                texts[r.Id] = (r.Snippet, r.Href, r.Chapter);
        }
        return [.. top.Select(h => h.RowId is { } row && texts.TryGetValue(row, out var t)
            ? new MeaningHit(h.BookId, h.Score, t.Snippet ?? "", t.Href ?? "", t.Chapter ?? "")
            : new MeaningHit(h.BookId, h.Score, null, null, null))];
    }

    /// <summary>Books most like this one, by their whole-book vectors.</summary>
    public async Task<List<(Guid BookId, double Score)>> SimilarAsync(string model, Guid bookId, ICollection<Guid> allowed, int take, CancellationToken ct)
    {
        var entries = await EntriesAsync(model, ct);
        if (!entries.TryGetValue(bookId, out var me)) return [];
        return entries.Where(e => e.Key != bookId && allowed.Contains(e.Key))
            .Select(e => (e.Key, (double)Vectors.Dot(me.Book, e.Value.Book)))
            .OrderByDescending(x => x.Item2).Take(take).ToList();
    }

    /// <summary>The whole-book vector of every book. The same object until a book is added or read again, so results can be kept with it.</summary>
    public async Task<IReadOnlyDictionary<Guid, float[]>> BooksAsync(string model, CancellationToken ct)
    {
        var entries = await EntriesAsync(model, ct);
        return _books.GetValue(entries, e => e.ToDictionary(x => x.Key, x => x.Value.Book));
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Dictionary<Guid, Entry>, Dictionary<Guid, float[]>> _books = new();
}

/// <summary>Embeds a book: its description and a spread of passages through it.</summary>
public partial class EmbedJob(ApplicationDbContext db, ITextEmbedder embedder, AiSettings settings, VectorIndex index) : IJobHandler
{
    private const int PassageChars = 1_200, MaxPassages = 80;
    public string Kind => JobKinds.Embed;
    public JobLane Lane => JobLane.Ai;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var book = await db.Books.Include(b => b.Tags).FirstOrDefaultAsync(b => b.Id == job.BookId, ct) ?? throw new InvalidOperationException("The book is gone.");
        var model = (await settings.GetAsync()).EmbedModelName;

        var sections = new List<(string Chapter, string Href, string Text)>();
        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT Chapter, Href, Content FROM BookText WHERE {SearchIndex.RowsOfBook} ORDER BY rowid";
            var p = cmd.CreateParameter(); p.ParameterName = "$id"; p.Value = book.Id.ToString(); cmd.Parameters.Add(p);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) sections.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }
        finally { await db.Database.CloseConnectionAsync(); }

        // Passages through the book, evenly spread when there are too many.
        var passages = new List<(string Chapter, string Href, string Text)>();
        foreach (var s in sections)
            for (var at = 0; at < s.Text.Length; at += PassageChars)
            {
                var piece = Spaces().Replace(s.Text.Substring(at, Math.Min(PassageChars, s.Text.Length - at)), " ").Trim();
                if (piece.Length >= 200) passages.Add((s.Chapter, s.Href, piece));
            }
        if (passages.Count > MaxPassages)
            passages = Enumerable.Range(0, MaxPassages).Select(i => passages[(int)((long)i * passages.Count / MaxPassages)]).ToList();

        var rows = new List<BookVector>();
        var meta = new StringBuilder(book.Title);
        if (book.Authors is { } a) meta.Append(" by ").Append(a);
        if (book.Series is { } se) meta.Append(". Series: ").Append(se);
        if (book.Tags.Count > 0) meta.Append(". Tags: ").Append(string.Join(", ", book.Tags.Select(t => t.Name)));
        if (book.Description is { } d) meta.Append(". ").Append(d);
        var metaVector = await embedder.EmbedAsync(meta.ToString(), false, ct);

        var sum = new float[metaVector.Length];
        for (var i = 0; i < passages.Count; i++)
        {
            if (i % 8 == 0)
            {
                if (await context.UrgentWaitingAsync()) throw JobContext.Yield();
                await context.ReportAsync((double)i / Math.Max(1, passages.Count), $"Reading passage {i + 1} of {passages.Count}");
            }
            var v = await embedder.EmbedAsync(passages[i].Text, false, ct);
            for (var k = 0; k < v.Length; k++) sum[k] += v[k];
            rows.Add(new BookVector
            {
                BookId = book.Id, Ordinal = i, Model = model, Vector = Vectors.ToBytes(v),
                Snippet = passages[i].Text.Length > 300 ? passages[i].Text[..300] + "…" : passages[i].Text,
                Href = Text.Truncate(passages[i].Href, 500), Chapter = Text.Truncate(passages[i].Chapter, 200),
            });
        }
        // The book as a whole: what it says about itself, and what it's like inside.
        var whole = Vectors.Normalize(sum);
        var bookVector = new float[metaVector.Length];
        for (var k = 0; k < bookVector.Length; k++) bookVector[k] = metaVector[k] + (passages.Count > 0 ? whole[k] : 0);
        rows.Add(new BookVector { BookId = book.Id, Ordinal = -1, Model = model, Vector = Vectors.ToBytes(Vectors.Normalize(bookVector)) });

        await db.BookVectors.Where(v => v.BookId == book.Id).ExecuteDeleteAsync(ct);
        db.BookVectors.AddRange(rows);
        await db.SaveChangesAsync(ct);
        await index.RefreshAsync(model, book.Id, ct);
        return $"{passages.Count} passages";
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Folio.Web.Services;

/// <summary>Finds the people named in a book's text. The real one runs a small local model; tests use a fake.</summary>
public interface INameFinder
{
    bool Ready { get; }
    /// <summary>Downloads the model the first time (about 110 MB).</summary>
    Task EnsureAsync(Func<double, string, Task>? progress, CancellationToken ct);
    /// <summary>Every person's name in the paragraphs, with how often it appears ("Libby Rhodes" → 12).</summary>
    Task<Dictionary<string, int>> FindAsync(IReadOnlyList<string> paragraphs, Func<double, Task>? progress, CancellationToken ct);
}

/// <summary>
/// A named-entity model (BERT fine-tuned on CoNLL-2003, quantized ONNX, MIT licence) run with ONNX Runtime on
/// the CPU: it reads the text and marks the words that are people, which beats guessing from capital letters.
/// </summary>
public sealed partial class OnnxNameFinder(IOptions<FolioOptions> options, IHttpClientFactory http, ILogger<OnnxNameFinder> logger) : INameFinder, IDisposable
{
    private const int MaxTokens = 256;
    private readonly SemaphoreSlim gate = new(1, 1);
    private InferenceSession? session;
    private Dictionary<string, int>? vocab;
    private string[] labels = [];

    private string Dir => Path.Combine(Path.GetFullPath(options.Value.DataPath), "models", "names");
    private string ModelPath => Path.Combine(Dir, "model.onnx");
    private string VocabPath => Path.Combine(Dir, "vocab.txt");
    private string ConfigPath => Path.Combine(Dir, "config.json");
    public bool Ready => File.Exists(ModelPath) && File.Exists(VocabPath) && File.Exists(ConfigPath);

    public async Task EnsureAsync(Func<double, string, Task>? progress, CancellationToken ct)
    {
        if (Ready) return;
        Directory.CreateDirectory(Dir);
        var o = options.Value.Ai;
        var baseUrl = o.NameModelUrl.TrimEnd('/');
        await DownloadAsync($"{baseUrl}/resolve/main/config.json", ConfigPath, null, ct);
        await DownloadAsync($"{baseUrl}/resolve/main/vocab.txt", VocabPath, null, ct);
        await DownloadAsync($"{baseUrl}/resolve/main/onnx/model_quantized.onnx", ModelPath, progress, ct);
    }

    private async Task DownloadAsync(string url, string path, Func<double, string, Task>? progress, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        var client = http.CreateClient(DownloadModelJob.ClientName);
        using var res = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"The download server answered {(int)res.StatusCode} for {Path.GetFileName(path)}.");
        var total = res.Content.Headers.ContentLength ?? 0;
        var part = path + ".part";
        await using (var file = File.Create(part))
        await using (var stream = await res.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (progress is not null && total > 0 && done % (4 << 20) < read) await progress((double)done / total, $"Downloading the name finder: {done / 1048576} of {total / 1048576} MB");
            }
        }
        File.Move(part, path, overwrite: true);
        logger.LogInformation("Downloaded {File} for the name finder", Path.GetFileName(path));
    }

    private void Load()
    {
        if (session is not null) return;
        if (!Ready) throw new AiNotReadyException("The name finder hasn't been downloaded yet.");
        vocab = File.ReadLines(VocabPath).Select((w, i) => (w, i)).GroupBy(x => x.w).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        var map = doc.RootElement.GetProperty("id2label");
        labels = new string[map.EnumerateObject().Count()];
        foreach (var p in map.EnumerateObject()) labels[int.Parse(p.Name)] = p.Value.GetString()!;
        var opts = new Microsoft.ML.OnnxRuntime.SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount - 1) };
        session = new InferenceSession(ModelPath, opts);
    }

    [GeneratedRegex(@"\p{L}[\p{L}\p{M}]*|\p{N}+|[^\s\p{L}\p{N}]")]
    private static partial Regex Words();

    /// <summary>BERT's word pieces for one word: "Varona" → "Var", "##ona".</summary>
    private List<int> Pieces(string word)
    {
        var ids = new List<int>();
        for (var start = 0; start < word.Length;)
        {
            var end = word.Length;
            var found = -1;
            for (; end > start; end--)
            {
                var piece = (start > 0 ? "##" : "") + word[start..end];
                if (vocab!.TryGetValue(piece, out found)) break;
            }
            if (end == start) return [vocab!["[UNK]"]];
            ids.Add(found);
            start = end;
        }
        return ids;
    }

    public async Task<Dictionary<string, int>> FindAsync(IReadOnlyList<string> paragraphs, Func<double, Task>? progress, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Load();
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            // Pack paragraphs into windows of up to MaxTokens word pieces; a word's label is its first piece's.
            var words = new List<(string Word, int First)>();
            var ids = new List<long>();
            async Task FlushAsync()
            {
                if (words.Count == 0) return;
                foreach (var n in Run(ids, words)) names[n] = names.GetValueOrDefault(n) + 1;
                words.Clear(); ids.Clear();
                await Task.Yield();
            }
            for (var p = 0; p < paragraphs.Count; p++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (Match m in Words().Matches(paragraphs[p]))
                {
                    var pieces = Pieces(m.Value);
                    if (ids.Count + pieces.Count > MaxTokens - 2) await FlushAsync();
                    words.Add((m.Value, ids.Count + 1));
                    ids.AddRange(pieces.Select(x => (long)x));
                }
                // A paragraph break ends any name in progress.
                words.Add(("\n", -1));
                if (progress is not null && p % 200 == 0) await progress((double)p / paragraphs.Count);
            }
            await FlushAsync();
            return names;
        }
        finally { gate.Release(); }
    }

    private IEnumerable<string> Run(List<long> pieceIds, List<(string Word, int First)> words)
    {
        var n = pieceIds.Count + 2;
        var input = new long[n];
        input[0] = vocab!["[CLS]"];
        for (var i = 0; i < pieceIds.Count; i++) input[i + 1] = pieceIds[i];
        input[n - 1] = vocab["[SEP]"];
        var shape = new[] { 1, n };
        var feeds = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(input, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(Enumerable.Repeat(1L, n).ToArray(), shape)),
        };
        if (session!.InputMetadata.ContainsKey("token_type_ids"))
            feeds.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[n], shape)));
        using var results = session.Run(feeds);
        var logits = results.First().AsTensor<float>();
        var classes = logits.Dimensions[2];

        var current = new List<string>();
        var spans = new List<string>();
        void End() { if (current.Count > 0) spans.Add(string.Join(' ', current)); current.Clear(); }
        foreach (var (word, first) in words)
        {
            if (first < 0) { End(); continue; }
            var best = 0;
            for (var c = 1; c < classes; c++) if (logits[0, first, c] > logits[0, first, best]) best = c;
            var label = labels[best];
            if (label.EndsWith("PER") && char.IsLetter(word[0]))
            {
                // "B-PER" starts a new name unless it's a continuation the model split oddly.
                if (label.StartsWith("B-") && current.Count > 0) End();
                current.Add(word);
            }
            else End();
        }
        End();
        return spans.Where(s => s.Length > 1 && char.IsUpper(s[0]));
    }

    public void Dispose() { session?.Dispose(); gate.Dispose(); }
}

/// <summary>Finds a book's people with the name finder and keeps them for the speaker rules.</summary>
public class FindNamesJob(ApplicationDbContext db, INameFinder finder, BookStorage storage) : IJobHandler
{
    public const string Kind_ = "names";
    public const string Model = "bert-base-NER";
    public string Kind => JobKinds.FindNames;
    public JobLane Lane => JobLane.Ai;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var book = await db.Books.FirstOrDefaultAsync(b => b.Id == job.BookId, ct) ?? throw new InvalidOperationException("The book is gone.");
        if (book.Format != BookFormat.Epub) return "Only EPUB books.";
        await finder.EnsureAsync((f, text) => context.ReportAsync(f * 0.3, text), ct);
        var paras = new List<string>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(storage.BookPath(book.Id, book.Format)).WithCancellation(ct)) paras.AddRange(c.Paragraphs);
        await context.ReportAsync(0.3, "Finding the people in the book");
        var names = await finder.FindAsync(paras, f => context.ReportAsync(0.3 + f * 0.7, "Finding the people in the book"), ct);
        await db.BookInsights.Where(i => i.BookId == book.Id && i.Kind == Kind_).ExecuteDeleteAsync(ct);
        db.BookInsights.Add(new BookInsight { BookId = book.Id, Kind = Kind_, Key = "", Json = JsonSerializer.Serialize(names), Model = Model });
        await db.SaveChangesAsync(ct);
        return $"{names.Count(n => n.Value >= 2)} names.";
    }

    /// <summary>The people the name finder found in a book, or null if it hasn't run.</summary>
    public static async Task<(Dictionary<string, int>? Names, DateTimeOffset At)> LoadAsync(ApplicationDbContext db, Guid bookId, CancellationToken ct)
    {
        var row = await db.BookInsights.AsNoTracking().Where(i => i.BookId == bookId && i.Kind == Kind_).Select(i => new { i.Json, i.CreatedAt }).FirstOrDefaultAsync(ct);
        return row is null ? (null, default) : (JsonSerializer.Deserialize<Dictionary<string, int>>(row.Json), row.CreatedAt);
    }
}

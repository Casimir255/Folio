using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>A tag a book could have. Yours: learned from the books the reader already gave this tag.</summary>
public record TagSuggestion(string Name, bool Yours);

/// <summary>Suggestions per book. Ready is false without the AI search model; Waiting counts books not read yet.</summary>
public record TagSuggestions(bool Ready, int Waiting, IReadOnlyDictionary<Guid, List<TagSuggestion>> ByBook);

/// <summary>
/// Suggests tags from what books are about. Two sources: the reader's own tags, learned from the books that have them,
/// and common genres. Only ever suggestions: nothing is tagged until the owner says so.
/// </summary>
public class TagSuggester(ApplicationDbContext db, Library library, AiSettings ai, VectorIndex index, Subjects subjects, BookVectors vectors)
{
    public const int MaxPerBook = 5, MaxGenres = 3;

    /// <summary>Suggestions for the reader's own books, or for one of them.</summary>
    public async Task<TagSuggestions> SuggestAsync(string userId, Guid? only = null, CancellationToken ct = default)
    {
        var config = await ai.GetAsync();
        var none = new Dictionary<Guid, List<TagSuggestion>>();
        if (!config.EmbedReady) return new(false, 0, none);
        var model = config.EmbedModelName;
        var mine = await library.ListAsync(userId, mine: true, descriptions: false);
        var waiting = await vectors.QueueMissingAsync(model, only is null ? mine : mine.Where(b => b.Id == only), ct);
        var all = await index.BooksAsync(model, ct);
        var books = mine.Where(b => all.ContainsKey(b.Id)).ToList();
        if (books.Count == 0 || (only is { } one && !all.ContainsKey(one))) return new(true, waiting, none);

        var refused = (await db.DismissedTags.Where(d => d.Book!.OwnerId == userId).Select(d => new { d.BookId, d.Name }).ToListAsync(ct))
            .ToLookup(d => d.BookId, d => d.Name);
        bool Refused(Guid id, string tag) => refused[id].Contains(tag, StringComparer.OrdinalIgnoreCase);
        var tagNames = books.SelectMany(b => b.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        // The reader's own tags. A book with no tags at all says nothing about which tags don't fit it, so it isn't learned from.
        var found = books.ToDictionary(b => b.Id, _ => new List<(TagSuggestion Tag, double Score)>());
        var learner = new TagLearner(books.Select(b => all[b.Id]).ToArray(), books.Select(b => b.Tags.Count > 0).ToArray());
        var learned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, _) in tagNames.Where(t => t.Value >= TagLearner.MinExamples))
        {
            if (learner.Learn(books.Select(b => b.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)).ToArray()) is not { } fits) continue;
            learned.Add(tag);
            for (var i = 0; i < books.Count; i++)
                if (fits[i] > 0 && !books[i].Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) && !Refused(books[i].Id, tag))
                    found[books[i].Id].Add((new TagSuggestion(tag, true), fits[i]));
        }

        var result = new Dictionary<Guid, List<TagSuggestion>>();
        foreach (var b in books.Where(b => only is null || b.Id == only))
        {
            var picks = found[b.Id].OrderByDescending(x => x.Score).Select(x => x.Tag).ToList();
            var genres = 0;
            foreach (var (genre, _) in await subjects.GenresOfAsync(model, all[b.Id], ct))
            {
                if (genres == MaxGenres) break;
                // Use the reader's word for it ("sci-fi"), and leave it to their own examples once there are enough of those.
                string[] names = [genre.Name, .. genre.AlsoCalled];
                var theirs = names.Where(tagNames.ContainsKey).OrderByDescending(n => tagNames[n]).FirstOrDefault();
                var name = theirs is null ? genre.Name : tagNames.Keys.First(k => k.Equals(theirs, StringComparison.OrdinalIgnoreCase));
                if (learned.Contains(name) || names.Any(n => b.Tags.Contains(n, StringComparer.OrdinalIgnoreCase) || Refused(b.Id, n))) continue;
                picks.Add(new TagSuggestion(name, false));
                genres++;
            }
            if (picks.Count > 0) result[b.Id] = picks.Take(MaxPerBook).ToList();
        }
        return new(true, waiting, result);
    }

    /// <summary>The owner's answer for one tag: books to give it to, and books it doesn't suit. Returns how many books were tagged.</summary>
    public async Task<int> AnswerAsync(string userId, string tag, IReadOnlyCollection<Guid> add, IReadOnlyCollection<Guid> dismiss)
    {
        var books = await db.Books.Include(b => b.Tags).Where(b => b.OwnerId == userId && (add.Contains(b.Id) || dismiss.Contains(b.Id))).ToListAsync();
        var known = (await db.DismissedTags.Where(d => dismiss.Contains(d.BookId)).ToListAsync())
            .Where(d => d.Name.Equals(tag, StringComparison.OrdinalIgnoreCase)).Select(d => d.BookId).ToHashSet();
        var tagged = 0;
        foreach (var b in books)
        {
            if (add.Contains(b.Id))
            {
                if (b.Tags.Any(t => t.Name.Equals(tag, StringComparison.OrdinalIgnoreCase))) continue;
                BookEndpoints.SetTags(b, b.Tags.Select(t => t.Name).Append(tag).ToList());
                tagged++;
            }
            else if (!known.Contains(b.Id)) db.DismissedTags.Add(new DismissedTag { BookId = b.Id, Name = tag });
        }
        await db.SaveChangesAsync();
        return tagged;
    }
}

/// <summary>
/// Learns what a reader's tag means from the books that have it: ridge regression on the books' vectors. Each example is
/// checked as if it hadn't been seen ("leave one out"), and a tag is only used when that check comes out nearly always right,
/// so tags that aren't about the content ("lent to Sam") are left alone.
/// </summary>
public class TagLearner
{
    public const int MinExamples = 3;
    private const double Ridge = 1.0, Precision = 0.9;
    private readonly float[][] _books;
    private readonly int[] _examples;
    private readonly double[] _mean;
    private readonly double[][]? _solved;   // for each example, (XᵀX + λI)⁻¹x: shared by all tags
    private readonly double[] _leverage = [];

    /// <param name="books">Vectors of all the books.</param>
    /// <param name="known">Which books to learn from: those someone has tagged.</param>
    public TagLearner(float[][] books, bool[] known)
    {
        _books = books;
        _examples = Enumerable.Range(0, books.Length).Where(i => known[i]).ToArray();
        var dim = books.Length == 0 ? 0 : books[0].Length;
        _mean = new double[dim];
        if (_examples.Length < 2 * MinExamples) return;
        foreach (var i in _examples) for (var k = 0; k < dim; k++) _mean[k] += books[i][k] / (double)_examples.Length;

        var x = _examples.Select(Centered).ToArray();
        var a = new double[dim][];
        for (var r = 0; r < dim; r++) a[r] = new double[r + 1];
        foreach (var v in x)
            for (var r = 0; r < dim; r++)
                for (var c = 0; c <= r; c++) a[r][c] += v[r] * v[c];
        for (var r = 0; r < dim; r++) a[r][r] += Ridge;
        Cholesky(a);
        _solved = x.Select(v => Solve(a, v)).ToArray();
        _leverage = x.Select((v, i) => Dot(v, _solved[i])).ToArray();
    }

    /// <summary>How far each book is above the cutoff for the tag (above 0: it fits), or null when the tag can't be learned.</summary>
    public double[]? Learn(bool[] has)
    {
        var yes = _examples.Count(i => has[i]);
        if (_solved is null || yes < MinExamples || _examples.Length - yes < MinExamples) return null;
        var level = (double)yes / _examples.Length;
        var w = new double[_mean.Length];
        for (var e = 0; e < _examples.Length; e++)
        {
            var t = (has[_examples[e]] ? 1 : 0) - level;
            for (var k = 0; k < w.Length; k++) w[k] += t * _solved[e][k];
        }
        var scores = _books.Select((_, i) => Dot(Centered(i), w)).ToArray();
        // What each example would have scored had it not been one.
        for (var e = 0; e < _examples.Length; e++)
        {
            var i = _examples[e];
            var t = (has[i] ? 1 : 0) - level;
            scores[i] = t - (t - scores[i]) / (1 - _leverage[e]);
        }
        // The lowest cutoff at which at least nine in ten of the examples above it really have the tag.
        double? cutoff = null;
        int right = 0, seen = 0;
        foreach (var i in _examples.OrderByDescending(i => scores[i]))
        {
            seen++;
            if (has[i]) right++;
            if (has[i] && right >= 2 && right >= Precision * seen) cutoff = scores[i];
        }
        return cutoff is { } c ? scores.Select(s => s - c + 1e-9).ToArray() : null;
    }

    private double[] Centered(int i)
    {
        var v = new double[_mean.Length];
        for (var k = 0; k < v.Length; k++) v[k] = _books[i][k] - _mean[k];
        return v;
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (var i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    /// <summary>Turns a symmetric matrix (lower half) into its Cholesky factor, in place.</summary>
    private static void Cholesky(double[][] a)
    {
        for (var j = 0; j < a.Length; j++)
            for (var i = j; i < a.Length; i++)
            {
                var s = a[i][j];
                for (var k = 0; k < j; k++) s -= a[i][k] * a[j][k];
                a[i][j] = i == j ? Math.Sqrt(s) : s / a[j][j];
            }
    }

    private static double[] Solve(double[][] l, double[] b)
    {
        var y = (double[])b.Clone();
        for (var i = 0; i < y.Length; i++)
        {
            for (var k = 0; k < i; k++) y[i] -= l[i][k] * y[k];
            y[i] /= l[i][i];
        }
        for (var i = y.Length - 1; i >= 0; i--)
        {
            y[i] /= l[i][i];
            for (var k = 0; k < i; k++) y[k] -= l[i][k] * y[i];
        }
        return y;
    }
}

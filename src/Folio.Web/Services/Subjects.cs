using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Folio.Web.Services;

/// <summary>A kind of book Folio knows out of the box, and how to describe it to the embedding model.</summary>
public record Genre(string Name, string Description, params string[] AlsoCalled);

/// <summary>
/// Tells what books are about, from their vectors: how close a book is to any subject in words, and which
/// common genres it fits. The cutoffs were set by reading the results on 130 public-domain books and checked on 130 others.
/// </summary>
public class Subjects(ITextEmbedder embedder, VectorIndex index)
{
    // How far above a book's usual closeness to things a subject has to be. Real subjects of a book land at
    // 0.07 to 0.15; the best match for a subject no book is about stays around 0.03.
    public const double Loose = 0.04, Fits = 0.06, Close = 0.085;
    /// <summary>The same, for suggesting a genre as a tag.</summary>
    public const double GenreFits = 0.08;
    private const int MaxKept = 200;

    public static readonly IReadOnlyList<Genre> Genres =
    [
        new("Science fiction", "A science fiction novel about space travel, aliens, robots or the future.", "sci-fi", "scifi", "sf"),
        new("Fantasy", "A fantasy novel with magic, dragons, wizards and imaginary kingdoms."),
        new("Mystery", "A detective mystery novel about solving a murder or crime.", "mysteries", "crime", "detective", "crime fiction", "detective fiction"),
        new("Thriller", "A suspense thriller with danger, spies and conspiracy.", "thrillers", "suspense"),
        new("Horror", "A horror story with ghosts, monsters and terror."),
        new("Romance", "A romance novel about falling in love and courtship.", "love stories"),
        new("Historical fiction", "A historical novel set in a past century, with kings, soldiers and nobles."),
        new("Adventure", "An adventure story of sea voyages, treasure, jungle and survival."),
        new("Westerns", "A western story with cowboys, ranches, outlaws and gunfights.", "western"),
        new("Humor", "A funny, humorous book of jokes and comic situations.", "humour", "comedy", "funny"),
        new("Children's", "A children's story book for young boys and girls.", "children", "kids", "childrens"),
        new("War", "A book about war, battles, soldiers and the army.", "military"),
        new("Poetry", "A collection of poems in verse and rhyme.", "poems"),
        new("Plays", "A stage play in acts and scenes, with dialogue and stage directions.", "drama", "play"),
        new("Short stories", "A collection of short stories."),
        new("Biography", "A biography or memoir telling the life of a real person.", "biographies", "memoir", "memoirs", "autobiography"),
        new("History", "A history book about nations, events and politics of the past."),
        new("Philosophy", "A work of philosophy about reason, ethics, knowledge and being."),
        new("Religion", "A religious book about God, faith, scripture and the church."),
        new("Science", "A science book about physics, chemistry, biology or astronomy."),
        new("Travel", "A travel book describing countries, cities and journeys."),
        new("Cooking", "A cookbook with recipes and cooking instructions.", "cookbooks", "cookbook", "food", "recipes"),
        new("Art", "A book about art, painting, sculpture and architecture."),
        new("Music", "A book about music, composers and instruments."),
        new("Nature", "A nature book about animals, birds, plants and the outdoors."),
        new("Politics", "A book about politics, government, law and society."),
        new("Economics", "A book about economics, business, money and trade.", "business"),
        new("Psychology", "A psychology book about the mind, behaviour and emotions."),
        new("Health", "A book about health, medicine, the body and disease.", "medicine"),
        new("Myths and folklore", "Myths, legends, folk tales and fairy tales of a people.", "mythology", "folklore", "fairy tales", "myths"),
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<(string Model, string Text), float[]> _asked = new();
    private (string Model, float[][] Vectors)? _genres;
    /// <summary>Answers for one state of the library; dropped with it when a book is added.</summary>
    private readonly ConditionalWeakTable<object, ConcurrentDictionary<string, Dictionary<Guid, double>>> _scores = new();

    /// <summary>Every genre's vector: its name and its description, half each.</summary>
    private async Task<float[][]> GenreVectorsAsync(string model, CancellationToken ct)
    {
        if (_genres is { } g && g.Model == model) return g.Vectors;
        await _gate.WaitAsync(ct);
        try
        {
            if (_genres is { } again && again.Model == model) return again.Vectors;
            var vectors = new float[Genres.Count][];
            for (var i = 0; i < vectors.Length; i++)
            {
                var name = await embedder.EmbedAsync(Genres[i].Name, false, ct);
                var description = await embedder.EmbedAsync(Genres[i].Description, false, ct);
                vectors[i] = Vectors.Normalize(name.Zip(description, (a, b) => a + b).ToArray());
            }
            _genres = (model, vectors);
            return vectors;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// How much each book is about something, in the reader's own words. Zero is "as close as anything is to anything":
    /// all texts look rather alike to a small model, so what counts is how far the subject stands out for the book.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, double>> ScoresAsync(string model, string subject, CancellationToken ct)
    {
        var books = await index.BooksAsync(model, ct);
        var kept = _scores.GetValue(books, _ => new());
        var key = subject.Trim().ToLowerInvariant();
        if (kept.TryGetValue(key, out var known)) return known;

        var genres = await GenreVectorsAsync(model, ct);
        if (!_asked.TryGetValue((model, key), out var asked))
        {
            asked = await embedder.EmbedAsync($"A book about {subject.Trim()}.", false, ct);
            if (_asked.Count >= MaxKept) _asked.Clear();
            _asked[(model, key)] = asked;
        }
        var subjectLevel = genres.Average(g => Vectors.Dot(g, asked));
        var scores = books.ToDictionary(b => b.Key, b => Vectors.Dot(b.Value, asked) - genres.Average(g => Vectors.Dot(b.Value, g)) - subjectLevel + 0.6);
        if (kept.Count >= MaxKept) kept.Clear();
        return kept[key] = scores;
    }

    public async Task<IReadOnlySet<Guid>> BooksAboutAsync(string model, string subject, RuleOp how, CancellationToken ct)
    {
        var cutoff = how == RuleOp.Loosely ? Loose : how == RuleOp.Closely ? Close : Fits;
        return (await ScoresAsync(model, subject, ct)).Where(s => s.Value >= cutoff).Select(s => s.Key).ToHashSet();
    }

    /// <summary>The genres that stand out for a book, best first.</summary>
    public async Task<List<(Genre Genre, double Score)>> GenresOfAsync(string model, float[] book, CancellationToken ct)
    {
        var vectors = await GenreVectorsAsync(model, ct);
        var close = vectors.Select(g => (double)Vectors.Dot(book, g)).ToArray();
        var usual = close.Average();
        var fits = close.Select((c, i) => (Genre: Genres[i], Score: c - usual)).Where(x => x.Score >= GenreFits).OrderByDescending(x => x.Score).ToList();
        // To the model a history and a historical novel look alike, so a book that seems both is only the likelier one.
        var past = fits.Where(x => x.Genre.Name is "History" or "Historical fiction").Skip(1).ToList();
        return fits.Except(past).ToList();
    }
}

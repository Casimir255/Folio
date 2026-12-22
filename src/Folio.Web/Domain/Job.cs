namespace Folio.Web.Domain;

public enum JobStatus { Queued, Running, Done, Failed, Canceled }

/// <summary>A piece of background work: indexing a book, summarizing chapters, a recap, a model download.</summary>
public class Job
{
    public long Id { get; set; }
    /// <summary>What to do, e.g. "index" or "recap". See <see cref="Services.JobKinds"/>.</summary>
    public required string Kind { get; set; }
    public Guid? BookId { get; set; }
    /// <summary>Who asked for it, for jobs that belong to one reader (recaps).</summary>
    public string? UserId { get; set; }
    /// <summary>Extra input as JSON, e.g. where the reader is for a recap.</summary>
    public string? Input { get; set; }
    /// <summary>Lower runs first. Things a reader is waiting for jump the queue.</summary>
    public int Priority { get; set; } = 10;
    public JobStatus Status { get; set; } = JobStatus.Queued;
    /// <summary>0 to 1.</summary>
    public double Progress { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    /// <summary>The answer, for jobs that make one (a recap's text).</summary>
    public string? Result { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>A short summary of one chapter (or PDF page range), made once and shared by every reader of the book.</summary>
public class ChapterSummary
{
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    /// <summary>The chapter's place in reading order, from 0.</summary>
    public int Ordinal { get; set; }
    public required string Href { get; set; }
    public required string Chapter { get; set; }
    public required string Summary { get; set; }
    public required string Model { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>An embedding of a book (Ordinal -1) or of one passage in it, for search by meaning.</summary>
public class BookVector
{
    public long Id { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public int Ordinal { get; set; }
    public required byte[] Vector { get; set; }
    public required string Model { get; set; }
    public string? Snippet { get; set; }
    public string? Href { get; set; }
    public string? Chapter { get; set; }
}

/// <summary>
/// Something the local model worked out about a book, shared by all its readers: e.g. who speaks each line
/// of a chapter (Kind "speakers", Key = the chapter file). Json holds the details.
/// </summary>
public class BookInsight
{
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public required string Kind { get; set; }
    public required string Key { get; set; }
    public required string Json { get; set; }
    public required string Model { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

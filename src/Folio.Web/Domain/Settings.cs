namespace Folio.Web.Domain;

/// <summary>A server-wide setting changed from the admin page (overrides appsettings).</summary>
public class AppSetting
{
    public required string Key { get; set; }
    public string? Value { get; set; }
}

/// <summary>Per-user preferences.</summary>
public class UserPreference
{
    public required string UserId { get; set; }
    /// <summary>Books to finish this year; null when no goal is set.</summary>
    public int? YearlyGoal { get; set; }
    /// <summary>Listen-mode defaults as JSON (narrator voice, speed, character voices on, unknown-speaker voice).</summary>
    public string? ListenJson { get; set; }
    /// <summary>Reading looks as JSON: saved presets, and the settings used last, which a new device starts with.</summary>
    public string? ReaderJson { get; set; }
    /// <summary>The home page's rows as JSON, in order, with the hidden ones marked.</summary>
    public string? HomeJson { get; set; }
    /// <summary>Room for this person's books in MB, set by an admin. 0 is no limit; null follows the limit for everyone.</summary>
    public int? StorageLimitMb { get; set; }
}

/// <summary>Which books Open Library says a series has. Asked for by a reader, kept so the page doesn't ask again.</summary>
public class SeriesInfo
{
    /// <summary>The series' name in lower case.</summary>
    public required string Key { get; set; }
    public required string Json { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
}

/// <summary>A font someone uploaded for their own reading. The file is in the data folder under "fonts".</summary>
public class ReaderFont
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string UserId { get; set; }
    public required string Name { get; set; }
    public required string ContentType { get; set; }
    public long Size { get; set; }
}

/// <summary>Time spent reading one book on one day, in the reader's own time zone.</summary>
public class ReadingDay
{
    public required string UserId { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    /// <summary>Local calendar date, yyyy-MM-dd.</summary>
    public required string Date { get; set; }
    public int Seconds { get; set; }
    public int Pages { get; set; }
}

/// <summary>A group of books the user said are not duplicates, so the finder stops suggesting it.</summary>
public class DismissedDuplicate
{
    public required string OwnerId { get; set; }
    public required string Key { get; set; }
}

/// <summary>A reader's character voices for one book: narrator, dialogue voice, voice per character, speaker fixes (JSON).</summary>
public class BookCast
{
    public required string UserId { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public required string Json { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

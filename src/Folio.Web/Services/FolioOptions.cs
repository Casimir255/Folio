namespace Folio.Web.Services;

public class FolioOptions
{
    public const string Section = "Folio";

    /// <summary>Folder for the database, book files and covers.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>When false, only the first account can be created; after that, sign-up is closed.</summary>
    public bool AllowRegistration { get; set; } = false;

    /// <summary>Largest accepted upload, in megabytes.</summary>
    public int MaxUploadMb { get; set; } = 200;

    /// <summary>Mail server for password reset emails. Optional.</summary>
    public SmtpOptions Smtp { get; set; } = new();

    public BackupOptions Backups { get; set; } = new();

    public TtsOptions Tts { get; set; } = new();
}

public class TtsOptions
{
    /// <summary>Base address of a Kokoro-FastAPI server, e.g. http://kokoro:8880. Empty turns server narration off.</summary>
    public string? KokoroUrl { get; set; }
    /// <summary>Voice used until a reader picks one.</summary>
    public string DefaultVoice { get; set; } = "af_heart";
    /// <summary>Space for cached narration audio before the oldest is removed.</summary>
    public int CacheMb { get; set; } = 1024;
    /// <summary>How many paragraphs Kokoro works on at once.</summary>
    public int MaxConcurrent { get; set; } = 2;
}

public class BackupOptions
{
    /// <summary>Hours between automatic database backups; 0 turns them off.</summary>
    public int IntervalHours { get; set; } = 24;
    /// <summary>How many automatic backups to keep.</summary>
    public int Keep { get; set; } = 14;
}

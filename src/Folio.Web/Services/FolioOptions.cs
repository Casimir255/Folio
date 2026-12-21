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
}

public class BackupOptions
{
    /// <summary>Hours between automatic database backups; 0 turns them off.</summary>
    public int IntervalHours { get; set; } = 24;
    /// <summary>How many automatic backups to keep.</summary>
    public int Keep { get; set; } = 14;
}

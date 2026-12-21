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
}

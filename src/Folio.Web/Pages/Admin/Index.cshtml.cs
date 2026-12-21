using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Folio.Web.Pages.Admin;

public class IndexModel(AdminService admin, ServerSettings settings, BackupService backups, IOptions<FolioOptions> options) : PageModel
{
    public List<AdminUserDto> Users { get; private set; } = [];
    public bool AllowRegistration { get; private set; }
    public bool EmailConfigured => options.Value.Smtp.Configured;
    public List<BackupInfo> Backups { get; private set; } = [];
    public int BackupHours => options.Value.Backups.IntervalHours;
    public string MeId => User.UserId();

    public async Task OnGetAsync()
    {
        Users = await admin.UsersAsync();
        AllowRegistration = await settings.AllowRegistrationAsync();
        Backups = backups.List();
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}

using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages.Admin;

public class IndexModel(AdminService admin, ServerSettings settings, BackupService backups) : PageModel
{
    public List<AdminUserDto> Users { get; private set; } = [];
    public bool AllowRegistration { get; private set; }
    public List<BackupInfo> Backups { get; private set; } = [];
    public int BackupHours { get; private set; }
    public string MeId => User.UserId();

    public async Task OnGetAsync()
    {
        Users = await admin.UsersAsync();
        AllowRegistration = await settings.AllowRegistrationAsync();
        Backups = backups.List();
        BackupHours = await settings.NumberAsync(NumberSetting.BackupHours);
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}

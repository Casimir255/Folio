using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages.Admin;

public class HealthModel(ServerSettings settings, BackupService backups) : PageModel
{
    public List<BackupInfo> Backups { get; private set; } = [];
    public int BackupHours { get; private set; }

    public async Task OnGetAsync()
    {
        Backups = backups.List();
        BackupHours = await settings.NumberAsync(NumberSetting.BackupHours);
    }
}

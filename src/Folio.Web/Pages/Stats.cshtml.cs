using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class StatsModel(StatsService stats) : PageModel
{
    public ReadingStats Stats { get; private set; } = null!;
    public string Json { get; private set; } = "{}";

    [BindProperty(SupportsGet = true)] public int? Year { get; set; }

    public async Task OnGetAsync()
    {
        var zone = StatsService.Zone(Uri.UnescapeDataString(Request.Cookies[StatsEndpoints.TimeZoneCookie] ?? ""));
        Stats = await stats.GetAsync(User.FindFirstValue(ClaimTypes.NameIdentifier)!, Year, zone);
        Json = JsonSerializer.Serialize(Stats, JsonSerializerOptions.Web);
    }

    public string Pace()
    {
        if (Stats.Goal is null) return "";
        var diff = Stats.FinishedThisYear - (int)Math.Floor(Stats.GoalPace);
        if (Stats.FinishedThisYear >= Stats.Goal) return "Goal reached. Nice work!";
        return diff switch
        {
            0 => "Right on pace.",
            > 0 => $"{diff} {(diff == 1 ? "book" : "books")} ahead of pace.",
            _ => $"{-diff} {(diff == -1 ? "book" : "books")} behind pace.",
        };
    }
}

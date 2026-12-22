using System.Globalization;

namespace Folio.Web.Services;

/// <summary>Remembers when server narration was last asked for, to know if someone is listening now.</summary>
public class ListeningMonitor(TimeProvider clock)
{
    // Clips are fetched a passage ahead, and a long passage lasts a couple of minutes.
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(3);
    private long _last;

    public void Heard() => Interlocked.Exchange(ref _last, clock.GetUtcNow().UtcTicks);
    public bool Listening => clock.GetUtcNow().UtcTicks - Interlocked.Read(ref _last) < Window.Ticks;
}

/// <summary>When heavy AI work may run. Start and end are minutes after midnight in <paramref name="TimeZone"/>.</summary>
public record AiHours(bool Limited, int Start, int End, string? TimeZone, bool PauseWhileListening)
{
    /// <summary>True when a time of day falls in the hours, which can run past midnight (22:00 to 7:00).</summary>
    public bool Contains(int minute) => Start == End || (Start < End ? minute >= Start && minute < End : minute >= Start || minute < End);
    public static string Text(int minute) => $"{minute / 60:00}:{minute % 60:00}";
}

/// <summary>
/// Holds back heavy AI work outside the hours an admin chose, or while someone is listening. What a reader is
/// waiting for (a recap, "Who's this?") and jobs an admin started with "Run now" always go ahead.
/// </summary>
public class AiSchedule(ServerSettings settings, ListeningMonitor listening, TimeProvider clock)
{
    private const string LimitedKey = "Ai.Hours.On", StartKey = "Ai.Hours.Start", EndKey = "Ai.Hours.End", ZoneKey = "Ai.Hours.Zone", ListeningKey = "Ai.PauseWhileListening";

    public async Task<AiHours> GetAsync() => new(
        await settings.FlagAsync(LimitedKey),
        Parse(await settings.GetAsync(StartKey)) ?? 22 * 60, Parse(await settings.GetAsync(EndKey)) ?? 7 * 60,
        await settings.GetAsync(ZoneKey), await settings.FlagAsync(ListeningKey));

    public async Task SaveAsync(bool? limited, int? start, int? end, string? timeZone, bool? pauseWhileListening)
    {
        if (limited is { } l) await settings.SetFlagAsync(LimitedKey, l);
        if (start is { } s) await settings.SetAsync(StartKey, AiHours.Text(s));
        if (end is { } e) await settings.SetAsync(EndKey, AiHours.Text(e));
        if (timeZone is not null) await settings.SetAsync(ZoneKey, timeZone);
        if (pauseWhileListening is { } p) await settings.SetFlagAsync(ListeningKey, p);
    }

    /// <summary>Why heavy AI work has to wait right now, or null when it can run.</summary>
    public async Task<string?> HeldAsync()
    {
        var hours = await GetAsync();
        if (hours.Limited)
        {
            // The admin's own time zone: a server in Docker usually runs on UTC.
            var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), StatsService.Zone(hours.TimeZone));
            if (!hours.Contains(now.Hour * 60 + now.Minute)) return $"Waiting for AI hours ({AiHours.Text(hours.Start)} to {AiHours.Text(hours.End)})";
        }
        return hours.PauseWhileListening && listening.Listening ? "Waiting while someone is listening" : null;
    }

    /// <summary>"22:30" as minutes after midnight, or null.</summary>
    public static int? Parse(string? time) =>
        TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.Hour * 60 + t.Minute : null;
}

using System.Globalization;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public record ActivityInput(int Seconds, int Pages, string? Date);
public record GoalInput(int? YearlyGoal);

public record DayStat(string Date, int Seconds, int Pages);
public record NamedStat(string Name, int Seconds, int Books);
public record FinishedBook(Guid Id, string Title, string? Authors, bool HasCover, DateTimeOffset FinishedAt);

public record ReadingStats(
    int Year,
    string Today,
    int? Goal,
    int FinishedThisYear,
    /// <summary>Books a reader on pace for the goal would have finished by today.</summary>
    double GoalPace,
    int SecondsThisYear,
    int PagesThisYear,
    int DaysReadThisYear,
    int CurrentStreak,
    int LongestStreak,
    int SecondsAllTime,
    int FinishedAllTime,
    IReadOnlyList<DayStat> Last30Days,
    IReadOnlyList<DayStat> YearDays,
    IReadOnlyList<NamedStat> TopAuthors,
    IReadOnlyList<NamedStat> TopTags,
    IReadOnlyList<FinishedBook> Finished,
    IReadOnlyList<int> Years);

/// <summary>Reading stats built only from what Folio records itself: time in the reader and finished books.</summary>
public class StatsService(ApplicationDbContext db)
{
    public const string DateFormat = "yyyy-MM-dd";
    /// <summary>The most one heartbeat may add; the reader sends one about every minute.</summary>
    public const int MaxSecondsPerCall = 15 * 60;

    public static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    public static DateOnly LocalToday(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>Adds reading time for one book on one day. Returns false when the user can't see the book.</summary>
    public async Task<bool> RecordAsync(string userId, Guid bookId, ActivityInput input)
    {
        var visible = await db.Books.AnyAsync(b => b.Id == bookId && (b.OwnerId == userId || b.Shared));
        if (!visible) return false;

        var seconds = Math.Clamp(input.Seconds, 0, MaxSecondsPerCall);
        var pages = Math.Clamp(input.Pages, 0, 500);
        if (seconds == 0 && pages == 0) return true;

        // The device's local date is trusted if it is plausible: up to a day ahead of UTC (time zones),
        // or up to a month back (readings queued while offline arrive late).
        var utcToday = DateOnly.FromDateTime(DateTime.UtcNow);
        var date = DateOnly.TryParseExact(input.Date, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                   && d.DayNumber <= utcToday.DayNumber + 1 && d.DayNumber >= utcToday.DayNumber - 31 ? d : utcToday;
        var key = date.ToString(DateFormat, CultureInfo.InvariantCulture);

        var day = await db.ReadingDays.FirstOrDefaultAsync(x => x.UserId == userId && x.BookId == bookId && x.Date == key);
        if (day is null)
        {
            day = new ReadingDay { UserId = userId, BookId = bookId, Date = key };
            db.ReadingDays.Add(day);
        }
        day.Seconds = Math.Min(day.Seconds + seconds, 24 * 3600);
        day.Pages += pages;
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<int?> GoalAsync(string userId) =>
        await db.UserPreferences.Where(p => p.UserId == userId).Select(p => p.YearlyGoal).FirstOrDefaultAsync();

    public async Task SetGoalAsync(string userId, int? goal)
    {
        var pref = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId);
        if (pref is null) db.UserPreferences.Add(pref = new UserPreference { UserId = userId });
        pref.YearlyGoal = goal is > 0 ? Math.Min(goal.Value, 1000) : null;
        await db.SaveChangesAsync();
    }

    public async Task<ReadingStats> GetAsync(string userId, int? year, TimeZoneInfo zone)
    {
        var today = LocalToday(zone);
        var y = year is >= 1900 and <= 9999 ? year.Value : today.Year;
        var inv = CultureInfo.InvariantCulture;

        var days = await db.ReadingDays.Where(d => d.UserId == userId)
            .Select(d => new { d.Date, d.BookId, d.Seconds, d.Pages }).ToListAsync();
        var byDate = days.GroupBy(d => d.Date)
            .ToDictionary(g => g.Key, g => new DayStat(g.Key, g.Sum(x => x.Seconds), g.Sum(x => x.Pages)));

        // Finished books: the finish time, or for books finished before Folio tracked it, the last time read.
        var finishedRows = await db.ReadingProgress
            .Where(p => p.UserId == userId && (p.FinishedAt != null || p.Percent >= 0.99))
            .Select(p => new { p.BookId, p.FinishedAt, p.UpdatedAt, p.Book!.Title, p.Book.Authors, HasCover = p.Book.CoverContentType != null })
            .ToListAsync();
        var finished = finishedRows
            .Select(r => new FinishedBook(r.BookId, r.Title, r.Authors, r.HasCover, TimeZoneInfo.ConvertTime(r.FinishedAt ?? r.UpdatedAt, zone)))
            .OrderByDescending(f => f.FinishedAt).ToList();
        var finishedThisYear = finished.Where(f => f.FinishedAt.Year == y).ToList();

        var yearPrefix = y.ToString("0000", inv) + "-";
        var yearDays = byDate.Values.Where(d => d.Date.StartsWith(yearPrefix, StringComparison.Ordinal)).OrderBy(d => d.Date).ToList();

        var last30 = Enumerable.Range(0, 30).Select(i => today.AddDays(i - 29).ToString(DateFormat, inv))
            .Select(k => byDate.TryGetValue(k, out var s) ? s : new DayStat(k, 0, 0)).ToList();

        // Streaks: consecutive days with any reading. Today not read yet doesn't break a streak that ran to yesterday.
        var read = byDate.Values.Where(d => d.Seconds >= 60 || d.Pages > 0)
            .Select(d => DateOnly.ParseExact(d.Date, DateFormat, inv)).ToHashSet();
        var current = 0;
        for (var day = read.Contains(today) ? today : today.AddDays(-1); read.Contains(day); day = day.AddDays(-1)) current++;
        var longest = 0;
        foreach (var start in read.Where(d => !read.Contains(d.AddDays(-1))))
        {
            var n = 0;
            for (var day = start; read.Contains(day); day = day.AddDays(1)) n++;
            longest = Math.Max(longest, n);
        }

        // Top authors and tags by time spent this year.
        var bookTime = days.Where(d => d.Date.StartsWith(yearPrefix, StringComparison.Ordinal))
            .GroupBy(d => d.BookId).ToDictionary(g => g.Key, g => g.Sum(x => x.Seconds));
        var finishedIds = finishedThisYear.Select(f => f.Id).ToHashSet();
        var ids = bookTime.Keys.Concat(finishedIds).Distinct().ToList();
        var books = await db.Books.Where(b => ids.Contains(b.Id))
            .Select(b => new { b.Id, b.Authors, Tags = b.Tags.Select(t => t.Name).ToList() }).ToListAsync();

        List<NamedStat> Top(Func<IEnumerable<(string Name, Guid Book)>> pairs) => pairs()
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new NamedStat(g.First().Name,
                g.Select(p => p.Book).Distinct().Sum(b => bookTime.GetValueOrDefault(b)),
                g.Select(p => p.Book).Distinct().Count(b => finishedIds.Contains(b))))
            .Where(s => s.Seconds > 0 || s.Books > 0)
            .OrderByDescending(s => s.Seconds).ThenByDescending(s => s.Books).ThenBy(s => s.Name)
            .Take(6).ToList();

        var topAuthors = Top(() => books.SelectMany(b => SplitAuthors(b.Authors).Select(a => (a, b.Id))));
        var topTags = Top(() => books.SelectMany(b => b.Tags.Select(t => (t, b.Id))));

        var dayOfYear = y == today.Year ? today.DayOfYear : y < today.Year ? (DateTime.IsLeapYear(y) ? 366 : 365) : 0;
        var goal = await GoalAsync(userId);
        var pace = goal is { } g2 ? g2 * dayOfYear / (DateTime.IsLeapYear(y) ? 366.0 : 365.0) : 0;

        var years = byDate.Keys.Select(k => int.Parse(k[..4], inv))
            .Concat(finished.Select(f => f.FinishedAt.Year)).Append(today.Year)
            .Distinct().OrderByDescending(x => x).ToList();

        return new ReadingStats(
            y, today.ToString(DateFormat, inv), goal, finishedThisYear.Count, pace,
            yearDays.Sum(d => d.Seconds), yearDays.Sum(d => d.Pages), yearDays.Count(d => d.Seconds >= 60 || d.Pages > 0),
            current, longest, byDate.Values.Sum(d => d.Seconds), finished.Count,
            last30, yearDays, topAuthors, topTags, finishedThisYear, years);
    }

    public static IEnumerable<string> SplitAuthors(string? authors) =>
        (authors ?? "").Split([',', '&', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => a.Length > 0 && !a.Equals("and", StringComparison.OrdinalIgnoreCase));

    public static string Duration(int seconds)
    {
        if (seconds < 60) return seconds == 0 ? "0 min" : "<1 min";
        var h = seconds / 3600;
        var m = seconds % 3600 / 60;
        return h == 0 ? $"{m} min" : m == 0 ? $"{h} h" : $"{h} h {m} min";
    }
}

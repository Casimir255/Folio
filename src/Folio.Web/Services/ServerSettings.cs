using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>A whole-number setting an admin can change, with its allowed range and where its starting value comes from.</summary>
public sealed record NumberSetting(string Key, int Min, int Max, Func<FolioOptions, int> Default)
{
    public static readonly NumberSetting
        MaxUploadMb = new("Uploads.MaxMb", 1, 4096, o => o.MaxUploadMb),
        BackupHours = new("Backups.IntervalHours", 0, 24 * 90, o => o.Backups.IntervalHours),
        BackupKeep = new("Backups.Keep", 1, 365, o => o.Backups.Keep),
        TtsCacheMb = new("Tts.CacheMb", 16, 1024 * 1024, o => o.Tts.CacheMb),
        TtsConcurrent = new("Tts.MaxConcurrent", 1, 16, o => o.Tts.MaxConcurrent),
        FolderScanMinutes = new("Folders.ScanMinutes", 0, 7 * 24 * 60, _ => 60),
        StorageLimitMb = new("Storage.LimitMb", 0, 100 * 1024 * 1024, _ => 0),
        AiThreads = new("Ai.Threads", 0, 256, o => o.Ai.Threads),
        // Under 50 changes nothing (a line needs at least an even chance to be placed at all).
        SpeakerCutoff = new("Ai.SpeakerCutoff", 60, 95, _ => (int)Math.Round(SpeechRules.SureEnough * 100));

    public bool Allows(int value) => value >= Min && value <= Max;
}

/// <summary>
/// The saved settings, kept in memory so that reading one doesn't cost a database query. Emptied whenever a setting
/// is saved or the database is swapped (a restore); the next read loads them all again in one query.
/// </summary>
public sealed class SettingsCache
{
    private readonly Lock _lock = new();
    private IReadOnlyDictionary<string, string?>? _values;
    private long _version;

    public (IReadOnlyDictionary<string, string?>? Values, long Version) Read() { lock (_lock) return (_values, _version); }

    /// <summary>Keeps what was just loaded, unless a setting was saved while it was being read.</summary>
    public void Keep(IReadOnlyDictionary<string, string?> values, long version) { lock (_lock) if (version == _version) _values = values; }

    public void Clear() { lock (_lock) { _values = null; _version++; } }
}

/// <summary>Server-wide settings stored in the database, falling back to appsettings.</summary>
public class ServerSettings(ApplicationDbContext db, IOptions<FolioOptions> options, IDataProtectionProvider protection, ILogger<ServerSettings> logger, SettingsCache cache)
{
    private async ValueTask<IReadOnlyDictionary<string, string?>> SavedAsync()
    {
        var (values, version) = cache.Read();
        if (values is not null) return values;
        values = await db.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
        cache.Keep(values, version);
        return values;
    }

    public const string AllowRegistrationKey = "AllowRegistration", AdminTwoFactorKey = "Security.AdminTwoFactor";
    public const string SmtpHostKey = "Smtp.Host", SmtpPortKey = "Smtp.Port", SmtpUsernameKey = "Smtp.Username",
        SmtpPasswordKey = "Smtp.Password", SmtpFromKey = "Smtp.From";

    private IDataProtector Protector => protection.CreateProtector("Folio.Smtp.Password");

    public async Task<bool> AllowRegistrationAsync() => await FlagAsync(AllowRegistrationKey, options.Value.AllowRegistration);

    public Task SetAllowRegistrationAsync(bool allow) => SetFlagAsync(AllowRegistrationKey, allow);

    public async Task<bool> FlagAsync(string key, bool fallback = false) => await GetAsync(key) is { } v ? v == "true" : fallback;

    public Task SetFlagAsync(string key, bool on) => SetAsync(key, on ? "true" : "false");

    public async Task<int> NumberAsync(NumberSetting setting) =>
        int.TryParse(await GetAsync(setting.Key), out var n) && setting.Allows(n) ? n : setting.Default(options.Value);

    public Task SetNumberAsync(NumberSetting setting, int value) =>
        setting.Allows(value) ? SetAsync(setting.Key, value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : throw new ArgumentOutOfRangeException(nameof(value), $"{setting.Key} must be between {setting.Min} and {setting.Max}.");

    /// <summary>The mail server: what was saved on the admin page, or else appsettings.</summary>
    public async Task<SmtpOptions> SmtpAsync()
    {
        var saved = await SavedAsync();
        var o = options.Value.Smtp;
        if (!saved.TryGetValue(SmtpHostKey, out var host)) return o;
        return new SmtpOptions
        {
            Host = host,
            Port = int.TryParse(saved.GetValueOrDefault(SmtpPortKey), out var port) ? port : 587,
            Username = saved.GetValueOrDefault(SmtpUsernameKey),
            // No password saved on the page yet: the one in appsettings still applies, as long as it is for the same server.
            Password = saved.GetValueOrDefault(SmtpPasswordKey) is { } p ? Unprotect(p) : host == o.Host ? o.Password : null,
            From = saved.GetValueOrDefault(SmtpFromKey),
        };
    }

    /// <summary>Saves the mail server. A null password keeps the saved one; an empty one removes it.</summary>
    public async Task SetSmtpAsync(SmtpOptions smtp)
    {
        await SetAsync(SmtpHostKey, smtp.Host ?? "");
        await SetAsync(SmtpPortKey, smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await SetAsync(SmtpUsernameKey, smtp.Username ?? "");
        await SetAsync(SmtpFromKey, smtp.From ?? "");
        // Encrypted, so a copy of the database (a backup, say) doesn't give the password away.
        if (smtp.Password is { } p) await SetAsync(SmtpPasswordKey, p.Length == 0 ? "" : Protector.Protect(p));
    }

    private string? Unprotect(string value)
    {
        if (value.Length == 0) return null;
        try { return Protector.Unprotect(value); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // A database restored onto another server: its keys are not here.
            logger.LogWarning("The saved mail password can't be read on this server. Enter it again in Server admin.");
            return null;
        }
    }

    /// <summary>A setting saved from the admin page, or null when it was never set there.</summary>
    public async Task<string?> GetAsync(string key) => (await SavedAsync()).GetValueOrDefault(key);

    /// <summary>Saves a setting; null removes it so the appsettings value applies again.</summary>
    public async Task SetAsync(string key, string? value)
    {
        var setting = await db.AppSettings.FindAsync(key);
        if (value is null) { if (setting is not null) db.AppSettings.Remove(setting); }
        else if (setting is null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else setting.Value = value;
        try { await db.SaveChangesAsync(); }
        finally { cache.Clear(); }
    }
}

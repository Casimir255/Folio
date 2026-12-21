using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public static class Roles
{
    public const string Admin = "Admin";
}

/// <summary>Makes the first account on the server an admin.</summary>
public class FolioUserManager(
    IUserStore<IdentityUser> store, IOptions<IdentityOptions> options, IPasswordHasher<IdentityUser> hasher,
    IEnumerable<IUserValidator<IdentityUser>> userValidators, IEnumerable<IPasswordValidator<IdentityUser>> passwordValidators,
    ILookupNormalizer normalizer, IdentityErrorDescriber errors, IServiceProvider services, ILogger<UserManager<IdentityUser>> logger)
    : UserManager<IdentityUser>(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
{
    public override async Task<IdentityResult> CreateAsync(IdentityUser user)
    {
        var result = await base.CreateAsync(user);
        if (result.Succeeded && (await GetUsersInRoleAsync(Roles.Admin)).Count == 0)
            await AddToRoleAsync(user, Roles.Admin);
        return result;
    }
}

/// <summary>Server-wide settings stored in the database, falling back to appsettings.</summary>
public class ServerSettings(ApplicationDbContext db, IOptions<FolioOptions> options)
{
    public const string AllowRegistrationKey = "AllowRegistration";

    public async Task<bool> AllowRegistrationAsync()
    {
        var value = await db.AppSettings.Where(s => s.Key == AllowRegistrationKey).Select(s => s.Value).FirstOrDefaultAsync();
        return value is null ? options.Value.AllowRegistration : value == "true";
    }

    public Task SetAllowRegistrationAsync(bool allow) => SetAsync(AllowRegistrationKey, allow ? "true" : "false");

    /// <summary>A setting saved from the admin page, or null when it was never set there.</summary>
    public Task<string?> GetAsync(string key) =>
        db.AppSettings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync();

    /// <summary>Saves a setting; null removes it so the appsettings value applies again.</summary>
    public async Task SetAsync(string key, string? value)
    {
        var setting = await db.AppSettings.FindAsync(key);
        if (value is null) { if (setting is not null) db.AppSettings.Remove(setting); }
        else if (setting is null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else setting.Value = value;
        await db.SaveChangesAsync();
    }
}

public static class AccountSetup
{
    /// <summary>Creates the Admin role and, on servers from before roles existed, promotes the first user.</summary>
    public static async Task EnsureAdminAsync(IServiceProvider services)
    {
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        var users = services.GetRequiredService<UserManager<IdentityUser>>();
        var db = services.GetRequiredService<ApplicationDbContext>();
        if (!await roles.RoleExistsAsync(Roles.Admin)) await roles.CreateAsync(new IdentityRole(Roles.Admin));
        if ((await users.GetUsersInRoleAsync(Roles.Admin)).Count > 0) return;

        // The user who added the first book, or else any user.
        var firstOwner = await db.Books.OrderBy(b => b.AddedAt).Select(b => b.OwnerId).FirstOrDefaultAsync();
        var user = (firstOwner is null ? null : await users.FindByIdAsync(firstOwner))
                   ?? await users.Users.OrderBy(u => u.Email).FirstOrDefaultAsync();
        if (user is not null) await users.AddToRoleAsync(user, Roles.Admin);
    }

    /// <summary>A random password that meets the password rules, for admin resets.</summary>
    public static string TemporaryPassword()
    {
        const string letters = "abcdefghjkmnpqrstuvwxyz", upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", digits = "23456789";
        static int rng(int n) => System.Security.Cryptography.RandomNumberGenerator.GetInt32(n);
        var chars = Enumerable.Range(0, 10).Select(_ => letters[rng(letters.Length)])
            .Append(upper[rng(upper.Length)]).Append(upper[rng(upper.Length)])
            .Append(digits[rng(digits.Length)]).Append(digits[rng(digits.Length)]).ToArray();
        System.Security.Cryptography.RandomNumberGenerator.Shuffle(chars.AsSpan());
        return $"{new string(chars[..7])}-{new string(chars[7..])}";
    }
}

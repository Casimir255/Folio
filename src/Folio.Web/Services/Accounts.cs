using Folio.Web.Data;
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

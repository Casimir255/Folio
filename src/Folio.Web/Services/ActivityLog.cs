using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>Records sign-ins and what admins change. Writing to it never gets in the way of the thing it records.</summary>
public class ActivityLog(IServiceScopeFactory scopes, IHttpContextAccessor http, ILogger<ActivityLog> logger)
{
    private const int KeepDays = 365, KeepEntries = 10_000;

    /// <summary>Something the signed-in admin did.</summary>
    public Task AdminAsync(string what) => AddAsync(ActivityKind.Admin, http.HttpContext?.User.Identity?.Name, what);

    public async Task AddAsync(ActivityKind kind, string? who, string what)
    {
        try
        {
            // Its own database connection, so it can't save half-made changes of the request it runs in.
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entry = new ActivityEntry { Kind = kind, Who = Text.Truncate(who, 256), What = Text.Truncate(what, 500)!, Ip = http.HttpContext?.Connection.RemoteIpAddress?.ToString() };
            db.Activity.Add(entry);
            await db.SaveChangesAsync();
            if (entry.Id % 100 == 0)
            {
                var oldest = DateTimeOffset.UtcNow.AddDays(-KeepDays);
                await db.Activity.Where(a => a.At < oldest || a.Id <= entry.Id - KeepEntries).ExecuteDeleteAsync();
            }
        }
        catch (Exception e) { logger.LogError(e, "Couldn't write to the activity log: {What}", what); }
    }
}

/// <summary>Signs people in as usual, and notes each sign-in and failed try in the activity log.</summary>
public class FolioSignInManager(UserManager<IdentityUser> users, IHttpContextAccessor http, IUserClaimsPrincipalFactory<IdentityUser> claims,
    IOptions<IdentityOptions> options, ILogger<SignInManager<IdentityUser>> logger, IAuthenticationSchemeProvider schemes, IUserConfirmation<IdentityUser> confirmation, ActivityLog activity)
    : SignInManager<IdentityUser>(users, http, claims, options, logger, schemes, confirmation)
{
    public override async Task<SignInResult> PasswordSignInAsync(string userName, string password, bool isPersistent, bool lockoutOnFailure)
    {
        // What was typed isn't kept: people type passwords into the wrong box.
        if (await UserManager.FindByNameAsync(userName) is not { } user)
        {
            await activity.AddAsync(ActivityKind.SignInFailed, null, "Tried to sign in to an account that doesn't exist");
            return SignInResult.Failed;
        }
        return await PasswordSignInAsync(user, password, isPersistent, lockoutOnFailure);
    }

    public override async Task<SignInResult> PasswordSignInAsync(IdentityUser user, string password, bool isPersistent, bool lockoutOnFailure)
    {
        var result = await base.PasswordSignInAsync(user, password, isPersistent, lockoutOnFailure);
        // With two-factor on, this is only half of it: the code decides.
        if (!result.RequiresTwoFactor) await NoteAsync(user, result, "Wrong password");
        return result;
    }

    public override async Task<SignInResult> TwoFactorAuthenticatorSignInAsync(string code, bool isPersistent, bool rememberClient)
    {
        var user = await GetTwoFactorAuthenticationUserAsync();
        var result = await base.TwoFactorAuthenticatorSignInAsync(code, isPersistent, rememberClient);
        if (user is not null) await NoteAsync(user, result, "Right password, wrong two-factor code");
        return result;
    }

    public override async Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
    {
        var user = await GetTwoFactorAuthenticationUserAsync();
        var result = await base.TwoFactorRecoveryCodeSignInAsync(recoveryCode);
        if (user is not null) await NoteAsync(user, result, "Right password, wrong recovery code", "Signed in with a recovery code");
        return result;
    }

    private Task NoteAsync(IdentityUser user, SignInResult result, string wrong, string right = "Signed in") => result.Succeeded
        ? activity.AddAsync(ActivityKind.SignIn, user.Email, right)
        : activity.AddAsync(ActivityKind.SignInFailed, user.Email, result.IsLockedOut ? "Tried to sign in to a locked account" : wrong);
}

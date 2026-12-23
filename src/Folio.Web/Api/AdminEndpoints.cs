using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record AdminUserDto(string Id, string Email, bool IsAdmin, bool Locked, bool TwoFactor, int Books, long Bytes, DateTimeOffset? LastActive,
    int? StorageLimitMb = null, int? EffectiveLimitMb = null);
public record NewUser(string Email, string Password, bool IsAdmin);

public static class AdminEndpoints
{
    public static void MapAdminApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/admin")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

        api.MapGet("/users", async (AdminService admin) => Results.Ok(await admin.UsersAsync()));
        api.MapPost("/users", CreateUserAsync);
        api.MapPost("/users/{id}/reset-password", ResetPasswordAsync);
        api.MapPut("/users/{id}/admin", SetAdminAsync);
        api.MapPut("/users/{id}/lock", SetLockAsync);
        api.MapPut("/users/{id}/storage", SetStorageAsync);
        api.MapDelete("/users/{id}", DeleteUserAsync);

        api.MapGet("/invites", async (ApplicationDbContext db) => Results.Ok(await db.Invites.OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.Id, i.Note, i.CreatedAt, i.ExpiresAt, i.UsedAt, i.UsedBy }).ToListAsync()));
        api.MapPost("/invites", async (NewInvite body, InviteService invites, ActivityLog activity) =>
        {
            var days = body.Days ?? 7;
            if (days is < 1 or > InviteService.MaxDays) return Results.BadRequest(new { error = $"An invite can last 1 to {InviteService.MaxDays} days." });
            var (invite, token) = await invites.CreateAsync(body.Note, days);
            await activity.AdminAsync(invite.Note is null ? "Made an invite link" : $"Made an invite link for {invite.Note}");
            // The only time the link can be seen.
            return Results.Ok(new { id = invite.Id, path = $"/join/{token}", expiresAt = invite.ExpiresAt });
        });
        api.MapDelete("/invites/{id:guid}", async (Guid id, ApplicationDbContext db, ActivityLog activity) =>
        {
            if (await db.Invites.FindAsync(id) is not { } invite) return Results.NotFound();
            db.Invites.Remove(invite);
            await db.SaveChangesAsync();
            if (invite.UsedAt is null) await activity.AdminAsync(invite.Note is null ? "Took back an invite link" : $"Took back the invite link for {invite.Note}");
            return Results.NoContent();
        });

        api.MapGet("/activity", async (ApplicationDbContext db, string? kind, long? before, int? take) =>
        {
            var q = db.Activity.AsNoTracking();
            if (kind == "admin") q = q.Where(a => a.Kind == ActivityKind.Admin);
            else if (kind == "signin") q = q.Where(a => a.Kind != ActivityKind.Admin);
            if (before is { } b) q = q.Where(a => a.Id < b);
            return Results.Ok(await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 100, 1, 200))
                .Select(a => new { a.Id, a.At, a.Kind, a.Who, a.What, a.Ip }).ToListAsync());
        });

        api.MapGet("/backups", (BackupService backups) => Results.Ok(backups.List()));
        api.MapPost("/backups", async (BackupService backups, ActivityLog activity) =>
        {
            var made = await backups.CreateAsync();
            await activity.AdminAsync("Backed up the database");
            return Results.Ok(made);
        });
        api.MapGet("/backups/{name}", async (string name, BackupService backups, ActivityLog activity) =>
        {
            if (backups.PathFor(name) is not { } path) return Results.NotFound();
            await activity.AdminAsync($"Downloaded the backup {name}");
            return Results.File(path, "application/vnd.sqlite3", name);
        });
        api.MapGet("/backup.zip", async (BackupService backups, ActivityLog activity) =>
        {
            await activity.AdminAsync("Downloaded a full backup");
            return Results.File(await backups.FullArchiveAsync(), "application/zip", $"folio-full-backup-{DateTime.UtcNow:yyyy-MM-dd}.zip");
        });
    }

    public record AdminFlag(bool IsAdmin);
    public record LockFlag(bool Locked);
    /// <summary>Mb: 0 for no limit, null to follow the limit for everyone.</summary>
    public record StorageInput(int? Mb);
    public record NewInvite(string? Note, int? Days);

    private static async Task<IResult> CreateUserAsync(NewUser body, UserManager<IdentityUser> users, ActivityLog activity)
    {
        var email = body.Email?.Trim();
        if (string.IsNullOrEmpty(email) || !email.Contains('@')) return Results.BadRequest(new { error = "Enter an email address." });
        var user = new IdentityUser { UserName = email, Email = email, EmailConfirmed = true };
        var result = await users.CreateAsync(user, body.Password ?? "");
        if (!result.Succeeded) return Results.BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });
        if (body.IsAdmin) await users.AddToRoleAsync(user, Roles.Admin);
        await activity.AdminAsync($"Added {email}{(body.IsAdmin ? " as an admin" : "")}");
        return Results.Ok(new { id = user.Id });
    }

    private static async Task<IResult> ResetPasswordAsync(string id, UserManager<IdentityUser> users, ActivityLog activity)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        var password = AccountSetup.TemporaryPassword();
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, password);
        if (!result.Succeeded) return Results.BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await activity.AdminAsync($"Reset the password of {user.Email}");
        return Results.Ok(new { temporaryPassword = password });
    }

    private static async Task<IResult> SetAdminAsync(string id, AdminFlag body, ClaimsPrincipal me, UserManager<IdentityUser> users, ActivityLog activity)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        if (!body.IsAdmin)
        {
            var admins = await users.GetUsersInRoleAsync(Roles.Admin);
            if (admins.Count <= 1 && admins.Any(a => a.Id == id))
                return Results.BadRequest(new { error = "There must be at least one admin." });
            await users.RemoveFromRoleAsync(user, Roles.Admin);
        }
        else if (!await users.IsInRoleAsync(user, Roles.Admin))
            await users.AddToRoleAsync(user, Roles.Admin);
        await activity.AdminAsync(body.IsAdmin ? $"Made {user.Email} an admin" : $"Removed {user.Email} as an admin");
        return Results.NoContent();
    }

    private static async Task<IResult> SetLockAsync(string id, LockFlag body, ClaimsPrincipal me, UserManager<IdentityUser> users, ActivityLog activity)
    {
        if (id == me.UserId()) return Results.BadRequest(new { error = "You can't lock your own account." });
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        await users.SetLockoutEnabledAsync(user, true);
        await users.SetLockoutEndDateAsync(user, body.Locked ? DateTimeOffset.MaxValue : null);
        // Sign them out of existing sessions.
        await users.UpdateSecurityStampAsync(user);
        await activity.AdminAsync($"{(body.Locked ? "Locked" : "Unlocked")} the account of {user.Email}");
        return Results.NoContent();
    }

    private static async Task<IResult> SetStorageAsync(string id, StorageInput body, UserManager<IdentityUser> users, ApplicationDbContext db, ActivityLog activity)
    {
        if (body.Mb is { } mb && !NumberSetting.StorageLimitMb.Allows(mb)) return Results.BadRequest(new { error = "Enter 0 or more megabytes." });
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        var pref = await db.UserPreferences.FindAsync(id);
        if (pref is null) db.UserPreferences.Add(pref = new UserPreference { UserId = id });
        pref.StorageLimitMb = body.Mb;
        await db.SaveChangesAsync();
        await activity.AdminAsync(body.Mb switch { null => $"{user.Email} now has the storage limit for everyone", 0 => $"Took away the storage limit of {user.Email}", var m => $"Set the storage limit of {user.Email} to {m} MB" });
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteUserAsync(string id, ClaimsPrincipal me, AdminService admin, UserManager<IdentityUser> users, ActivityLog activity)
    {
        if (id == me.UserId()) return Results.BadRequest(new { error = "You can't delete your own account here." });
        var email = (await users.FindByIdAsync(id))?.Email;
        if (!await admin.DeleteUserAsync(id)) return Results.NotFound();
        await activity.AdminAsync($"Deleted the account of {email} with its books");
        return Results.NoContent();
    }
}

public class AdminService(ApplicationDbContext db, UserManager<IdentityUser> users, BookStorage storage, SearchIndex search, ServerSettings settings, ReaderFonts fonts)
{
    public async Task<List<AdminUserDto>> UsersAsync()
    {
        var all = await users.Users.OrderBy(u => u.Email).ToListAsync();
        var admins = (await users.GetUsersInRoleAsync(Roles.Admin)).Select(u => u.Id).ToHashSet();
        var books = await db.Books.GroupBy(b => b.OwnerId).Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(b => b.LinkedPath == null ? b.FileSize : 0) }).ToDictionaryAsync(x => x.Key);
        var active = (await db.ReadingProgress.Select(p => new { p.UserId, p.UpdatedAt }).ToListAsync())
            .GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.Max(p => p.UpdatedAt));
        var limits = await db.UserPreferences.Where(p => p.StorageLimitMb != null).ToDictionaryAsync(p => p.UserId, p => p.StorageLimitMb);
        var everyone = await settings.NumberAsync(NumberSetting.StorageLimitMb);
        return all.Select(u => new AdminUserDto(
            u.Id, u.Email ?? u.UserName ?? "", admins.Contains(u.Id),
            u.LockoutEnd is { } end && end > DateTimeOffset.UtcNow, u.TwoFactorEnabled,
            books.GetValueOrDefault(u.Id)?.Count ?? 0, books.GetValueOrDefault(u.Id)?.Bytes ?? 0,
            active.TryGetValue(u.Id, out var a) ? a : null,
            limits.GetValueOrDefault(u.Id), StorageLimits.Effective(limits.GetValueOrDefault(u.Id), everyone, admins.Contains(u.Id)))).ToList();
    }

    /// <summary>Deletes an account with its books, files, shelves, notes and stats.</summary>
    public async Task<bool> DeleteUserAsync(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return false;
        var bookIds = await db.Books.Where(b => b.OwnerId == id).Select(b => b.Id).ToListAsync();

        await db.Annotations.Where(a => a.UserId == id).ExecuteDeleteAsync();
        await db.ReadingProgress.Where(p => p.UserId == id).ExecuteDeleteAsync();
        await db.ReadingDays.Where(d => d.UserId == id).ExecuteDeleteAsync();
        await db.Shelves.Where(s => s.OwnerId == id).ExecuteDeleteAsync();
        await db.UserPreferences.Where(p => p.UserId == id).ExecuteDeleteAsync();
        await fonts.RemoveAllAsync(id);
        await db.BookCasts.Where(c => c.UserId == id).ExecuteDeleteAsync();
        await db.DismissedDuplicates.Where(d => d.OwnerId == id).ExecuteDeleteAsync();
        await db.Books.Where(b => b.OwnerId == id).ExecuteDeleteAsync();
        foreach (var bookId in bookIds)
        {
            await search.RemoveAsync(bookId);
            storage.Delete(bookId);
        }
        await users.DeleteAsync(user);
        return true;
    }
}

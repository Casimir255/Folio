using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Api;

public record AdminUserDto(string Id, string Email, bool IsAdmin, bool Locked, bool TwoFactor, int Books, long Bytes, DateTimeOffset? LastActive);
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
        api.MapDelete("/users/{id}", DeleteUserAsync);
        api.MapGet("/settings", async (ServerSettings settings, IOptions<FolioOptions> options) =>
            Results.Ok(new { allowRegistration = await settings.AllowRegistrationAsync(), emailConfigured = options.Value.Smtp.Configured }));
        api.MapPut("/settings", async (SettingsInput body, ServerSettings settings) =>
        {
            if (body.AllowRegistration is { } allow) await settings.SetAllowRegistrationAsync(allow);
            return Results.NoContent();
        });
        api.MapGet("/backups", (BackupService backups) => Results.Ok(backups.List()));
        api.MapPost("/backups", async (BackupService backups) => Results.Ok(await backups.CreateAsync()));
        api.MapGet("/backups/{name}", (string name, BackupService backups) =>
            backups.PathFor(name) is { } path ? Results.File(path, "application/vnd.sqlite3", name) : Results.NotFound());
        api.MapGet("/backup.zip", async (BackupService backups) =>
            Results.File(await backups.FullArchiveAsync(), "application/zip", $"folio-full-backup-{DateTime.UtcNow:yyyy-MM-dd}.zip"));
    }

    public record SettingsInput(bool? AllowRegistration);
    public record AdminFlag(bool IsAdmin);
    public record LockFlag(bool Locked);

    private static async Task<IResult> CreateUserAsync(NewUser body, UserManager<IdentityUser> users)
    {
        var email = body.Email?.Trim();
        if (string.IsNullOrEmpty(email) || !email.Contains('@')) return Results.BadRequest(new { error = "Enter an email address." });
        var user = new IdentityUser { UserName = email, Email = email, EmailConfirmed = true };
        var result = await users.CreateAsync(user, body.Password ?? "");
        if (!result.Succeeded) return Results.BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });
        if (body.IsAdmin) await users.AddToRoleAsync(user, Roles.Admin);
        return Results.Ok(new { id = user.Id });
    }

    private static async Task<IResult> ResetPasswordAsync(string id, UserManager<IdentityUser> users)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        var password = AccountSetup.TemporaryPassword();
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, password);
        if (!result.Succeeded) return Results.BadRequest(new { error = string.Join(" ", result.Errors.Select(e => e.Description)) });
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        return Results.Ok(new { temporaryPassword = password });
    }

    private static async Task<IResult> SetAdminAsync(string id, AdminFlag body, ClaimsPrincipal me, UserManager<IdentityUser> users)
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
        return Results.NoContent();
    }

    private static async Task<IResult> SetLockAsync(string id, LockFlag body, ClaimsPrincipal me, UserManager<IdentityUser> users)
    {
        if (id == me.UserId()) return Results.BadRequest(new { error = "You can't lock your own account." });
        var user = await users.FindByIdAsync(id);
        if (user is null) return Results.NotFound();
        await users.SetLockoutEnabledAsync(user, true);
        await users.SetLockoutEndDateAsync(user, body.Locked ? DateTimeOffset.MaxValue : null);
        // Sign them out of existing sessions.
        await users.UpdateSecurityStampAsync(user);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteUserAsync(string id, ClaimsPrincipal me, AdminService admin)
    {
        if (id == me.UserId()) return Results.BadRequest(new { error = "You can't delete your own account here." });
        return await admin.DeleteUserAsync(id) ? Results.NoContent() : Results.NotFound();
    }
}

public class AdminService(ApplicationDbContext db, UserManager<IdentityUser> users, BookStorage storage, SearchIndex search)
{
    public async Task<List<AdminUserDto>> UsersAsync()
    {
        var all = await users.Users.OrderBy(u => u.Email).ToListAsync();
        var admins = (await users.GetUsersInRoleAsync(Roles.Admin)).Select(u => u.Id).ToHashSet();
        var books = await db.Books.GroupBy(b => b.OwnerId).Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(b => b.FileSize) }).ToDictionaryAsync(x => x.Key);
        var active = (await db.ReadingProgress.Select(p => new { p.UserId, p.UpdatedAt }).ToListAsync())
            .GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.Max(p => p.UpdatedAt));
        return all.Select(u => new AdminUserDto(
            u.Id, u.Email ?? u.UserName ?? "", admins.Contains(u.Id),
            u.LockoutEnd is { } end && end > DateTimeOffset.UtcNow, u.TwoFactorEnabled,
            books.GetValueOrDefault(u.Id)?.Count ?? 0, books.GetValueOrDefault(u.Id)?.Bytes ?? 0,
            active.TryGetValue(u.Id, out var a) ? a : null)).ToList();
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

using Folio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>How much room each person's books may take. Books in library folders don't count: Folio doesn't store them.</summary>
public class StorageLimits(ApplicationDbContext db, ServerSettings settings)
{
    /// <summary>A person's limit in MB, or null for none: their own if they have one, else everyone's, which admins are free of.</summary>
    public static int? Effective(int? own, int everyone, bool isAdmin) => (own ?? (isAdmin ? 0 : everyone)) is > 0 and var mb ? mb : null;

    /// <summary>Null when a file of this size fits, or a message saying why it doesn't.</summary>
    public async Task<string?> RefuseAsync(string userId, long bytes, CancellationToken ct)
    {
        var own = await db.UserPreferences.Where(p => p.UserId == userId).Select(p => p.StorageLimitMb).FirstOrDefaultAsync(ct);
        var isAdmin = await db.UserRoles.Join(db.Roles, r => r.RoleId, r => r.Id, (u, r) => new { u.UserId, r.Name }).AnyAsync(r => r.UserId == userId && r.Name == Roles.Admin, ct);
        if (Effective(own, await settings.NumberAsync(NumberSetting.StorageLimitMb), isAdmin) is not { } limit) return null;
        var used = await db.Books.Where(b => b.OwnerId == userId && b.LinkedPath == null).SumAsync(b => b.FileSize, ct);
        return used + bytes <= limit * 1024L * 1024L ? null
            : $"Your library is full: this would go over your {(limit >= 1024 ? $"{limit / 1024.0:0.#} GB" : $"{limit} MB")}. Remove some books, or ask the admin for more room.";
    }
}

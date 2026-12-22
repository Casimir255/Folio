using System.Security.Cryptography;
using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>One-time invite links, so people can join while sign-up stays closed.</summary>
public class InviteService(ApplicationDbContext db)
{
    public const string Cookie = "folio.invite";
    /// <summary>Where the registration gate leaves the invite (its hash) for the account being made.</summary>
    public const string RequestItem = "folio.invite";
    public const int MaxDays = 90;

    /// <summary>Makes an invite. The token is only ever known here; the database keeps its hash.</summary>
    public async Task<(Invite Invite, string Token)> CreateAsync(string? note, int days)
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        var invite = new Invite { TokenHash = Hash(token), Note = Text.Truncate(string.IsNullOrWhiteSpace(note) ? null : note.Trim(), 100), ExpiresAt = DateTimeOffset.UtcNow.AddDays(days) };
        db.Invites.Add(invite);
        await db.SaveChangesAsync();
        return (invite, token);
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The invite's hash if the link still works, else null.</summary>
    public async Task<string?> CheckAsync(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        var (hash, now) = (Hash(token), DateTimeOffset.UtcNow);
        return await db.Invites.AnyAsync(i => i.TokenHash == hash && i.UsedAt == null && i.ExpiresAt > now) ? hash : null;
    }

    /// <summary>Uses an invite up. False when someone else just did.</summary>
    public async Task<bool> ClaimAsync(string hash, string? email)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.Invites.Where(i => i.TokenHash == hash && i.UsedAt == null && i.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.UsedAt, now).SetProperty(i => i.UsedBy, email)) == 1;
    }

    /// <summary>Gives an invite back when the account couldn't be made.</summary>
    public Task ReleaseAsync(string hash) =>
        db.Invites.Where(i => i.TokenHash == hash).ExecuteUpdateAsync(s => s.SetProperty(i => i.UsedAt, (DateTimeOffset?)null).SetProperty(i => i.UsedBy, (string?)null));
}

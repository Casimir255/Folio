namespace Folio.Web.Domain;

/// <summary>A one-time link that lets someone create an account while sign-up is closed.</summary>
public class Invite
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>SHA-256 of the secret in the link. The link itself is shown once and never stored.</summary>
    public required string TokenHash { get; set; }
    /// <summary>Who it's for, in the admin's words.</summary>
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public string? UsedBy { get; set; }
}

public enum ActivityKind { SignIn, SignInFailed, Admin }

/// <summary>A sign-in or a change an admin made. Accounts are kept by email so entries outlive them.</summary>
public class ActivityEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public ActivityKind Kind { get; set; }
    public string? Who { get; set; }
    public required string What { get; set; }
    public string? Ip { get; set; }
}

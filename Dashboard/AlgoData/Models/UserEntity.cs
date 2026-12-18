namespace AlgoData.Models;

/// <summary>A person who can log in to the Dashboard. Table `AppUsers`.</summary>
public sealed class UserEntity
{
    public int Id { get; set; }

    /// <summary>Login name. Always stored trimmed and lower-case; unique.</summary>
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>ASP.NET Core PasswordHasher (PBKDF2) output. The plain password is never stored.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Owner | Admin | Trader | Viewer. What each role may do is defined in code (Dashboard/Auth/Permissions.cs).</summary>
    public string Role { get; set; } = "Viewer";

    public bool IsActive { get; set; } = true;

    /// <summary>True for a new or reset account: the user must choose their own password at the next login.</summary>
    public bool MustChangePassword { get; set; }

    public int FailedLogins { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>Only the Owner can switch this on. Reserved for live trading (not built yet); everyone is paper-only.</summary>
    public bool LiveApproved { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public int? CreatedByUserId { get; set; }
}

/// <summary>Who did what and when (logins, user changes, password resets). Table `AuditLog`.</summary>
public sealed class AuditLogEntity
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public int? UserId { get; set; }
    public string UserEmail { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
}
using System.ComponentModel.DataAnnotations;

namespace Dashboard.Models;

public sealed class LoginViewModel
{
    public string Email { get; set; } = "";
    public string Password { get; set; } = "";
    public string? ReturnUrl { get; set; }
    public string? Error { get; set; }
}

public sealed class SetupViewModel
{
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Password { get; set; } = "";
    public string Confirm { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class ChangePasswordViewModel
{
    public string Current { get; set; } = "";
    public string NewPassword { get; set; } = "";
    public string Confirm { get; set; } = "";
    public bool Forced { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }

    // Profile page (the change-password form lives on it)
    public bool IsProfile { get; set; }
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string RoleName { get; set; } = "";
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class UserRow
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "";
    public bool IsActive { get; set; }
    public bool MustChangePassword { get; set; }
    public bool LiveApproved { get; set; }
    public bool Locked { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public bool CanManage { get; set; }
}

public sealed class UsersViewModel
{
    public List<UserRow> Users { get; set; } = new();
    public string[] AssignableRoles { get; set; } = Array.Empty<string>();
    public string? Message { get; set; }
    public string? Error { get; set; }
    public bool CanApproveLive { get; set; }
}

/// <summary>Shown once, straight after a user is created or a password is reset.</summary>
public sealed class PasswordIssuedViewModel
{
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Password { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class AuditViewModel
{
    public List<AlgoData.Models.AuditLogEntity> Rows { get; set; } = new();
}

public sealed class BrokerRow
{
    public int Id { get; set; }
    public string BrokerType { get; set; } = "";
    public string Label { get; set; } = "";
    public string OwnerEmail { get; set; } = "";
    public bool Mine { get; set; }
    public bool PastedToken { get; set; }
    public string RedirectUri { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset? LastCheckAt { get; set; }
    public string LastMessage { get; set; } = "";
}

public sealed class BrokersViewModel
{
    public List<BrokerRow> Accounts { get; set; } = new();
    public string DefaultRedirect { get; set; } = "";
    public string? Message { get; set; }
    public string? Error { get; set; }
}

public sealed class TradingRow
{
    public string Strategy { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Lots { get; set; } = 1;
}

public sealed class TradingViewModel
{
    public List<TradingRow> Rows { get; set; } = new();
    public decimal? DailyLossLimit { get; set; }
    public string? TelegramChatId { get; set; }
    public int MaxLots { get; set; }
    public bool IsOwner { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
}
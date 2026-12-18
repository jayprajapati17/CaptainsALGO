using System.Security.Claims;

namespace Dashboard.Auth;

public static class Roles
{
    public const string Owner = "Owner";
    public const string Admin = "Admin";
    public const string Trader = "Trader";
    public const string Viewer = "Viewer";

    public static readonly string[] All = { Owner, Admin, Trader, Viewer };

    /// <summary>Higher number = more power. Used so nobody manages a role equal to or above their own (the Owner can manage everyone else).</summary>
    public static int Rank(string role) => role switch { Owner => 4, Admin => 3, Trader => 2, Viewer => 1, _ => 0 };

    /// <summary>Roles an actor may give to a new or edited user.</summary>
    public static IEnumerable<string> Assignable(string actorRole) => actorRole switch
    {
        Owner => new[] { Admin, Trader, Viewer },
        Admin => new[] { Trader, Viewer },
        _ => Array.Empty<string>()
    };

    /// <summary>Whether the actor may change / disable / reset the target (never self through these actions).</summary>
    public static bool CanManage(string actorRole, string targetRole) =>
        actorRole == Owner ? targetRole != Owner : actorRole == Admin && Rank(targetRole) < Rank(Admin);
}

/// <summary>Code checks a permission, never a role name. The role -> permission table is below.</summary>
public static class Permissions
{
    public const string ViewOwn = "view.own";            // Live, History, Signals, Performance
    public const string ViewAll = "view.all";            // all users' positions (phase 3, when positions get an owner)
    public const string TradeExit = "trade.exit";        // manual Exit button
    public const string StrategySelf = "strategy.self";  // own strategy on/off, lots, limits (phase 3)
    public const string BrokerSelf = "broker.self";      // own brokers and token (phase 2)
    public const string BrokerAll = "broker.all";        // other users' brokers (phase 2)
    public const string UsersManage = "users.manage";    // create / disable users, reset passwords, roles
    public const string SettingsEdit = "settings.edit";  // global strategy Settings page
    public const string LiveApprove = "live.approve";    // flag a user as live-approved
    public const string AuditView = "audit.view";
    public const string WorkerControl = "worker.control"; // start / stop / restart the Worker from the Live page (Owner, Admin)

    public const string ClaimType = "perm";

    public static readonly string[] All =
    {
        ViewOwn, ViewAll, TradeExit, StrategySelf, BrokerSelf, BrokerAll, UsersManage, SettingsEdit, LiveApprove, AuditView, WorkerControl
    };

    private static readonly Dictionary<string, string[]> ByRole = new()
    {
        [Roles.Owner] = All,
        [Roles.Admin] = new[] { ViewOwn, ViewAll, TradeExit, StrategySelf, BrokerSelf, BrokerAll, UsersManage, AuditView, WorkerControl },
        [Roles.Trader] = new[] { ViewOwn, TradeExit, StrategySelf, BrokerSelf },
        [Roles.Viewer] = new[] { ViewOwn }
    };

    public static IReadOnlyList<string> For(string role) => ByRole.TryGetValue(role, out var p) ? p : Array.Empty<string>();
}

public static class PrincipalExtensions
{
    public static bool Can(this ClaimsPrincipal user, string permission) => user.HasClaim(Permissions.ClaimType, permission);
    public static int? UserId(this ClaimsPrincipal user) => int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    public static string RoleName(this ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
    public static string Email(this ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
}
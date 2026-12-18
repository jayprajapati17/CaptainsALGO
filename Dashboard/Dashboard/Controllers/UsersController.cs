using AlgoData.Data;
using AlgoData.Models;
using Dashboard.Auth;
using Dashboard.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Dashboard.Controllers;

/// <summary>User management (create, disable, role, password reset) and the audit log.</summary>
public sealed class UsersController : Controller
{
    private readonly NiftyBotDbContext _db;
    private readonly AuditService _audit;
    private readonly IMemoryCache _cache;

    public UsersController(NiftyBotDbContext db, AuditService audit, IMemoryCache cache) { _db = db; _audit = audit; _cache = cache; }

    [HttpGet, Authorize(Policy = Permissions.UsersManage)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var vm = await BuildAsync(ct);
        vm.Message = TempData["UsersMessage"] as string;
        vm.Error = TempData["UsersError"] as string;
        return View(vm);
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Permissions.UsersManage)]
    public async Task<IActionResult> Create(string? displayName, string? email, string? role, CancellationToken ct)
    {
        var actorRole = User.RoleName();
        var name = (displayName ?? "").Trim();
        var mail = (email ?? "").Trim().ToLowerInvariant();

        string? error = null;
        if (name.Length == 0) error = "Enter the person's name.";
        else if (!AccountController.IsEmail(mail)) error = "Enter a valid email address.";
        else if (!Roles.Assignable(actorRole).Contains(role ?? "")) error = "You cannot create a user with that role.";
        else if (await _db.Users.AnyAsync(u => u.Email == mail, ct)) error = "A user with this email already exists.";
        if (error is not null) { TempData["UsersError"] = error; return RedirectToAction(nameof(Index)); }

        var password = PasswordTools.Generate();
        var user = new UserEntity
        {
            Email = mail,
            DisplayName = name,
            Role = role!,
            PasswordHash = PasswordTools.Hash(password),
            IsActive = true,
            MustChangePassword = true,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByUserId = User.UserId()
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("User.Created", $"{mail} as {role}", User.UserId(), User.Email(), ct);
        return View("PasswordIssued", new PasswordIssuedViewModel { Email = mail, DisplayName = name, Password = password, Reason = "Account created" });
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Permissions.UsersManage)]
    public async Task<IActionResult> ResetPassword(int id, CancellationToken ct)
    {
        var user = await ManageableAsync(id, ct);
        if (user is null) return Denied();
        var password = PasswordTools.Generate();
        user.PasswordHash = PasswordTools.Hash(password);
        user.MustChangePassword = true; user.FailedLogins = 0; user.LockedUntil = null;
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await _audit.WriteAsync("User.PasswordReset", user.Email, User.UserId(), User.Email(), ct);
        return View("PasswordIssued", new PasswordIssuedViewModel { Email = user.Email, DisplayName = user.DisplayName, Password = password, Reason = "Password reset" });
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Permissions.UsersManage)]
    public async Task<IActionResult> SetActive(int id, bool active, CancellationToken ct)
    {
        var user = await ManageableAsync(id, ct);
        if (user is null) return Denied();
        user.IsActive = active;
        if (active) { user.FailedLogins = 0; user.LockedUntil = null; }
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await _audit.WriteAsync(active ? "User.Enabled" : "User.Disabled", user.Email, User.UserId(), User.Email(), ct);
        TempData["UsersMessage"] = $"{user.Email} {(active ? "enabled" : "disabled")}.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Permissions.UsersManage)]
    public async Task<IActionResult> SetRole(int id, string? role, CancellationToken ct)
    {
        var user = await ManageableAsync(id, ct);
        if (user is null || !Roles.Assignable(User.RoleName()).Contains(role ?? "")) return Denied();
        var old = user.Role;
        user.Role = role!;
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await _audit.WriteAsync("User.RoleChanged", $"{user.Email}: {old} -> {role}", User.UserId(), User.Email(), ct);
        TempData["UsersMessage"] = $"{user.Email} is now {role}. They are logged out and see the new access at their next login.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Owner only. The flag is a record that the Owner approved this person for live trading; live trading itself is not built yet.</summary>
    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Permissions.LiveApprove)]
    public async Task<IActionResult> SetLive(int id, bool approved, CancellationToken ct)
    {
        var user = await ManageableAsync(id, ct);
        if (user is null) return Denied();
        user.LiveApproved = approved;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(approved ? "User.LiveApproved" : "User.LiveRevoked", user.Email, User.UserId(), User.Email(), ct);
        TempData["UsersMessage"] = $"Live approval for {user.Email}: {(approved ? "ON" : "OFF")}. (Everyone still trades on paper.)";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet, Authorize(Policy = Permissions.AuditView)]
    public async Task<IActionResult> Audit(CancellationToken ct) =>
        View(new AuditViewModel { Rows = await _db.AuditLogs.AsNoTracking().OrderByDescending(a => a.At).Take(300).ToListAsync(ct) });

    // ------------------------------------------------------------------ helpers
    /// <summary>The target user, only when the signed-in person is allowed to manage them (never themselves).</summary>
    private async Task<UserEntity?> ManageableAsync(int id, CancellationToken ct)
    {
        if (id == User.UserId()) return null;
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        return user is not null && Roles.CanManage(User.RoleName(), user.Role) ? user : null;
    }

    private IActionResult Denied()
    {
        TempData["UsersError"] = "You are not allowed to do that to this user.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<UsersViewModel> BuildAsync(CancellationToken ct)
    {
        var actorRole = User.RoleName();
        var now = DateTimeOffset.UtcNow;
        var me = User.UserId();
        var rows = await _db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
        return new UsersViewModel
        {
            AssignableRoles = Roles.Assignable(actorRole).ToArray(),
            CanApproveLive = User.Can(Permissions.LiveApprove),
            Users = rows.Select(u => new UserRow
            {
                Id = u.Id,
                Email = u.Email,
                DisplayName = u.DisplayName,
                Role = u.Role,
                IsActive = u.IsActive,
                MustChangePassword = u.MustChangePassword,
                LiveApproved = u.LiveApproved,
                LastLoginAt = u.LastLoginAt,
                Locked = u.LockedUntil > now,
                CanManage = u.Id != me && Roles.CanManage(actorRole, u.Role)
            }).ToList()
        };
    }
}
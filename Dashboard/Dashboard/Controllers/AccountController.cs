using System.Net;
using AlgoData.Data;
using AlgoData.Models;
using Dashboard.Auth;
using Dashboard.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Dashboard.Controllers;

/// <summary>Login, logout, first-time Owner setup and changing your own password.</summary>
public sealed class AccountController : Controller
{
    private const int MaxFailedLogins = 5;
    private static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

    private readonly NiftyBotDbContext _db;
    private readonly AuditService _audit;
    private readonly IMemoryCache _cache;

    public AccountController(NiftyBotDbContext db, AuditService audit, IMemoryCache cache) { _db = db; _audit = audit; _cache = cache; }

    // ------------------------------------------------------------------ login
    [HttpGet, AllowAnonymous]
    public async Task<IActionResult> Login(string? returnUrl, CancellationToken ct)
    {
        if (!await _db.Users.AnyAsync(ct)) return RedirectToAction(nameof(Setup));
        if (User.Identity?.IsAuthenticated == true) return RedirectToAction("Index", "Live");
        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel vm, CancellationToken ct)
    {
        const string generic = "Email or password is not correct.";
        var email = (vm.Email ?? "").Trim().ToLowerInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        var now = DateTimeOffset.UtcNow;

        if (user is { LockedUntil: { } until } && until > now)
        {
            await _audit.WriteAsync("Login.Blocked", "Account is locked", user.Id, email, ct);
            vm.Password = ""; vm.Error = $"Too many wrong attempts. Try again in {Math.Ceiling((until - now).TotalMinutes):0} minute(s), or ask an admin.";
            return View(vm);
        }

        var ok = PasswordTools.Verify(user, vm.Password ?? "");
        if (!ok || user is null)
        {
            if (user is not null)
            {
                user.FailedLogins++;
                if (user.FailedLogins >= MaxFailedLogins)
                {
                    user.LockedUntil = now + LockFor; user.FailedLogins = 0;
                    await _db.SaveChangesAsync(ct);
                    await _audit.WriteAsync("Login.Locked", $"Locked for {LockFor.TotalMinutes:0} min after {MaxFailedLogins} wrong passwords", user.Id, email, ct);
                    vm.Password = ""; vm.Error = generic;
                    return View(vm);
                }
                await _db.SaveChangesAsync(ct);
            }
            await _audit.WriteAsync("Login.Failed", user is null ? "Unknown email" : "Wrong password", user?.Id, email, ct);
            vm.Password = ""; vm.Error = generic;
            return View(vm);
        }

        if (!user.IsActive)
        {
            await _audit.WriteAsync("Login.Disabled", "Disabled account tried to log in", user.Id, email, ct);
            vm.Password = ""; vm.Error = "This account is disabled. Please contact the admin.";
            return View(vm);
        }

        user.FailedLogins = 0; user.LockedUntil = null; user.LastLoginAt = now;
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.BuildPrincipal(user),
            new AuthenticationProperties { IsPersistent = false });
        await _audit.WriteAsync("Login.Success", $"Role {user.Role}", user.Id, user.Email, ct);

        if (user.MustChangePassword) return RedirectToAction(nameof(ChangePassword));
        return !string.IsNullOrEmpty(vm.ReturnUrl) && Url.IsLocalUrl(vm.ReturnUrl) ? LocalRedirect(vm.ReturnUrl) : RedirectToAction("Index", "Live");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await _audit.WriteAsync("Logout", "", User.UserId(), User.Email(), ct);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login));
    }

    [HttpGet, AllowAnonymous]
    public IActionResult AccessDenied() => View();

    // ------------------------------------------------------------------ first-time Owner setup
    // Only while there are no users, and only from the PC itself (localhost), so nobody on the WiFi can claim the Owner account.
    [HttpGet, AllowAnonymous]
    public async Task<IActionResult> Setup(CancellationToken ct)
    {
        if (await _db.Users.AnyAsync(ct)) return RedirectToAction(nameof(Login));
        if (!IsLocal()) return View("SetupLocalOnly");
        return View(new SetupViewModel());
    }

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Setup(SetupViewModel vm, CancellationToken ct)
    {
        if (await _db.Users.AnyAsync(ct)) return RedirectToAction(nameof(Login));
        if (!IsLocal()) return View("SetupLocalOnly");

        var email = (vm.Email ?? "").Trim().ToLowerInvariant();
        var name = (vm.DisplayName ?? "").Trim();
        vm.Password = ""; vm.Confirm = "";   // never send a password back to the browser
        if (name.Length == 0) { vm.Error = "Enter your name."; return View(vm); }
        if (!IsEmail(email)) { vm.Error = "Enter a valid email address."; return View(vm); }
        var raw = Request.Form["Password"].ToString();
        if (raw != Request.Form["Confirm"].ToString()) { vm.Error = "The two passwords do not match."; return View(vm); }
        var problem = PasswordTools.Validate(raw);
        if (problem is not null) { vm.Error = problem; return View(vm); }

        var owner = new UserEntity
        {
            Email = email,
            DisplayName = name,
            PasswordHash = PasswordTools.Hash(raw),
            Role = Roles.Owner,
            IsActive = true,
            MustChangePassword = false,
            CreatedAt = DateTimeOffset.UtcNow,
            LastLoginAt = DateTimeOffset.UtcNow
        };
        _db.Users.Add(owner);
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("Owner.Setup", "First Owner account created", owner.Id, owner.Email, ct);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.BuildPrincipal(owner));
        return RedirectToAction("Index", "Live");
    }

    // ------------------------------------------------------------------ change own password
    [HttpGet]
    public async Task<IActionResult> ChangePassword(CancellationToken ct)
    {
        var u = await CurrentUserAsync(ct);
        if (u is null) return RedirectToAction(nameof(Login));
        if (!u.MustChangePassword) return RedirectToAction(nameof(Profile));   // the form lives on the profile page
        return View(new ChangePasswordViewModel { Forced = true });
    }

    // ------------------------------------------------------------------ my profile (name, account facts, change password)
    [HttpGet]
    public async Task<IActionResult> Profile(CancellationToken ct)
    {
        var u = await CurrentUserAsync(ct);
        if (u is null) return RedirectToAction(nameof(Login));
        return View("ChangePassword", ProfileVm(u, new ChangePasswordViewModel()));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProfile(string? displayName, CancellationToken ct)
    {
        var user = await CurrentUserAsync(ct);
        if (user is null) return RedirectToAction(nameof(Login));
        var name = (displayName ?? "").Trim();
        if (name.Length is 0 or > 100)
            return View("ChangePassword", ProfileVm(user, new ChangePasswordViewModel { Error = "Enter your name (up to 100 characters)." }));
        user.DisplayName = name;
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.BuildPrincipal(user));
        await _audit.WriteAsync("Profile.Updated", "Changed own display name", user.Id, user.Email, ct);
        TempData["Flash"] = "Profile saved.";
        return RedirectToAction(nameof(Profile));
    }

    private static ChangePasswordViewModel ProfileVm(UserEntity u, ChangePasswordViewModel vm)
    {
        vm.IsProfile = true; vm.Forced = false;
        vm.DisplayName = u.DisplayName; vm.Email = u.Email; vm.RoleName = u.Role; vm.LastLoginAt = u.LastLoginAt;
        return vm;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel vm, CancellationToken ct)
    {
        var user = await CurrentUserAsync(ct);
        if (user is null) return RedirectToAction(nameof(Login));
        vm.Forced = user.MustChangePassword;
        if (!vm.Forced) ProfileVm(user, vm);
        var current = vm.Current ?? ""; var next = vm.NewPassword ?? ""; var confirm = vm.Confirm ?? "";
        vm.Current = ""; vm.NewPassword = ""; vm.Confirm = "";

        if (!PasswordTools.Verify(user, current)) { vm.Error = "Current password is not correct."; return View(vm); }
        if (next != confirm) { vm.Error = "The two new passwords do not match."; return View(vm); }
        if (next == current) { vm.Error = "The new password must be different from the current one."; return View(vm); }
        var problem = PasswordTools.Validate(next);
        if (problem is not null) { vm.Error = problem; return View(vm); }

        var wasForced = user.MustChangePassword;
        user.PasswordHash = PasswordTools.Hash(next);
        user.MustChangePassword = false; user.FailedLogins = 0; user.LockedUntil = null;
        await _db.SaveChangesAsync(ct);
        AuthSetup.Forget(_cache, user.Id);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.BuildPrincipal(user));   // new stamp, so this session stays valid
        await _audit.WriteAsync("Password.Changed", "Changed own password", user.Id, user.Email, ct);
        TempData["Flash"] = "Password changed.";
        return wasForced ? RedirectToAction("Index", "Live") : RedirectToAction(nameof(Profile));
    }

    // ------------------------------------------------------------------ helpers
    private async Task<UserEntity?> CurrentUserAsync(CancellationToken ct)
    {
        var id = User.UserId();
        return id is null ? null : await _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
    }

    private bool IsLocal()
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        return ip is null || IPAddress.IsLoopback(ip);
    }

    internal static bool IsEmail(string s)
    {
        if (s.Length is 0 or > 200) return false;
        try { var a = new System.Net.Mail.MailAddress(s); return a.Address == s && s.Contains('.', StringComparison.Ordinal); }
        catch { return false; }
    }
}
using System.Security.Claims;
using AlgoData.Data;
using AlgoData.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Dashboard.Auth;

public static class AuthSetup
{
    public const string StampClaim = "stamp";
    public const string MustChangeClaim = "mcp";

    public static ClaimsPrincipal BuildPrincipal(UserEntity u)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, u.Id.ToString()),
            new(ClaimTypes.Name, u.DisplayName),
            new(ClaimTypes.Email, u.Email),
            new(ClaimTypes.Role, u.Role),
            new(StampClaim, PasswordTools.Stamp(u.PasswordHash)),
            new(MustChangeClaim, u.MustChangePassword ? "1" : "0")
        };
        claims.AddRange(Permissions.For(u.Role).Select(p => new Claim(Permissions.ClaimType, p)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static IServiceCollection AddDashboardAuth(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddScoped<AuditService>();

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/Account/Login";
                o.AccessDeniedPath = "/Account/AccessDenied";
                o.Cookie.Name = "ct.auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;   // plain http on the home network
                o.ExpireTimeSpan = TimeSpan.FromHours(12);
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = ValidateAsync;
            });

        services.AddAuthorization(o =>
        {
            foreach (var p in Permissions.All) o.AddPolicy(p, b => b.RequireClaim(Permissions.ClaimType, p));
            // Everything needs a login unless a controller is marked [AllowAnonymous].
            o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        });
        return services;
    }

    /// <summary>
    /// Re-checks the user about every 30 seconds: a disabled user, a changed role or a changed password ends the old session.
    /// </summary>
    private static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var id = ctx.Principal?.UserId();
        if (id is null) { await Reject(ctx); return; }

        var cache = ctx.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
        var snapshot = await cache.GetOrCreateAsync($"user-snap:{id}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            var db = ctx.HttpContext.RequestServices.GetRequiredService<NiftyBotDbContext>();
            var u = await db.Users.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.IsActive, x.Role, x.PasswordHash, x.MustChangePassword }).FirstOrDefaultAsync();
            return u is null ? null : new Snapshot(u.IsActive, u.Role, PasswordTools.Stamp(u.PasswordHash), u.MustChangePassword);
        });

        var p = ctx.Principal!;
        if (snapshot is null || !snapshot.IsActive || snapshot.Role != p.RoleName()
            || snapshot.Stamp != p.FindFirstValue(StampClaim)
            || (snapshot.MustChange ? "1" : "0") != p.FindFirstValue(MustChangeClaim))
            await Reject(ctx);
    }

    public static void Forget(IMemoryCache cache, int userId) => cache.Remove($"user-snap:{userId}");

    private static async Task Reject(CookieValidatePrincipalContext ctx)
    {
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    private sealed record Snapshot(bool IsActive, string Role, string Stamp, bool MustChange);

    /// <summary>A user who must pick a new password can only reach the change-password page and Logout.</summary>
    public static IApplicationBuilder UseForcePasswordChange(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated == true && ctx.User.FindFirstValue(MustChangeClaim) == "1")
        {
            var path = ctx.Request.Path.Value ?? "";
            var allowed = path.StartsWith("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase)
                          || path.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase);
            if (!allowed) { ctx.Response.Redirect("/Account/ChangePassword"); return; }
        }
        await next();
    });
}
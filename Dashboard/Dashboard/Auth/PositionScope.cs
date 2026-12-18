using AlgoData.Models;
using Microsoft.EntityFrameworkCore;

namespace Dashboard.Auth;

/// <summary>Which position rows a signed-in user may see. The Owner's own trades are the master rows (UserId null); everyone else's are copies with their UserId.</summary>
public static class PositionScope
{
    public static IQueryable<PositionEntity> Scoped(this IQueryable<PositionEntity> q, System.Security.Claims.ClaimsPrincipal user, string? who)
    {
        var me = user.UserId() ?? -1;
        var isOwner = user.RoleName() == Roles.Owner;
        if (user.Can(Permissions.ViewAll) && !string.IsNullOrEmpty(who))
        {
            if (who == "all") return q;
            if (who == "owner") return q.Where(p => p.UserId == null);
            if (int.TryParse(who, out var id)) return q.Where(p => p.UserId == id);
        }
        return isOwner ? q.Where(p => p.UserId == null || p.UserId == me) : q.Where(p => p.UserId == me);
    }

    /// <summary>The choices for the user picker (empty unless the viewer has view.all): value and label.</summary>
    public static async Task<List<(string Value, string Label)>> OptionsAsync(AlgoData.Data.NiftyBotDbContext db, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        var list = new List<(string, string)>();
        if (!user.Can(Permissions.ViewAll)) return list;
        list.Add(("", "Me"));
        list.Add(("all", "Everyone"));
        list.Add(("owner", "Owner (strategy engine)"));
        var users = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.Users.AsNoTracking().Where(u => u.Role != Roles.Owner).OrderBy(u => u.DisplayName).Select(u => new { u.Id, u.DisplayName, u.Email }), ct);
        foreach (var u in users) list.Add((u.Id.ToString(), string.IsNullOrWhiteSpace(u.DisplayName) ? u.Email : u.DisplayName));
        return list;
    }

    /// <summary>"mine" for the default, otherwise the validated choice (only people with view.all may choose).</summary>
    public static string Who(System.Security.Claims.ClaimsPrincipal user, string? who) =>
        user.Can(Permissions.ViewAll) && !string.IsNullOrEmpty(who) && (who is "all" or "owner" || int.TryParse(who, out _)) ? who! : "";
}
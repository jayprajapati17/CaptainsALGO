using AlgoData.Data;
using AlgoData.Models;
using AlgoWorker.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AlgoWorker.Services.MultiUser;

/// <summary>Every few seconds: a user whose day result (closed + open) has reached their daily loss limit gets all open copies closed.</summary>
public sealed class UserRiskMonitor : BackgroundService
{
    private readonly IDbContextFactory<NiftyBotDbContext> _dbf;
    private readonly UserTradeMirror _mirror;
    private readonly IHubContext<PositionHub> _hub;
    private readonly ILogger<UserRiskMonitor> _log;

    public UserRiskMonitor(IDbContextFactory<NiftyBotDbContext> dbf, UserTradeMirror mirror, IHubContext<PositionHub> hub, ILogger<UserRiskMonitor> log)
    { _dbf = dbf; _mirror = mirror; _hub = hub; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); await CheckAsync(stop); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogError(ex, "User risk check failed."); }
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var withOpen = await db.Positions.AsNoTracking()
            .Where(p => p.Status == PositionStatus.Open && p.UserId != null).Select(p => p.UserId!.Value).Distinct().ToListAsync(ct);
        if (withOpen.Count == 0) return;
        var limits = await db.UserTradeSettings.AsNoTracking()
            .Where(s => s.DailyLossLimit != null && s.DailyLossLimit > 0 && withOpen.Contains(s.UserId)).ToListAsync(ct);

        foreach (var s in limits)
        {
            if (await UserTradeMirror.DayResultAsync(db, s.UserId, ct) > -s.DailyLossLimit!.Value) continue;
            var open = await db.Positions.AsNoTracking().Where(p => p.UserId == s.UserId && p.Status == PositionStatus.Open).Select(p => p.Id).ToListAsync(ct);
            foreach (var id in open)
            {
                var row = await _mirror.CloseChildAsync(id, s.UserId, "Daily loss limit reached", ct);
                if (row is not null) await _mirror.PushChildAsync(_hub, row);
            }
            _log.LogWarning("User {User} reached the daily loss limit ({Limit}); {Count} open copy/copies closed.", s.UserId, s.DailyLossLimit, open.Count);
        }
    }
}
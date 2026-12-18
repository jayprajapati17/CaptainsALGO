using AlgoData.Data;
using AlgoData.Models;
using AlgoWorker.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AlgoWorker.Services.MultiUser;

/// <summary>
/// Paper trades for every user, without touching the strategies. A strategy still manages ONE position (the master, which is the
/// Owner's). Whenever it opens, updates or closes that position, this service does the same to a copy for each Admin/Trader:
/// same prices and times, but the user's own lots. A user's copy is skipped when the user switched that strategy off, set 0 lots,
/// or has already hit the daily loss limit. Nothing here sends an order to any broker.
/// </summary>
public sealed class UserTradeMirror
{
    private sealed record Child(int Id, int UserId, int Quantity);

    private readonly IDbContextFactory<NiftyBotDbContext> _dbf;
    private readonly ILogger<UserTradeMirror> _log;
    private readonly UserNotifier _notify;
    private readonly Dictionary<int, List<Child>> _children = new();   // master id -> that master's open copies
    private readonly object _lock = new();

    public UserTradeMirror(IDbContextFactory<NiftyBotDbContext> dbf, ILogger<UserTradeMirror> log, UserNotifier notify)
    {
        _dbf = dbf; _log = log; _notify = notify;
        PositionBroadcast.Mirror = this;
    }

    public static string Group(int userId) => "u-" + userId;
    public const string MasterGroup = "master";

    // ---------------------------------------------------------------- master opened
    public async Task OnOpenedAsync(int masterId, PositionEntity master, CancellationToken ct)
    {
        if (masterId <= 0) return;
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            var users = await db.Users.AsNoTracking()
                .Where(u => u.IsActive && (u.Role == "Admin" || u.Role == "Trader"))
                .Select(u => u.Id).ToListAsync(ct);
            if (users.Count == 0) { Remember(masterId, new List<Child>()); return; }

            var prefs = await db.UserStrategyPrefs.AsNoTracking()
                .Where(p => p.Strategy == master.Strategy && users.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, ct);
            var limits = await db.UserTradeSettings.AsNoTracking()
                .Where(s => s.DailyLossLimit != null && users.Contains(s.UserId)).ToDictionaryAsync(s => s.UserId, s => s.DailyLossLimit!.Value, ct);

            var baseLot = Underlyings.LotSize(master.Underlying);
            var rows = new List<PositionEntity>();
            foreach (var uid in users)
            {
                var enabled = true; var lots = 1;
                if (prefs.TryGetValue(uid, out var p)) { enabled = p.Enabled; lots = p.Lots; }
                lots = Math.Min(lots, TradeLimits.MaxLotsPerTrade);
                if (!enabled || lots <= 0) continue;
                if (limits.TryGetValue(uid, out var limit) && await DayResultAsync(db, uid, ct) <= -limit)
                {
                    _log.LogInformation("User {User}: daily loss limit reached, copy of {Symbol} skipped.", uid, master.TradingSymbol);
                    continue;
                }
                rows.Add(CopyFor(master, masterId, uid, baseLot * lots));
            }
            if (rows.Count == 0) { Remember(masterId, new List<Child>()); return; }

            db.Positions.AddRange(rows);
            await db.SaveChangesAsync(ct);
            Remember(masterId, rows.Select(r => new Child(r.Id, r.UserId!.Value, r.LotSize)).ToList());
            _log.LogInformation("Copied position {Master} ({Symbol}) to {Count} user(s).", masterId, master.TradingSymbol, rows.Count);
            _ = Task.Run(() => _notify.OpenedAsync(rows));   // Telegram never delays the strategy
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not create the users' copies of position {Master}.", masterId);   // never disturb the strategy
        }
    }

    private static PositionEntity CopyFor(PositionEntity m, int masterId, int userId, int quantity) => new()
    {
        Strategy = m.Strategy,
        Direction = m.Direction,
        Leg = m.Leg,
        Underlying = m.Underlying,
        InstrumentKey = m.InstrumentKey,
        TradingSymbol = m.TradingSymbol,
        Strike = m.Strike,
        OptionType = m.OptionType,
        Expiry = m.Expiry,
        LotSize = quantity,
        SpotAtEntry = m.SpotAtEntry,
        EntryPremium = m.EntryPremium,
        EntryTime = m.EntryTime,
        Confidence = m.Confidence,
        AdxAtEntry = m.AdxAtEntry,
        AdxNCandlesAgo = m.AdxNCandlesAgo,
        BrokenLevel = m.BrokenLevel,
        Status = PositionStatus.Open,
        LastKnownPremium = m.LastKnownPremium == 0 ? m.EntryPremium : m.LastKnownPremium,
        LastUpdateTime = m.LastUpdateTime,
        StopLossPremium = m.StopLossPremium,
        StopLossSpot = m.StopLossSpot,
        PeakPremium = m.PeakPremium,
        PeakSpot = m.PeakSpot,
        CreatedAt = DateTimeOffset.UtcNow,
        UserId = userId,
        SourcePositionId = masterId
    };

    /// <summary>The user's result today: closed P&amp;L plus the open copies marked to their last premium.</summary>
    public static async Task<decimal> DayResultAsync(NiftyBotDbContext db, int userId, CancellationToken ct)
    {
        var start = MarketTime.StartOfDay(MarketTime.Today);
        var rows = await db.Positions.AsNoTracking()
            .Where(p => p.UserId == userId && (p.Status == PositionStatus.Open || p.ExitTime >= start))
            .Select(p => new { p.Status, p.FinalPnlRupees, p.LastKnownPremium, p.EntryPremium, p.LotSize }).ToListAsync(ct);
        return rows.Sum(r => r.Status == PositionStatus.Closed ? r.FinalPnlRupees ?? 0m : (r.LastKnownPremium - r.EntryPremium) * r.LotSize);
    }

    // ---------------------------------------------------------------- master updated / closed
    public async Task OnPremiumAsync(int masterId, decimal premium, DateTimeOffset time, CancellationToken ct)
    {
        if (masterId <= 0) return;
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            await db.Positions.Where(p => p.SourcePositionId == masterId && p.Status == PositionStatus.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.LastKnownPremium, premium).SetProperty(p => p.LastUpdateTime, time), ct);
        }
        catch (Exception ex) { _log.LogError(ex, "Could not update the copies of position {Master}.", masterId); }
    }

    public async Task OnStopLossAsync(int masterId, decimal? slPremium, decimal? slSpot, CancellationToken ct)
    {
        if (masterId <= 0) return;
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            await db.Positions.Where(p => p.SourcePositionId == masterId && p.Status == PositionStatus.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.StopLossPremium, slPremium).SetProperty(p => p.StopLossSpot, slSpot), ct);
        }
        catch (Exception ex) { _log.LogError(ex, "Could not update the stop-loss of the copies of position {Master}.", masterId); }
    }

    public async Task OnClosedAsync(int masterId, decimal exitPremium, DateTimeOffset exitTime, string reason, double pnlPercent, CancellationToken ct)
    {
        if (masterId <= 0) return;
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            var closing = await db.Positions.AsNoTracking().Where(p => p.SourcePositionId == masterId && p.Status == PositionStatus.Open && p.UserId != null)
                .Select(p => new UserNotifier.Closed(p.UserId!.Value, p.Strategy.ToString(), p.TradingSymbol, p.EntryPremium, exitPremium, p.LotSize, reason)).ToListAsync(ct);
            await db.Positions.Where(p => p.SourcePositionId == masterId && p.Status == PositionStatus.Open)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PositionStatus.Closed)
                    .SetProperty(p => p.ExitPremium, exitPremium).SetProperty(p => p.ExitTime, exitTime).SetProperty(p => p.ExitReason, reason)
                    .SetProperty(p => p.FinalPnlRupees, p => (exitPremium - p.EntryPremium) * p.LotSize)
                    .SetProperty(p => p.FinalPnlPercent, pnlPercent)
                    .SetProperty(p => p.LastKnownPremium, exitPremium).SetProperty(p => p.LastUpdateTime, exitTime), ct);
            if (closing.Count > 0) _ = Task.Run(() => _notify.ClosedAsync(closing));
        }
        catch (Exception ex) { _log.LogError(ex, "Could not close the copies of position {Master}.", masterId); }
    }

    // ---------------------------------------------------------------- push to each user's own SignalR group
    /// <summary>Called after the master's update is pushed: sends every user's copy (own quantity and P&amp;L) to that user's group only.</summary>
    public async Task FanOutAsync(IHubContext<PositionHub> hub, PositionUpdateDto master, ILogger log)
    {
        try
        {
            if (master.PositionId <= 0) return;
            var kids = await ChildrenOfAsync(master.PositionId);
            foreach (var c in kids)
            {
                var pnl = (master.CurrentPremium - master.EntryPremium) * c.Quantity;
                var dto = master with { PositionId = c.Id, PnlRupees = pnl };
                await hub.Clients.Group(Group(c.UserId)).SendAsync("PositionChanged", dto);
            }
            if (master.Status == "Closed") lock (_lock) _children.Remove(master.PositionId);
        }
        catch (Exception ex) { log.LogError(ex, "Failed to push the users' copies of position {Id}.", master.PositionId); }
    }

    public async Task PushChildAsync(IHubContext<PositionHub> hub, PositionEntity row)
    {
        try
        {
            var dto = new PositionUpdateDto(row.Id, row.Strategy.ToString(), row.Direction, row.Leg?.ToString(), row.TradingSymbol, row.Strike, row.OptionType.ToString(),
                row.Expiry, row.EntryPremium, row.EntryTime, row.LastKnownPremium, row.FinalPnlRupees ?? row.LivePnlRupees, row.FinalPnlPercent ?? row.LivePnlPercent,
                row.Status.ToString(), row.ExitReason, row.StopLossPremium ?? 0m, row.StopLossSpot ?? 0m, false, row.Underlying);
            await hub.Clients.Group(Group(row.UserId ?? 0)).SendAsync("PositionChanged", dto);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Could not push user position {Id}.", row.Id); }
    }

    private void Remember(int masterId, List<Child> kids) { lock (_lock) _children[masterId] = kids; }

    private async Task<List<Child>> ChildrenOfAsync(int masterId)
    {
        lock (_lock) if (_children.TryGetValue(masterId, out var known)) return known.ToList();
        // After a Worker restart the cache is empty: read the still-open copies once.
        await using var db = await _dbf.CreateDbContextAsync();
        var kids = await db.Positions.AsNoTracking()
            .Where(p => p.SourcePositionId == masterId && p.Status == PositionStatus.Open && p.UserId != null)
            .Select(p => new Child(p.Id, p.UserId!.Value, p.LotSize)).ToListAsync();
        Remember(masterId, kids);
        return kids;
    }

    // ---------------------------------------------------------------- a user closes their own copy / the loss limit closes it
    /// <summary>Closes one user's copy at its last premium. Returns false when it is not that user's open position.</summary>
    public async Task<PositionEntity?> CloseChildAsync(int childId, int? onlyUserId, string reason, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var row = await db.Positions.FirstOrDefaultAsync(p => p.Id == childId && p.SourcePositionId != null && p.Status == PositionStatus.Open, ct);
        if (row is null || (onlyUserId is { } u && row.UserId != u)) return null;

        var now = DateTimeOffset.UtcNow;
        var exit = row.LastKnownPremium == 0 ? row.EntryPremium : row.LastKnownPremium;
        row.Status = PositionStatus.Closed; row.ExitPremium = exit; row.ExitTime = now; row.ExitReason = reason;
        row.FinalPnlRupees = (exit - row.EntryPremium) * row.LotSize;
        row.FinalPnlPercent = row.EntryPremium == 0 ? 0 : (double)((exit - row.EntryPremium) / row.EntryPremium) * 100.0;
        row.LastUpdateTime = now;
        await db.SaveChangesAsync(ct);

        lock (_lock)
            if (_children.TryGetValue(row.SourcePositionId!.Value, out var list)) list.RemoveAll(c => c.Id == childId);
        if (row.UserId is { } owner)
            _ = Task.Run(() => _notify.ClosedAsync(new[] { new UserNotifier.Closed(owner, row.Strategy.ToString(), row.TradingSymbol, row.EntryPremium, exit, row.LotSize, reason) }));
        return row;
    }
}
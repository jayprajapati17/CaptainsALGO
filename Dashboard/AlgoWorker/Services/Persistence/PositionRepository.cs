using AlgoData.Data;
using AlgoData.Models;
using Microsoft.EntityFrameworkCore;

namespace AlgoWorker.Services.Persistence;

public sealed class PositionRepository : IPositionRepository
{
    private readonly IDbContextFactory<NiftyBotDbContext> _dbContextFactory;
    private readonly ILogger<PositionRepository> _logger;

    public PositionRepository(IDbContextFactory<NiftyBotDbContext> dbContextFactory, ILogger<PositionRepository> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    public async Task<int> SaveOpenedAsync(PositionEntity position, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            db.Positions.Add(position);
            await db.SaveChangesAsync(ct);
            return position.Id;
        }
        catch (Exception ex)
        {
            // >>> Deliberately non-fatal: a DB write failure should never take
            // down the live trading pipeline or block a Telegram alert. Log
            // and move on -- the position still exists in memory and still
            // gets tracked/alerted normally, it just won't show up on the
            // dashboard until the next successful write.
            _logger.LogError(ex, "Failed to persist newly-opened position ({Symbol}) to the database.", position.TradingSymbol);
            return -1;
        }
    }

    public async Task<int> CountBreakoutTradesOpenedOnAsync(DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var start = AlgoData.Models.MarketTime.StartOfDay(day);
            var end = start.AddDays(1);
            return await db.Positions.AsNoTracking()
                .CountAsync(p => p.SourcePositionId == null && p.Underlying == underlying && p.Strategy == StrategyType.Breakout && p.EntryTime >= start && p.EntryTime < end, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not count today's breakout trades; assuming 0.");
            return 0;
        }
    }

    public async Task<(int Opened, int ConsecutiveLosses)> GetDayStatsAsync(StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var start = AlgoData.Models.MarketTime.StartOfDay(day);
            var end = start.AddDays(1);
            var rows = await db.Positions.AsNoTracking()
                .Where(p => p.SourcePositionId == null && p.Underlying == underlying && p.Strategy == strategy && p.EntryTime >= start && p.EntryTime < end)
                .OrderByDescending(p => p.EntryTime)
                .Select(p => new { p.Status, p.FinalPnlRupees })
                .ToListAsync(ct);

            var losses = 0;
            foreach (var r in rows)
            {
                if (r.Status != PositionStatus.Closed) continue;   // an open one is handled by the "already open" check
                if (r.FinalPnlRupees is < 0) losses++; else break;
            }
            return (rows.Count, losses);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read today's {Strategy} trade stats; assuming none.", strategy);
            return (0, 0);
        }
    }

    public async Task<decimal> GetDayRealizedPnlAsync(StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var start = AlgoData.Models.MarketTime.StartOfDay(day);
            var end = start.AddDays(1);
            var values = await db.Positions.AsNoTracking()
                .Where(p => p.SourcePositionId == null && p.Underlying == underlying && p.Strategy == strategy && p.Status == PositionStatus.Closed && p.ExitTime >= start && p.ExitTime < end)
                .Select(p => p.FinalPnlRupees ?? 0m)
                .ToListAsync(ct);
            return values.Sum();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read today's realised P&L of {Strategy}; assuming 0.", strategy);
            return 0m;
        }
    }

    public Task<(int Opened, int ConsecutiveLosses)> GetReversalDayStatsAsync(DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50) =>
        GetDayStatsAsync(StrategyType.Reversal, day, ct, underlying);

    public async Task UpdateStopLossAsync(int positionId, decimal? stopLossPremium, decimal? stopLossSpot, CancellationToken ct)
    {
        if (positionId < 0) return;

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            await db.Positions
                .Where(p => p.Id == positionId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.StopLossPremium, stopLossPremium)
                    .SetProperty(p => p.StopLossSpot, stopLossSpot), ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update stop-loss for PositionId {Id}.", positionId);
        }
    }

    public async Task UpdateLivePremiumAsync(int positionId, decimal lastKnownPremium, DateTimeOffset lastUpdateTime, CancellationToken ct)
    {
        if (positionId < 0) return; // the initial insert failed -- nothing to update

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var rows = await db.Positions
                .Where(p => p.Id == positionId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.LastKnownPremium, lastKnownPremium)
                    .SetProperty(p => p.LastUpdateTime, lastUpdateTime), ct);

            if (rows == 0)
                _logger.LogWarning("UpdateLivePremiumAsync: no row matched PositionId {Id}.", positionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update live premium for PositionId {Id}.", positionId);
        }
    }

    public async Task CloseAsync(
        int positionId, decimal exitPremium, DateTimeOffset exitTime, string exitReason,
        decimal finalPnlRupees, double finalPnlPercent, CancellationToken ct)
    {
        if (positionId < 0) return;

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var rows = await db.Positions
                .Where(p => p.Id == positionId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.Status, PositionStatus.Closed)
                    .SetProperty(p => p.ExitPremium, exitPremium)
                    .SetProperty(p => p.ExitTime, exitTime)
                    .SetProperty(p => p.ExitReason, exitReason)
                    .SetProperty(p => p.FinalPnlRupees, finalPnlRupees)
                    .SetProperty(p => p.FinalPnlPercent, finalPnlPercent)
                    .SetProperty(p => p.LastKnownPremium, exitPremium)
                    .SetProperty(p => p.LastUpdateTime, exitTime), ct);

            if (rows == 0)
                _logger.LogWarning("CloseAsync: no row matched PositionId {Id}.", positionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark PositionId {Id} as closed.", positionId);
        }
    }

    public async Task<List<PositionEntity>> GetOpenPositionsAsync(IReadOnlyCollection<StrategyType> strategies, string underlying, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var wanted = strategies.ToArray();
            return await db.Positions.AsNoTracking()
                .Where(p => p.SourcePositionId == null && p.Status == PositionStatus.Open && p.Underlying == underlying && wanted.Contains(p.Strategy))
                .OrderBy(p => p.Id)
                .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read the open positions to restore.");
            return new List<PositionEntity>();
        }
    }

    public async Task UpdatePeaksAsync(int positionId, decimal? peakPremium, decimal? peakSpot, CancellationToken ct)
    {
        if (positionId < 0 || (peakPremium is null && peakSpot is null)) return;

        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var row = await db.Positions.FirstOrDefaultAsync(p => p.Id == positionId, ct);
            if (row is null) return;
            if (peakPremium is { } a) row.PeakPremium = a;
            if (peakSpot is { } b) row.PeakSpot = b;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update the peak values of PositionId {Id}.", positionId);
        }
    }

    public async Task<int> CloseOrphanedOpenPositionsAsync(string reason, CancellationToken ct, string underlying = Underlyings.Nifty50, IReadOnlyCollection<StrategyType>? keepOpen = null, Func<PositionEntity, bool>? keepWhen = null)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
            var keep = keepOpen?.ToArray() ?? Array.Empty<StrategyType>();
            var orphans = await db.Positions.Where(p => p.Status == PositionStatus.Open && p.Underlying == underlying && !keep.Contains(p.Strategy)).ToListAsync(ct);
            if (keepWhen is not null) orphans = orphans.Where(p => !keepWhen(p)).ToList();
            if (orphans.Count == 0)
                return 0;

            var now = DateTimeOffset.UtcNow;
            foreach (var p in orphans)
            {
                // Best available outcome: last premium we saw before the process went away.
                p.Status = PositionStatus.Closed;
                p.ExitPremium = p.LastKnownPremium;
                p.ExitTime = now;
                p.ExitReason = reason;
                p.FinalPnlRupees = (p.LastKnownPremium - p.EntryPremium) * p.LotSize;
                p.FinalPnlPercent = p.EntryPremium == 0
                    ? 0
                    : (double)((p.LastKnownPremium - p.EntryPremium) / p.EntryPremium) * 100.0;
                p.LastUpdateTime = now;
            }

            await db.SaveChangesAsync(ct);
            _logger.LogWarning("Closed {Count} orphaned Open position(s) left over from a previous Worker run.", orphans.Count);
            return orphans.Count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close orphaned Open positions at startup.");
            return 0;
        }
    }
}
using AlgoData.Models;

namespace AlgoWorker.Services.Persistence;

/// <summary>
/// >>> NEW (Task 3): persists position lifecycle events to the shared
/// database, alongside (not instead of) the existing Telegram alerts.
/// Implementations use IDbContextFactory (not a directly-injected DbContext)
/// because the callers (DhruvaTracker, VajraTracker) are
/// singletons, and EF Core's DbContext is not safe to hold long-lived inside one.
/// </summary>
public interface IPositionRepository
{
    /// <summary>Inserts a new Open position row. Returns the generated Id (used to update/close it later).</summary>
    Task<int> SaveOpenedAsync(PositionEntity position, CancellationToken ct);

    /// <summary>Updates the live premium snapshot on an open position (called on each periodic P&amp;L update).</summary>
    Task UpdateLivePremiumAsync(int positionId, decimal lastKnownPremium, DateTimeOffset lastUpdateTime, CancellationToken ct);

    /// <summary>How many Breakout positions were opened on the given local day (used for the daily trade cap; survives Worker restarts).</summary>
    Task<int> CountBreakoutTradesOpenedOnAsync(DateOnly day, CancellationToken ct, string underlying = AlgoData.Models.Underlyings.Nifty50);

    /// <summary>For the Reversal strategy's daily risk rules: trades opened on the given local day and the current run of consecutive losing closed trades (most recent first).</summary>
    Task<(int Opened, int ConsecutiveLosses)> GetReversalDayStatsAsync(DateOnly day, CancellationToken ct, string underlying = AlgoData.Models.Underlyings.Nifty50);

    /// <summary>Daily risk rules of any strategy: trades opened on the given local day and the current run of consecutive losing closed trades (most recent first).</summary>
    Task<(int Opened, int ConsecutiveLosses)> GetDayStatsAsync(AlgoData.Models.StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = AlgoData.Models.Underlyings.Nifty50);

    /// <summary>Persists the position's current (trailing) stop-loss. Pass null for the kind that doesn't apply (premium for Reversal, spot for the others).</summary>
    /// <summary>Sum of the final P&amp;L of this strategy's positions that closed on <paramref name="day"/> (0 when none / on error).</summary>
    Task<decimal> GetDayRealizedPnlAsync(AlgoData.Models.StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = AlgoData.Models.Underlyings.Nifty50);

    Task UpdateStopLossAsync(int positionId, decimal? stopLossPremium, decimal? stopLossSpot, CancellationToken ct);

    /// <summary>Open positions of the given strategies (used at startup to restore carried-forward trades).</summary>
    Task<List<PositionEntity>> GetOpenPositionsAsync(IReadOnlyCollection<StrategyType> strategies, string underlying, CancellationToken ct);

    /// <summary>Saves the highest premium / best Nifty level seen since entry (only the non-null values are written).</summary>
    Task UpdatePeaksAsync(int positionId, decimal? peakPremium, decimal? peakSpot, CancellationToken ct);

    /// <summary>Marks a position Closed with its final outcome.</summary>
    Task CloseAsync(
        int positionId,
        decimal exitPremium,
        DateTimeOffset exitTime,
        string exitReason,
        decimal finalPnlRupees,
        double finalPnlPercent,
        CancellationToken ct);

    /// <summary>
    /// Called once at Worker startup. The trackers hold open positions in memory only, so if the
    /// process restarted (crash, redeploy, machine reboot) any rows still marked Open in the DB
    /// are orphans -- nothing is tracking them anymore. Closes them out using their last known
    /// premium so the Dashboard's Live page doesn't show phantom positions forever. Returns how many were closed.
    /// </summary>
    /// <param name="underlying">Only rows of this underlying are touched ("NIFTY50" by default).</param>
    /// <param name="keepOpen">Strategies whose open rows are carried forward and must NOT be closed (they are restored instead).</param>
    /// <param name="keepWhen">Optional: an Open row for which this returns true is also kept open (it is restored, e.g. an intraday trade of today).</param>
    Task<int> CloseOrphanedOpenPositionsAsync(string reason, CancellationToken ct, string underlying = Underlyings.Nifty50, IReadOnlyCollection<StrategyType>? keepOpen = null, Func<PositionEntity, bool>? keepWhen = null);

}
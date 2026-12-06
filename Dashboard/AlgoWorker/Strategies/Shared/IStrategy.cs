using AlgoData.Models;

namespace AlgoWorker.Strategies.Shared;

/// <summary>
/// What the Worker (and the Dashboard command API, the Telegram update timer and the restart logic) need from a strategy.
/// Each strategy owns its candles, indicators, signals, option selection and positions; the Worker only owns the shared
/// Upstox feed and calls every strategy through this contract -- so adding a strategy never means editing the Worker.
/// </summary>
public interface IStrategy
{
    /// <summary>Display name used in logs and messages, e.g. "DHRUVA".</summary>
    string Name { get; }

    /// <summary>The index this strategy trades (Nifty or Bank Nifty): the Worker routes that index's spot ticks to it, and restart logic filters the Positions table by it.</summary>
    IndexTarget Index { get; }

    /// <summary>The <see cref="StrategyType"/> values this strategy stores in the Positions table.</summary>
    IReadOnlyList<StrategyType> Owns { get; }

    /// <summary>True when an open trade is deliberately kept over the night (no end-of-day square-off).</summary>
    bool CarriesOvernight { get; }

    /// <summary>After a Worker restart: should this still-open row be continued (true) or closed as an orphan (false)?</summary>
    bool ShouldRestore(PositionEntity row);

    /// <summary>Puts the still-open rows (already filtered by <see cref="ShouldRestore"/>) back under the strategy's control.</summary>
    Task RestoreAsync(IReadOnlyList<PositionEntity> rows, CancellationToken ct);

    /// <summary>Once per trading day, before the live feed starts: replay history so the indicators / setups are warm. Must be safe to call twice.</summary>
    Task SeedAsync(CancellationToken ct);

    /// <summary>Every tick of this strategy's own index.</summary>
    Task OnSpotTickAsync(MarketTick tick, CancellationToken ct);

    /// <summary>Every tick of any other subscribed instrument (the open option contracts); a strategy ignores keys it does not own.</summary>
    Task OnOptionTickAsync(MarketTick tick, CancellationToken ct);

    /// <summary>Timer hook: send the running-trade Telegram update when it is due.</summary>
    Task SendDueUpdatesAsync(CancellationToken ct);

    /// <summary>The session has ended: close the open candle and square off (or carry forward) open trades.</summary>
    Task CloseForMarketCloseAsync(CancellationToken ct);

    /// <summary>Manual close from the Dashboard. False when this strategy has no open leg with that Id.</summary>
    Task<bool> ForceCloseAsync(int id, CancellationToken ct);

    /// <summary>Currently open legs, for the Dashboard's Live page.</summary>
    IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot();
}

/// <summary>Restart rule shared by the intraday strategies.</summary>
public static class RestoreRule
{
    /// <summary>True for a row opened today (IST) whose contract has not expired and whose force-exit time has not been reached yet.</summary>
    public static bool OpenedTodayBefore(PositionEntity row, string forceExitTime)
    {
        if (!TimeOfDay.TryParse(forceExitTime, out var cutoff)) return false;
        var now = MarketTime.Now;
        return MarketTime.DateOf(row.EntryTime) == DateOnly.FromDateTime(now.DateTime)
            && row.Expiry >= DateOnly.FromDateTime(now.DateTime)
            && TimeOnly.FromDateTime(now.DateTime) < cutoff;
    }
}

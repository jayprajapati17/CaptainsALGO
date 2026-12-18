using AlgoData.Models;
using AlgoWorker.Services.Persistence;

namespace AlgoWorker.Services.MultiUser;

/// <summary>
/// Wraps the normal position repository. Everything a strategy does to its position is passed on unchanged, and then repeated for the
/// users' copies by <see cref="UserTradeMirror"/>. The strategies do not know about any of this.
/// </summary>
public sealed class MirroringPositionRepository : IPositionRepository
{
    private readonly PositionRepository _inner;
    private readonly UserTradeMirror _mirror;

    public MirroringPositionRepository(PositionRepository inner, UserTradeMirror mirror) { _inner = inner; _mirror = mirror; }

    public async Task<int> SaveOpenedAsync(PositionEntity position, CancellationToken ct)
    {
        var id = await _inner.SaveOpenedAsync(position, ct);
        if (id > 0 && position.SourcePositionId is null) await _mirror.OnOpenedAsync(id, position, ct);
        return id;
    }

    public async Task UpdateLivePremiumAsync(int positionId, decimal lastKnownPremium, DateTimeOffset lastUpdateTime, CancellationToken ct)
    {
        await _inner.UpdateLivePremiumAsync(positionId, lastKnownPremium, lastUpdateTime, ct);
        await _mirror.OnPremiumAsync(positionId, lastKnownPremium, lastUpdateTime, ct);
    }

    public async Task UpdateStopLossAsync(int positionId, decimal? stopLossPremium, decimal? stopLossSpot, CancellationToken ct)
    {
        await _inner.UpdateStopLossAsync(positionId, stopLossPremium, stopLossSpot, ct);
        await _mirror.OnStopLossAsync(positionId, stopLossPremium, stopLossSpot, ct);
    }

    public async Task CloseAsync(int positionId, decimal exitPremium, DateTimeOffset exitTime, string exitReason, decimal finalPnlRupees, double finalPnlPercent, CancellationToken ct)
    {
        await _inner.CloseAsync(positionId, exitPremium, exitTime, exitReason, finalPnlRupees, finalPnlPercent, ct);
        await _mirror.OnClosedAsync(positionId, exitPremium, exitTime, exitReason, finalPnlPercent, ct);
    }

    // ---- everything else is unchanged ----
    public Task UpdatePeaksAsync(int positionId, decimal? peakPremium, decimal? peakSpot, CancellationToken ct) => _inner.UpdatePeaksAsync(positionId, peakPremium, peakSpot, ct);
    public Task<int> CountBreakoutTradesOpenedOnAsync(DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50) => _inner.CountBreakoutTradesOpenedOnAsync(day, ct, underlying);
    public Task<(int Opened, int ConsecutiveLosses)> GetReversalDayStatsAsync(DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50) => _inner.GetReversalDayStatsAsync(day, ct, underlying);
    public Task<(int Opened, int ConsecutiveLosses)> GetDayStatsAsync(StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50) => _inner.GetDayStatsAsync(strategy, day, ct, underlying);
    public Task<decimal> GetDayRealizedPnlAsync(StrategyType strategy, DateOnly day, CancellationToken ct, string underlying = Underlyings.Nifty50) => _inner.GetDayRealizedPnlAsync(strategy, day, ct, underlying);
    public Task<List<PositionEntity>> GetOpenPositionsAsync(IReadOnlyCollection<StrategyType> strategies, string underlying, CancellationToken ct) => _inner.GetOpenPositionsAsync(strategies, underlying, ct);
    public Task<int> CloseOrphanedOpenPositionsAsync(string reason, CancellationToken ct, string underlying = Underlyings.Nifty50, IReadOnlyCollection<StrategyType>? keepOpen = null, Func<PositionEntity, bool>? keepWhen = null) =>
        _inner.CloseOrphanedOpenPositionsAsync(reason, ct, underlying, keepOpen, keepWhen);
}
using AlgoData.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Sudarshan;

/// <summary>SUDARSHAN = Liquidity Sweep (CE) on the shared Nifty 5-min candle stream (bullish only, intraday only).</summary>
public sealed class SudarshanStrategy : IStrategy
{
    private readonly SudarshanSignalEngine _engine;
    private readonly SudarshanTracker _tracker;
    private readonly FiveMinCandleAggregatorService _candles;
    private readonly FiveMinHistoricalSeederService _seeder;
    private readonly SudarshanOptions _options;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly ILogger<SudarshanStrategy> _logger;

    public SudarshanStrategy(SudarshanSignalEngine engine, SudarshanTracker tracker, FiveMinCandleAggregatorService candles,
        FiveMinHistoricalSeederService seeder, IOptions<SudarshanOptions> options, IndexProfile profile, StrategyBrand brand, ILogger<SudarshanStrategy> logger)
    {
        _engine = engine; _tracker = tracker; _candles = candles; _seeder = seeder; _options = options.Value; _profile = profile; _brand = brand; _logger = logger;

        _candles.CandleClosed += OnCandleClosed;
        _seeder.SeedingChanged += seeding => _engine.IsSeeding = seeding;   // history replay must never trade
        _engine.ReversalConfirmed += signal => _ = SafeAsync(ct => _tracker.OnReversalConfirmedAsync(signal, ct), "OnReversalConfirmedAsync");
    }

    public string Name => _brand.Name;
    public IndexTarget Index => _profile.Target;
    public IReadOnlyList<StrategyType> Owns { get; } = new[] { StrategyType.Reversal };
    public bool CarriesOvernight => false;

    // Intraday only: a trade of today continues after a mid-session restart; anything older is closed as an orphan.
    public bool ShouldRestore(PositionEntity row) => RestoreRule.OpenedTodayBefore(row, _profile.ForceExitTime);

    public async Task RestoreAsync(IReadOnlyList<PositionEntity> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            try { await _tracker.RestoreAsync(row, ct); }
            catch (Exception ex) { _logger.LogError(ex, "Could not restore the open SUDARSHAN position {Id} after the restart.", row.Id); }
        }
    }

    public Task SeedAsync(CancellationToken ct) => _seeder.SeedForTodayAsync(ct);   // shared with the other 5-min strategy; runs once per day

    // the stop-loss and the EMA 21 target are Nifty spot levels
    public Task OnSpotTickAsync(MarketTick tick, CancellationToken ct) => _tracker.OnSpotTick(tick.LastTradedPrice, ct);

    public Task OnOptionTickAsync(MarketTick tick, CancellationToken ct) => _tracker.OnOptionTick(tick, ct);

    public Task SendDueUpdatesAsync(CancellationToken ct) => _tracker.SendDueUpdatesAsync(ct);

    public Task CloseForMarketCloseAsync(CancellationToken ct) => _tracker.CloseForMarketCloseAsync(ct);

    public Task<bool> ForceCloseAsync(int id, CancellationToken ct) => _tracker.ForceCloseAsync(id, ct);

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() => _tracker.GetOpenPositionsSnapshot();

    private async void OnCandleClosed(Candle candle)
    {
        try
        {
            _engine.OnCandleClosed(candle);
            if (_engine.IsSeeding) return;   // history replay must never touch an open (restored) trade: a previous day's 15:15 candle would force-exit it
            await _tracker.OnCandleClosedAsync(candle.OpenTime, candle.Close, _engine.EmaShort, _engine.EmaLong, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling closed 5-min candle at {Time}", candle.OpenTime);
        }
    }

    private async Task SafeAsync(Func<CancellationToken, Task> action, string name)
    {
        try { await action(CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Error in {Operation}", name); }
    }
}
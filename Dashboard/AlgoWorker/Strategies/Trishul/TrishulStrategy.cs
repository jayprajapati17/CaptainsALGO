using AlgoData.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trishul;

/// <summary>TRISHUL = EMA 9 + MACD + RSI on the shared 5-min candle stream of an index (CE / PE, intraday only).</summary>
public sealed class TrishulStrategy : IStrategy
{
    private readonly TrishulSignalEngine _engine;
    private readonly TrishulTracker _tracker;
    private readonly FiveMinCandleAggregatorService _candles;
    private readonly FiveMinHistoricalSeederService _seeder;
    private readonly TrishulOptions _options;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly ILogger<TrishulStrategy> _logger;

    public TrishulStrategy(TrishulSignalEngine engine, TrishulTracker tracker, FiveMinCandleAggregatorService candles,
        FiveMinHistoricalSeederService seeder, IOptions<TrishulOptions> options, IndexProfile profile, StrategyBrand brand, ILogger<TrishulStrategy> logger)
    {
        _engine = engine; _tracker = tracker; _candles = candles; _seeder = seeder; _options = options.Value; _profile = profile; _brand = brand; _logger = logger;
        _candles.CandleClosed += OnCandleClosed;
        _seeder.SeedingChanged += seeding => _engine.IsSeeding = seeding;   // history replay warms the indicators but never trades
    }

    public string Name => _brand.Name;
    public IndexTarget Index => _profile.Target;
    public IReadOnlyList<StrategyType> Owns { get; } = new[] { StrategyType.MacdRsi };
    public bool CarriesOvernight => false;

    public bool ShouldRestore(PositionEntity row) => RestoreRule.OpenedTodayBefore(row, _profile.ForceExitTime);

    public async Task RestoreAsync(IReadOnlyList<PositionEntity> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            try { await _tracker.RestoreAsync(row, ct); }
            catch (Exception ex) { _logger.LogError(ex, "Could not restore the open {Brand} position {Id} after the restart.", _brand.Name, row.Id); }
        }
    }

    public Task SeedAsync(CancellationToken ct) => _seeder.SeedForTodayAsync(ct);   // shared 5-min replay, runs once per day

    public Task OnSpotTickAsync(MarketTick tick, CancellationToken ct) => Task.CompletedTask;   // works on closed candles and option ticks only
    public Task OnOptionTickAsync(MarketTick tick, CancellationToken ct) => _tracker.OnOptionTick(tick, ct);
    public Task SendDueUpdatesAsync(CancellationToken ct) => _tracker.SendDueUpdatesAsync(ct);
    public Task CloseForMarketCloseAsync(CancellationToken ct) => _tracker.CloseForMarketCloseAsync(ct);
    public Task<bool> ForceCloseAsync(int id, CancellationToken ct) => _tracker.ForceCloseAsync(id, ct);
    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() => _tracker.GetOpenPositionsSnapshot();

    private async void OnCandleClosed(Candle candle)
    {
        try
        {
            var result = _engine.OnCandleClosed(candle);   // indicators are updated even when disabled, so they stay warm
            if (_engine.IsSeeding) return;   // history replay must never touch an open (restored) trade: a previous day's 15:15 candle would force-exit it
            if (!_options.Enabled) result = default;
            await _tracker.OnCandleClosedAsync(candle, result, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling closed 5-min candle at {Time}", candle.OpenTime);
        }
    }
}
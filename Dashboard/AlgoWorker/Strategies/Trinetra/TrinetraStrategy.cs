using AlgoData.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// TRINETRA = 3-timeframe liquidity sweep on Nifty. It listens to the shared live 5-minute candle stream but builds its own 15M / 1H candles and keeps its own
/// 20-day history (see <see cref="TrinetraSeeder"/>). Positions are carried overnight.
/// </summary>
public sealed class TrinetraStrategy : IStrategy
{
    private readonly TrinetraEngine _engine;
    private readonly TrinetraTracker _tracker;
    private readonly TrinetraSeeder _seeder;
    private readonly TelegramAlertService _telegram;
    private readonly TrinetraOptions _options;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly ILogger<TrinetraStrategy> _logger;
    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private volatile bool _live;
    private volatile bool _sharedReplay;
    private DateOnly _seededDay;

    public TrinetraStrategy(TrinetraEngine engine, TrinetraTracker tracker, TrinetraSeeder seeder, FiveMinCandleAggregatorService candles,
        FiveMinHistoricalSeederService sharedSeeder, TelegramAlertService telegram, IOptions<TrinetraOptions> options,
        IndexProfile profile, StrategyBrand brand, ILogger<TrinetraStrategy> logger)
    {
        _engine = engine; _tracker = tracker; _seeder = seeder; _telegram = telegram; _options = options.Value; _profile = profile; _brand = brand; _logger = logger;
        candles.CandleClosed += OnCandleClosed;
        sharedSeeder.SeedingChanged += seeding => _sharedReplay = seeding;   // the shared 2-day replay is not our history: ignore it
        _engine.Notify += msg => { _ = _telegram.SendStatusAsync(msg, CancellationToken.None); };
    }

    public string Name => _brand.Name;
    public IndexTarget Index => _profile.Target;
    public IReadOnlyList<StrategyType> Owns { get; } = new[] { StrategyType.Sweep3Tf };
    public bool CarriesOvernight => true;

    /// <summary>A carried row is continued as long as its option has not expired.</summary>
    public bool ShouldRestore(PositionEntity row) => row.Expiry >= MarketTime.Today;

    public async Task RestoreAsync(IReadOnlyList<PositionEntity> rows, CancellationToken ct)
    {
        try { await _tracker.RestoreAsync(rows, ct); }
        catch (Exception ex) { _logger.LogError(ex, "Could not restore the open {Brand} position(s) after the restart.", _brand.Name); }
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        await _seedGate.WaitAsync(ct);
        try
        {
            var today = MarketTime.Today;
            if (_seededDay == today) return;
            _seededDay = today;   // a failed replay is not retried in a loop
            _live = false;
            try { await _seeder.SeedAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "{Brand}: history seeding failed -- the setup state is built from live candles only.", _brand.Name);
                await _telegram.SendWarningAsync($"{_brand.Name}: could not load the 20-day history; it will build its state from live candles (days to warm up).", ct);
            }
            finally { _live = true; }
        }
        finally { _seedGate.Release(); }
    }

    public async Task OnSpotTickAsync(MarketTick tick, CancellationToken ct)
    {
        if (!_live) return;
        await _tracker.OnSpotTickAsync(tick.LastTradedPrice, ct);
        var trade = _engine.OnSpotTick(tick.LastTradedPrice, tick.Timestamp);
        if (trade is not null) await _tracker.OnTradeAsync(trade, ct);
    }

    public Task OnOptionTickAsync(MarketTick tick, CancellationToken ct) => _tracker.OnOptionTick(tick, ct);
    public Task SendDueUpdatesAsync(CancellationToken ct) => _tracker.SendDueUpdatesAsync(ct);
    public Task CloseForMarketCloseAsync(CancellationToken ct) => _tracker.CloseForMarketCloseAsync(ct);
    public Task<bool> ForceCloseAsync(int id, CancellationToken ct) => _tracker.ForceCloseAsync(id, ct);
    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() => _tracker.GetOpenPositionsSnapshot();

    private async void OnCandleClosed(Candle candle)
    {
        try
        {
            if (!_live || _sharedReplay) return;
            var result = _engine.OnCandleClosed(candle);   // always evaluated, so the state stays warm and fully logged even when switched off
            if (!_options.Enabled) return;
            await _tracker.OnCandleClosedAsync(candle, result, CancellationToken.None);
            if (result.Trade is not null) await _tracker.OnTradeAsync(result.Trade, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling closed 5-min candle at {Time}", candle.OpenTime);
        }
    }
}
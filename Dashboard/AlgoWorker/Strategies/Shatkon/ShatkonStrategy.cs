using AlgoData.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Shatkon;

/// <summary>
/// SHATKON = EMA 9 + Fibonacci daily pivots on the Nifty 5-min chart. Listens to the shared live 5-minute candle stream, keeps its own few days of history
/// (see <see cref="ShatkonSeeder"/>). Intraday only: positions are closed at the force-exit time.
/// </summary>
public sealed class ShatkonStrategy : IStrategy
{
    private readonly ShatkonEngine _engine;
    private readonly ShatkonTracker _tracker;
    private readonly ShatkonSeeder _seeder;
    private readonly TelegramAlertService _telegram;
    private readonly ShatkonOptions _options;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly ILogger<ShatkonStrategy> _logger;
    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private volatile bool _live;
    private volatile bool _sharedReplay;
    private DateOnly _seededDay;

    public ShatkonStrategy(ShatkonEngine engine, ShatkonTracker tracker, ShatkonSeeder seeder, FiveMinCandleAggregatorService candles,
        FiveMinHistoricalSeederService sharedSeeder, TelegramAlertService telegram, IOptions<ShatkonOptions> options,
        IndexProfile profile, StrategyBrand brand, ILogger<ShatkonStrategy> logger)
    {
        _engine = engine; _tracker = tracker; _seeder = seeder; _telegram = telegram; _options = options.Value; _profile = profile; _brand = brand; _logger = logger;
        candles.CandleClosed += OnCandleClosed;
        sharedSeeder.SeedingChanged += seeding => _sharedReplay = seeding;   // the shared 2-day replay is not our history: ignore it
        _engine.Notify += msg => { _ = _telegram.SendStatusAsync(msg, CancellationToken.None); };
    }

    public string Name => _brand.Name;
    public IndexTarget Index => _profile.Target;
    public IReadOnlyList<StrategyType> Owns { get; } = new[] { StrategyType.FibPivot };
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
                _logger.LogError(ex, "{Brand}: history seeding failed -- pivots and EMA 9 are built from live candles only.", _brand.Name);
                await _telegram.SendWarningAsync($"{_brand.Name}: could not load the history; pivots will be missing today.", ct);
            }
            finally { _live = true; }
        }
        finally { _seedGate.Release(); }
    }

    public async Task OnSpotTickAsync(MarketTick tick, CancellationToken ct)
    {
        if (!_live) return;
        await _tracker.OnSpotTickAsync(tick.LastTradedPrice, ct);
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
            await _tracker.OnCandleClosedAsync(candle, CancellationToken.None);
            if (result.Entry is not null) await _tracker.OnSignalAsync(result.Entry, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling closed 5-min candle at {Time}", candle.OpenTime);
        }
    }
}

using AlgoData.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Dhruva;

/// <summary>
/// DHRUVA = EMA 21/50 crossover on Nifty 15-min candles. Owns its candle stream, indicators, signal engine and position tracker and
/// wires them together: closed candle -> indicators -> (exit checks first, so a freed slot can take a new signal on the same
/// candle) -> signal engine -> tracker. Each confirmed signal opens a current-week ITM leg and a next-week ATM leg.
/// </summary>
public sealed class DhruvaStrategy : IStrategy
{
    private readonly DhruvaSeeder _seeder;
    private readonly DhruvaCandleAggregator _aggregator;
    private readonly DhruvaIndicatorEngine _indicators;
    private readonly DhruvaSignalEngine _signals;
    private readonly DhruvaTracker _tracker;
    private readonly TelegramAlertService _telegram;
    private readonly DhruvaOptions _options;
    private readonly GlobalOptions _global;
    private readonly ILogger<DhruvaStrategy> _logger;
    private DateOnly _seededDay;

    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private string Label => _brand.Title;

    public DhruvaStrategy(DhruvaSeeder seeder, DhruvaCandleAggregator aggregator, DhruvaIndicatorEngine indicators, DhruvaSignalEngine signals,
        DhruvaTracker tracker, TelegramAlertService telegram, IOptions<DhruvaOptions> options, IOptions<GlobalOptions> global, IndexProfile profile, StrategyBrand brand, ILogger<DhruvaStrategy> logger)
    {
        _seeder = seeder; _aggregator = aggregator; _indicators = indicators; _signals = signals; _tracker = tracker;
        _telegram = telegram; _options = options.Value; _global = global.Value; _profile = profile; _brand = brand; _logger = logger;

        _aggregator.CandleClosed += OnCandleClosed;
        _signals.SignalConfirmed += s => _ = SafeAsync(ct => _tracker.OnSignalConfirmedAsync(s, ct), "OnSignalConfirmed");
        _signals.CrossoverDetected += c => _ = SafeAsync(ct => _telegram.SendCrossoverAlertAsync(Label, c.Bullish,
            c.Bullish ? "EMA 21 crossed above EMA 50" : "EMA 21 crossed below EMA 50", _profile.Name, c.High, c.Low, c.Close, c.Time,
            $"Waiting for the next candle to close {(c.Bullish ? $"above the signal candle's high {c.High:N2}" : $"below the signal candle's low {c.Low:N2}")} to confirm.", ct), "CrossoverAlert");
        _signals.PullbackStarted += p => _ = SafeAsync(ct => _telegram.SendPullbackStartedAsync(Label, p.Bullish, p.ReferenceHigh, p.ReferenceLow, p.Reason, ct), "PullbackStartedAlert");
        _signals.PullbackCancelled += p => _ = SafeAsync(ct => _telegram.SendPullbackCancelledAsync(Label, p.Bullish, p.Reason, ct), "PullbackCancelledAlert");
        _signals.CrossoverNotConfirmed += c => _ = SafeAsync(ct => _telegram.SendCrossoverNotConfirmedAsync(Label, c.Bullish, c.NextClose, c.SignalLevel, ct), "CrossoverNotConfirmedAlert");
    }

    public string Name => _brand.Name;
    public IndexTarget Index => _profile.Target;
    public IReadOnlyList<StrategyType> Owns { get; } = new[] { StrategyType.Ema };
    public bool CarriesOvernight => _options.CarryForwardEnabled;

    // With carry-forward every open leg continues; without it, only a leg of today (after a mid-session restart).
    public bool ShouldRestore(PositionEntity row) => _options.CarryForwardEnabled || RestoreRule.OpenedTodayBefore(row, _global.SessionEndTime);

    public async Task RestoreAsync(IReadOnlyList<PositionEntity> rows, CancellationToken ct)
    {
        if (rows.Count > 0) await _tracker.RestoreOpenPositionsAsync(rows, ct);
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        var today = MarketTime.Today;
        if (_seededDay == today) return;

        // history replay only warms the indicators and the setup state: nothing is alerted or traded
        _signals.IsSeeding = true;
        try { await _seeder.SeedAsync(ct); }
        finally { _signals.IsSeeding = false; }
        _seededDay = today;
    }

    public Task OnSpotTickAsync(MarketTick tick, CancellationToken ct)
    {
        _aggregator.OnTick(tick);
        _signals.OnSpotTick(tick.LastTradedPrice);   // fallback entry: price breaking the previous completed candle's high / low
        return _tracker.OnSpotTick(tick.LastTradedPrice, ct);   // initial stop-loss = signal candle low / high
    }

    public Task OnOptionTickAsync(MarketTick tick, CancellationToken ct) => _tracker.OnOptionTick(tick, ct);

    public Task SendDueUpdatesAsync(CancellationToken ct) => _tracker.SendDueUpdatesAsync(ct);

    public async Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        _aggregator.ForceCloseCurrentCandle();
        await _tracker.CloseAllForMarketCloseAsync(ct);
        _seededDay = default;
    }

    public Task<bool> ForceCloseAsync(int id, CancellationToken ct) => _tracker.ForceCloseAsync(id, ct);

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() => _tracker.GetOpenPositionsSnapshot();

    // Async void is deliberate: it is an event handler with its own try/catch, and the exit check must be AWAITED before the signal
    // engine may open a new position on the same candle (only one trade at a time: an opposite signal must find the slot free).
    private async void OnCandleClosed(Candle candle)
    {
        try
        {
            var snapshot = _indicators.OnCandleClosed(candle);
            var isExpiryDay = MarketTime.DayOfWeekOf(candle.OpenTime) == DayOfWeek.Tuesday;
            // history replay only warms the indicators: it must never exit a restored trade on a previous day's candle
            if (!_signals.IsSeeding)
                await _tracker.OnCandleClosedAsync(_indicators, snapshot, isExpiryDay, CancellationToken.None);
            _signals.OnIndicatorSnapshot(_indicators, snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling closed candle at {Time}", candle.OpenTime);
        }
    }

    private async Task SafeAsync(Func<CancellationToken, Task> action, string name)
    {
        try { await action(CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Error in {Operation}", name); }
    }
}
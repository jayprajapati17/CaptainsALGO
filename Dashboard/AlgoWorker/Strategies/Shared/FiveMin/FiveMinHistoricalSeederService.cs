using AlgoWorker.Configuration;
using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Shared.FiveMin;

/// <summary>
/// Startup replay of 5-min Nifty candles (previous trading days + today so far) into the 5-min stream, which feeds
/// BOTH the ORB engine (so a mid-day restart sees the real 09:15 opening range instead of treating the first live
/// candle as the range) and the Reversal engine (EMA21/50 warm-up, previous-day low, today's low).
/// <see cref="SeedingChanged"/> tells both strategies to switch their engines to "seeding" while the replay runs, so nothing
/// trades on historical candles. VAJRA and SUDARSHAN both call <see cref="SeedForTodayAsync"/>; the replay runs once per day.
/// </summary>
public sealed class FiveMinHistoricalSeederService
{
    private readonly UpstoxRestClient _restClient;
    private readonly FiveMinCandleAggregatorService _aggregator;
    private readonly SudarshanOptions _strategy;
    private readonly UpstoxOptions _upstox;
    private readonly TelegramAlertService _telegram;
    private readonly ILogger<FiveMinHistoricalSeederService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateOnly _seededDay;

    /// <summary>Raised with true before the replay starts and false when it is over (also when it fails).</summary>
    public event Action<bool>? SeedingChanged;

    public FiveMinHistoricalSeederService(
        UpstoxRestClient restClient,
        FiveMinCandleAggregatorService aggregator,
        IOptions<SudarshanOptions> strategy,
        IOptions<UpstoxOptions> upstox,
        TelegramAlertService telegram,
        ILogger<FiveMinHistoricalSeederService> logger)
    {
        _restClient = restClient;
        _aggregator = aggregator;
        _strategy = strategy.Value;
        _upstox = upstox.Value;
        _telegram = telegram;
        _logger = logger;
    }

    /// <summary>Replays the 5-min history once per trading day; a second call (from the other strategy) returns at once. A failure is reported once and the strategies build their state from live candles.</summary>
    public async Task SeedForTodayAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = AlgoData.Models.MarketTime.Today;
            if (_seededDay == today) return;
            _seededDay = today;   // set first: a failed replay is not retried in a loop

            SeedingChanged?.Invoke(true);
            try { await SeedAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "5-min seeding failed -- ORB / Liquidity sweep will build their state from live candles instead.");
                await _telegram.SendWarningAsync("Could not seed 5-min history -- VAJRA (ORB) and SUDARSHAN (Liquidity sweep) will build their state live (SUDARSHAN needs ~1 hour of live candles before it can trade).", ct);
            }
            finally { SeedingChanged?.Invoke(false); }
        }
        finally { _gate.Release(); }
    }

    /// <summary>The session is over: the next trading day replays again.</summary>
    public void ResetDay() => _seededDay = default;

    public async Task SeedAsync(CancellationToken ct)
    {
        var daysToKeep = Math.Max(1, _strategy.SeedLookbackTradingDays);
        var yesterday = AlgoData.Models.MarketTime.Today.AddDays(-1);
        var from = yesterday.AddDays(-10);

        var fetched = await _restClient.GetHistoricalCandles5MinAsync(_upstox.NiftyInstrumentKey, from, yesterday, ct);
        var recentDates = fetched
            .Select(c => AlgoData.Models.MarketTime.DateOf(c.OpenTime))
            .Distinct().OrderByDescending(d => d).Take(daysToKeep).ToHashSet();
        var history = fetched.Where(c => recentDates.Contains(AlgoData.Models.MarketTime.DateOf(c.OpenTime))).ToList();

        List<Candle> today;
        try
        {
            // Only fully elapsed candles -- the in-progress one will arrive live.
            today = (await _restClient.GetIntraday5MinCandlesAsync(_upstox.NiftyInstrumentKey, ct))
                .Where(c => c.OpenTime.AddMinutes(5) <= DateTimeOffset.UtcNow)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch today's 5-min candles (normal right at market open). Continuing with history only.");
            today = new List<Candle>();
        }

        var all = history.Concat(today).OrderBy(c => c.OpenTime).ToList();
        foreach (var candle in all)
            _aggregator.SeedClosedCandle(candle);

        _logger.LogInformation("5-min seeding complete -- {Count} candles replayed ({Days} previous day(s) + {Today} today).",
            all.Count, recentDates.Count, today.Count);
    }
}

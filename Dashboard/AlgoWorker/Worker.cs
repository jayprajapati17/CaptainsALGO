using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker;

/// <summary>
/// Owns only what every strategy shares: the market-hours loop, the Upstox WebSocket, the 5-min candle stream and the live-spot
/// broadcast. Everything strategy-specific (candles, indicators, signals, option selection, positions, alerts) lives in the
/// strategy classes under /Strategies; the Worker calls each of them through <see cref="IStrategy"/>.
/// </summary>
public sealed class Worker : BackgroundService
{
    private readonly UpstoxWebSocketClient _webSocketClient;
    private readonly MarketHoursService _marketHours;
    private readonly TelegramAlertService _telegram;
    private readonly UpstoxOptions _upstoxOptions;
    private readonly IReadOnlyList<IStrategy> _strategies;
    private readonly FiveMinCandleAggregatorService _fiveMinCandles;   // shared by VAJRA and SUDARSHAN; fed from the Nifty ticks here
    private readonly FiveMinHistoricalSeederService _fiveMinSeeder;
    private readonly IHubContext<PositionHub> _hub;
    private readonly ILogger<Worker> _logger;

    private DateTimeOffset _lastSpotBroadcast = DateTimeOffset.MinValue;
    private bool _seededToday;
    private bool _tokenWarningSentToday;
    private DateOnly _lastSeededDate;

    public Worker(
        UpstoxWebSocketClient webSocketClient,
        MarketHoursService marketHours,
        TelegramAlertService telegram,
        IEnumerable<IStrategy> strategies,
        FiveMinCandleAggregatorService fiveMinCandles,
        FiveMinHistoricalSeederService fiveMinSeeder,
        IHubContext<PositionHub> hub,
        IOptions<UpstoxOptions> upstoxOptions,
        ILogger<Worker> logger)
    {
        _webSocketClient = webSocketClient;
        _marketHours = marketHours;
        _telegram = telegram;
        _strategies = strategies.ToList();
        _fiveMinCandles = fiveMinCandles;
        _fiveMinSeeder = fiveMinSeeder;
        _hub = hub;
        _upstoxOptions = upstoxOptions.Value;
        _logger = logger;

        _webSocketClient.TickReceived += OnTickReceived;
        _webSocketClient.Connected += () => _logger.LogInformation("WebSocket connected event fired.");
        _webSocketClient.Disconnected += ex => _logger.LogWarning("WebSocket disconnected: {Message}", ex?.Message);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Bot starting up with {Strategies}.", string.Join(", ", _strategies.Select(s => s.Name)));
        await _telegram.SendStatusAsync("Bot starting up.", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOneCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (UnauthorizedTokenException)
            {
                await HandleTokenExpiredAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in main loop -- will retry shortly.");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }

        _logger.LogInformation("Bot stopping.");
    }

    /// <summary>One pass: check market hours (cheap local check first, then the live Exchange Status API), and either idle or run the live feed.</summary>
    private async Task RunOneCycleAsync(CancellationToken ct)
    {
        if (!_marketHours.IsWithinConfiguredWindow(DateTimeOffset.UtcNow))
        {
            await IdleUntilNextWindowAsync(ct);
            return;
        }

        if (!await _marketHours.IsMarketOpenAsync(ct))
        {
            _logger.LogInformation("Within configured time window but Upstox reports market not open (holiday?). Idling 5 min.");
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            return;
        }

        await EnsureSeededForTodayAsync(ct);

        _logger.LogInformation("Market is open -- starting live WebSocket feed.");
        await _telegram.SendStatusAsync("Market open. Live tracking started.", ct);

        // RunAsync only returns when `ct` is cancelled or after exhausting retries; if we get here mid-day the outer loop
        // re-evaluates market hours and reconnects on the next pass. Option contracts are subscribed by the strategies when a trade opens.
        await _webSocketClient.RunAsync(new[] { _upstoxOptions.NiftyInstrumentKey }, ct);
    }

    private async Task EnsureSeededForTodayAsync(CancellationToken ct)
    {
        var today = AlgoData.Models.MarketTime.Today;
        if (_seededToday && _lastSeededDate == today) return;

        foreach (var strategy in _strategies)
            await strategy.SeedAsync(ct);

        _seededToday = true;
        _lastSeededDate = today;
        _tokenWarningSentToday = false;
    }

    private async Task IdleUntilNextWindowAsync(CancellationToken ct)
    {
        // The session just ended: close the last candles and square off (or carry forward) open trades before idling.
        if (_seededToday)
        {
            _fiveMinCandles.ForceCloseCurrentCandle();
            foreach (var strategy in _strategies)
                await Safe(() => strategy.CloseForMarketCloseAsync(ct), strategy.Name);
            _fiveMinSeeder.ResetDay();
            _seededToday = false;
            await _telegram.SendStatusAsync("Market closed for the day. Bot going idle until next session.", ct);
        }

        await Task.Delay(TimeSpan.FromMinutes(1), ct);
    }

    /// <summary>Pushes the live Nifty spot to the Dashboard header (throttled to ~1/sec). Never interrupts tick handling.</summary>
    private async Task BroadcastSpotAsync(decimal price)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastSpotBroadcast < TimeSpan.FromSeconds(1)) return;
        _lastSpotBroadcast = now;
        await PositionBroadcast.PublishSpotAsync(_hub, price, now, underlying: null, _logger);
    }

    // async void: top-level event handler with its own try/catch; the strategies' per-tick stop-loss checks may need to exit at once.
    private async void OnTickReceived(MarketTick tick)
    {
        try
        {
            var isSpot = tick.InstrumentKey == _upstoxOptions.NiftyInstrumentKey;
            if (isSpot) _fiveMinCandles.OnTick(tick);

            foreach (var strategy in _strategies)
            {
                try
                {
                    if (isSpot) await strategy.OnSpotTickAsync(tick, CancellationToken.None);
                    else await strategy.OnOptionTickAsync(tick, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{Strategy}: error handling tick for {Instrument}", strategy.Name, tick.InstrumentKey);
                }
            }

            if (isSpot) await BroadcastSpotAsync(tick.LastTradedPrice);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling tick for {Instrument}", tick.InstrumentKey);
        }
    }

    private async Task HandleTokenExpiredAsync(CancellationToken ct)
    {
        if (!_tokenWarningSentToday)
        {
            await _telegram.SendWarningAsync(
                "Upstox access token expired/rejected (401). Please generate a new token and update it in appsettings.json " +
                "(or your configured secret store) -- the bot will pick it up automatically without a restart.", ct);
            _tokenWarningSentToday = true;
        }

        _logger.LogWarning("Waiting for a fresh Upstox access token to be configured...");
        await Task.Delay(TimeSpan.FromMinutes(2), ct);
    }

    private async Task Safe(Func<Task> action, string name)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "{Strategy}: error at market close", name); }
    }
}

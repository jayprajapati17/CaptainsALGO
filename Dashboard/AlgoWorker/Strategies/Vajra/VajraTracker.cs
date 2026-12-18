using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Models;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Vajra;

/// <summary>
/// Virtual position lifecycle for the Opening Range Breakout (ORB) strategy (Nifty).
/// Deliberately simple compared to DhruvaTracker (the EMA strategy's
/// tracker): one leg only (current-week ATM), and the ONLY exit rule is a
/// hard intraday cutoff time (design doc addendum: "same din 3:15-3:20 PM tak
/// force-exit, kal carry nahi karni") -- no ADX/technical exit logic here.
/// </summary>
public sealed class VajraTracker
{
    private readonly OptionInstrumentResolver _instrumentResolver;
    private readonly UpstoxRestClient _restClient;
    private readonly UpstoxWebSocketClient _webSocketClient;
    private readonly TelegramAlertService _telegram;
    private readonly VajraOptions _options;
    private readonly GlobalOptions _global;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly IPositionRepository _positionRepository;
    private readonly ISignalLogRepository _signalLogRepository;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger<VajraTracker> _logger;

    private VajraPosition? _active;

    // Daily trade cap (BreakoutMaxTradesPerDay). Loaded from the DB on the first signal of a day so a Worker restart doesn't reset it.
    private DateOnly _tradeCountDay;
    private int _tradesOpenedToday;

    public VajraTracker(
        OptionInstrumentResolver instrumentResolver,
        UpstoxRestClient restClient,
        UpstoxWebSocketClient webSocketClient,
        TelegramAlertService telegram,
        IOptions<VajraOptions> options,
        IOptions<GlobalOptions> global,
        IndexProfile profile,
        StrategyBrand brand,
        IPositionRepository positionRepository,
        ISignalLogRepository signalLogRepository,
        IHubContext<PositionHub> hub,
        IClock clock,
        ILogger<VajraTracker> logger)
    {
        _instrumentResolver = instrumentResolver;
        _restClient = restClient;
        _webSocketClient = webSocketClient;
        _telegram = telegram;
        _options = options.Value;
        _global = global.Value;
        _profile = profile;
        _brand = brand;
        _positionRepository = positionRepository;
        _signalLogRepository = signalLogRepository;
        _hub = hub;
        _clock = clock;
        _logger = logger;
    }

    public async Task OnBreakoutConfirmedAsync(VajraSignal signal, CancellationToken ct)
    {
        if (_active is { IsOpen: true })
        {
            _logger.LogInformation("A breakout position is already open -- ignoring new {Direction} breakout signal.", signal.Direction);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: "A breakout position is already open", ct);
            return;
        }

        var today = AlgoData.Models.MarketTime.DateOf(signal.ConfirmedAtCandleTime);

        if (!_profile.EntryAllowed(DateTimeOffset.UtcNow))
        {
            _logger.LogInformation("{Brand}: {Direction} breakout outside the {Index} entry window ({Window}) -- not traded.", _brand.Name, signal.Direction, _profile.Name, _profile.EntryWindowText);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: $"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})", ct);
            return;
        }

        if (_tradeCountDay != today)
        {
            _tradeCountDay = today;
            _tradesOpenedToday = await _positionRepository.CountBreakoutTradesOpenedOnAsync(today, ct, _profile.Underlying);
        }
        if (_tradesOpenedToday >= _options.MaxTradesPerDay)
        {
            _logger.LogInformation("Daily ORB trade limit ({Max}) reached -- ignoring {Direction} breakout.", _options.MaxTradesPerDay, signal.Direction);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: $"Daily limit of {_options.MaxTradesPerDay} ORB trades reached", ct);
            return;
        }

        var optionType = signal.Direction == BreakoutDirection.Up ? OptionType.Call : OptionType.Put;
        var instrument = await _instrumentResolver.ResolveForProfileAsync(_profile, signal.NiftySpotAtConfirmation, optionType, today, ct);
        if (instrument is null)
        {
            await _telegram.SendWarningAsync($"Breakout {signal.Direction} confirmed but could not resolve an ATM option instrument. No position opened.", ct);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: "Could not resolve an ATM option instrument", ct);
            return;
        }

        decimal entryPremium;
        try
        {
            entryPremium = await _restClient.GetLastTradedPriceAsync(instrument.InstrumentKey, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch entry LTP for breakout instrument {Instrument} -- position not opened.", instrument.InstrumentKey);
            await _telegram.SendWarningAsync($"Breakout confirmed but could not fetch entry price for {instrument.TradingSymbol}. Position not opened.", ct);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: "Entry LTP fetch failed", ct);
            return;
        }

        // Initial SL (spec): the option's previous COMPLETED 5-min candle low, kept between the min and max risk below the entry.
        List<Candle> optionCandles;
        try { optionCandles = await _restClient.GetIntraday5MinCandlesAsync(instrument.InstrumentKey, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to fetch the 5-min candles of {Instrument} -- ORB position not opened.", instrument.InstrumentKey);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: "Option 5-min candles unavailable", ct);
            return;
        }
        var nowIst = AlgoData.Models.MarketTime.ToIst(DateTimeOffset.UtcNow).DateTime;
        var previous = optionCandles.Where(c => AlgoData.Models.MarketTime.ToIst(c.OpenTime).DateTime.AddMinutes(5) <= nowIst).OrderBy(c => c.OpenTime).LastOrDefault();
        if (previous is null)
        {
            _logger.LogInformation("ORB {Direction}: no completed 5-min candle yet for {Symbol} -- trade skipped.", signal.Direction, instrument.TradingSymbol);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: "No previous completed option candle", ct);
            return;
        }
        var initialStopLoss = ComputeInitialStopLoss(entryPremium, previous.Low, _options);

        _active = new VajraPosition
        {
            Signal = signal,
            Instrument = instrument,
            LotSize = _profile.Quantity,
            EntryPremium = entryPremium,
            OpenedAt = DateTimeOffset.UtcNow,
            LastKnownPremium = entryPremium,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            PeakPremium = entryPremium,
            InitialStopLoss = initialStopLoss,
            CurrentStopLossPremium = initialStopLoss,
            LastProcessedCandleStart = new DateTime(nowIst.Year, nowIst.Month, nowIst.Day, nowIst.Hour, nowIst.Minute - nowIst.Minute % 5, 0).AddMinutes(-5)
        };

        // >>> NEW (Task 3): persist, then use the DB-assigned Id as this
        // position's identity going forward (Command API, SignalR, snapshot).
        // -1 (non-fatal, see PositionRepository) just means it won't show up
        // on the Dashboard until the next successful write.
        var dbId = await _positionRepository.SaveOpenedAsync(ToEntity(_active, entryPremium), ct);
        _active.Id = dbId;
        _tradesOpenedToday++;
        await LogSignalAsync(signal, positionOpened: dbId >= 0, positionId: dbId >= 0 ? dbId : null,
            skipReason: dbId < 0 ? "Position DB write failed (see logs)" : null, ct);

        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await _telegram.SendBreakoutEntryAlertAsync(signal, instrument, entryPremium, _profile.Quantity, initialStopLoss, ct, _profile.Name, _brand.Title, $"+{_options.TrailStepSlPoints:0.##} for every {_options.TrailStepPoints:0.##} pts (option candle high)");
        await BroadcastAsync(_active, "Open", null, ct);

        _logger.LogInformation("Virtual breakout {Direction} position opened: {Symbol} @ {Premium}",
            signal.Direction, instrument.TradingSymbol, entryPremium);
    }

    /// <summary>
    /// Startup after a restart inside today's session: continue the trade that is still Open in the DB. The stop-loss and the highest
    /// completed option candle high are stored with the row; the initial stop-loss is derived from them (SL = initial + N * step), and
    /// the option candles completed while the Worker was off are fed into the trailing on the next check.
    /// </summary>
    public async Task RestoreAsync(SharedModels.PositionEntity row, CancellationToken ct)
    {
        if (_active is { IsOpen: true }) return;

        var direction = string.Equals(row.Direction, "Down", StringComparison.OrdinalIgnoreCase) ? BreakoutDirection.Down : BreakoutDirection.Up;
        var signal = new VajraSignal(direction, row.EntryTime, row.SpotAtEntry, row.BrokenLevel ?? 0m);
        var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike,
            row.OptionType == SharedModels.OptionType.CE ? OptionType.Call : OptionType.Put, row.Expiry);

        var peak = Math.Max(row.EntryPremium, row.PeakPremium ?? 0m);
        var step = (decimal)_options.TrailStepPoints;
        var stepSl = (decimal)_options.TrailStepSlPoints;
        var storedSl = row.StopLossPremium ?? 0m;
        var milestones = step > 0m ? Math.Floor(Math.Max(0m, peak - row.EntryPremium) / step) : 0m;
        var initialSl = storedSl > 0m ? Math.Round(storedSl - milestones * stepSl, 2) : ComputeInitialStopLoss(row.EntryPremium, row.EntryPremium, _options);
        var currentSl = storedSl > 0m ? storedSl : initialSl;

        var entryIst = AlgoData.Models.MarketTime.ToIst(row.EntryTime).DateTime;
        _active = new VajraPosition
        {
            Id = row.Id,
            Signal = signal,
            Instrument = instrument,
            LotSize = row.LotSize,
            EntryPremium = row.EntryPremium,
            OpenedAt = row.EntryTime,
            LastKnownPremium = row.LastKnownPremium > 0m ? row.LastKnownPremium : row.EntryPremium,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            PeakPremium = peak,
            InitialStopLoss = initialSl,
            CurrentStopLossPremium = currentSl,
            TrailingActive = currentSl > initialSl,
            LastProcessedCandleStart = new DateTime(entryIst.Year, entryIst.Month, entryIst.Day, entryIst.Hour, entryIst.Minute - entryIst.Minute % 5, 0).AddMinutes(-5)
        };

        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await BroadcastAsync(_active, "Open", null, ct);
        await _telegram.SendStatusAsync($"{signal.Direction} ORB trade restored after the restart: {instrument.TradingSymbol} entry ₹{row.EntryPremium:N2}, stop-loss ₹{currentSl:N2}.", ct);
        _logger.LogInformation("ORB: restored {Symbol} (entry {Entry}, stop-loss {Sl}, peak {Peak}) after the restart.", instrument.TradingSymbol, row.EntryPremium, currentSl, peak);
    }

    /// <summary>
    /// Initial stop-loss: the option's previous completed 5-min candle low, but never closer than BreakoutSlMinRiskPoints and
    /// never further than BreakoutSlMaxRiskPoints below the entry premium (a low at / above the entry gives the minimum risk).
    /// </summary>
    public static decimal ComputeInitialStopLoss(decimal entryPremium, decimal previousCandleLow, VajraOptions options)
    {
        var min = (decimal)options.SlMinRiskPoints;
        var max = Math.Max(min, (decimal)options.SlMaxRiskPoints);
        var risk = Math.Clamp(entryPremium - previousCandleLow, min, max);
        return Math.Round(entryPremium - risk, 2);
    }

    /// <summary>
    /// Trailing stop-loss (spec): N = floor((highest completed option candle high since entry - entry) / step);
    /// SL = initial SL + N * stepSl; it never moves down.
    /// </summary>
    public static decimal ComputeTrailingStopLoss(decimal entryPremium, decimal initialStopLoss, decimal highestCandleHigh, decimal currentStopLoss, VajraOptions options)
    {
        var step = (decimal)options.TrailStepPoints;
        if (step <= 0m) return currentStopLoss;
        var n = Math.Floor(Math.Max(0m, highestCandleHigh - entryPremium) / step);
        return Math.Max(currentStopLoss, Math.Round(initialStopLoss + n * (decimal)options.TrailStepSlPoints, 2));
    }

    /// <summary>
    /// Checks the stop-loss on EVERY tick (not just candle close), so a fast move against the position exits immediately.
    /// The trailing stop-loss itself only moves when an option 5-min candle completes (see <see cref="AdvanceTrailAsync"/>).
    /// </summary>
    public async Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Instrument.InstrumentKey != tick.InstrumentKey)
            return;

        position.LastTickAt = DateTimeOffset.UtcNow;
        position.LastKnownPremium = tick.LastTradedPrice;

        if (tick.LastTradedPrice <= position.CurrentStopLossPremium)
        {
            var reason = $"Stop-loss hit at ₹{position.CurrentStopLossPremium:N2} (peak ₹{position.PeakPremium:N2})";
            await CloseAsync(position, reason, ct);
            return;
        }

        // >>> NEW (Task 8): live premium/P&L push to the Dashboard, throttled to ~1/sec.
        if (DateTimeOffset.UtcNow - position.LastBroadcastAt >= TimeSpan.FromSeconds(1))
        {
            position.LastBroadcastAt = DateTimeOffset.UtcNow;
            await BroadcastAsync(position, "Open", null, ct);
        }
    }

    /// <summary>Timer hook: sends the running-trade update to Telegram when it is due (every TradeUpdateIntervalMinutes) while the trade is open.</summary>
    public async Task SendDueUpdatesAsync(CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position) return;
        await CheckFeedAsync(position, ct);      // silent feed -> re-subscribe and fall back to REST candles
        if (!position.IsOpen) return;
        await AdvanceTrailAsync(position, ct);   // also polled here: the option's candle may not be available yet when the Nifty candle closes
        if (!position.IsOpen) return;
        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) return;

        await _telegram.SendBreakoutPositionUpdateAsync(position, ct, _profile.Name, _brand.Title);
        await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
        position.LastUpdateSentAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Safety net: if no live tick for the open option arrived for 20s, re-send the subscription and take the latest 5-min candle close
    /// from REST as the premium, so the displayed price and the stop-loss check never freeze with the feed.
    /// </summary>
    private async Task CheckFeedAsync(VajraPosition position, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - position.LastTickAt < TimeSpan.FromSeconds(20) || now - position.LastFeedCheckAt < TimeSpan.FromSeconds(20)) return;
        position.LastFeedCheckAt = now;
        _logger.LogWarning("{Brand}: no tick for {Key} in {Sec:N0}s - re-subscribing and using REST candles.", _brand.Name, position.Instrument.InstrumentKey, (now - position.LastTickAt).TotalSeconds);
        try
        {
            await _webSocketClient.SubscribeAsync(position.Instrument.InstrumentKey, ct);
            var candles = await _restClient.GetIntraday5MinCandlesAsync(position.Instrument.InstrumentKey, ct);
            var last = candles.OrderBy(c => c.OpenTime).LastOrDefault();
            if (last is null || last.Close <= 0) return;
            position.LastKnownPremium = last.Close;
            if (last.High > position.PeakPremium) position.PeakPremium = last.High;
            if (position.LastKnownPremium <= position.CurrentStopLossPremium)
            {
                await CloseAsync(position, $"Stop-loss hit at ₹{position.CurrentStopLossPremium:N2} (peak ₹{position.PeakPremium:N2}) -- detected from REST candles, live feed was silent", ct);
                return;
            }
            await BroadcastAsync(position, "Open", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Brand}: feed fallback failed.", _brand.Name);
        }
    }

    /// <summary>Call once per closed 5-min candle -- checks the hard intraday cutoff and sends periodic P&amp;L updates.</summary>
    public async Task OnCandleClosedAsync(DateTimeOffset candleTime, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position) return;

        var cutoff = TimeOfDay.Parse(_profile.ForceExitTime);
        var candleTimeOfDay = TimeOfDay.Of(candleTime);

        if (candleTimeOfDay >= cutoff)
        {
            await CloseAsync(position, $"Intraday cutoff reached ({_profile.ForceExitTime}) -- breakout trades are never carried overnight", ct);
            return;
        }

        await AdvanceTrailAsync(position, ct);

        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt >= TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes))
        {
            await _telegram.SendBreakoutPositionUpdateAsync(position, ct, _profile.Name, _brand.Title);
            await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
            await BroadcastAsync(position, "Open", null, ct);
            position.LastUpdateSentAt = DateTimeOffset.UtcNow;
        }
    }

    private readonly SemaphoreSlim _trailLock = new(1, 1);

    /// <summary>
    /// Feeds the option's newly COMPLETED 5-min candles (since entry) into the trailing stop-loss. Safe to call often: it only
    /// fetches when a newer candle can have completed, and each candle is processed once.
    /// </summary>
    private async Task AdvanceTrailAsync(VajraPosition position, CancellationToken ct)
    {
        var nowIst = AlgoData.Models.MarketTime.ToIst(DateTimeOffset.UtcNow).DateTime;
        if (nowIst < position.LastProcessedCandleStart.AddMinutes(10)) return;                       // no newer candle can be complete yet
        if (DateTimeOffset.UtcNow - position.LastTrailCheckAt < TimeSpan.FromSeconds(20)) return;    // throttle the REST calls
        if (!await _trailLock.WaitAsync(0, ct)) return;
        try
        {
            position.LastTrailCheckAt = DateTimeOffset.UtcNow;
            List<Candle> candles;
            try { candles = await _restClient.GetIntraday5MinCandlesAsync(position.Instrument.InstrumentKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "ORB trailing: could not fetch the 5-min candles of {Key}.", position.Instrument.InstrumentKey);
                return;
            }

            foreach (var c in candles.OrderBy(c => c.OpenTime))
            {
                var start = AlgoData.Models.MarketTime.ToIst(c.OpenTime).DateTime;
                if (start <= position.LastProcessedCandleStart || start.AddMinutes(5) > nowIst) continue;   // seen already / not completed
                position.LastProcessedCandleStart = start;
                if (c.High > position.PeakPremium) position.PeakPremium = c.High;
            }

            var sl = ComputeTrailingStopLoss(position.EntryPremium, position.InitialStopLoss, position.PeakPremium, position.CurrentStopLossPremium, _options);
            position.TrailingActive = sl > position.InitialStopLoss;
            if (sl != position.CurrentStopLossPremium)
            {
                position.CurrentStopLossPremium = sl;
                await _positionRepository.UpdateStopLossAsync(position.Id, sl, null, ct);
                await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);   // kept with the stop-loss so a restart can continue the trailing
                await BroadcastAsync(position, "Open", null, ct);
                _logger.LogInformation("ORB trailing stop-loss now ₹{Sl:N2} (highest option candle high ₹{High:N2}, entry ₹{Entry:N2}).", sl, position.PeakPremium, position.EntryPremium);
            }
        }
        finally { _trailLock.Release(); }
    }

    private async Task CloseAsync(VajraPosition position, string reason, CancellationToken ct)
    {
        position.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendBreakoutExitAlertAsync(position, reason, ct, _profile.Name, _brand.Title);
        await _webSocketClient.UnsubscribeAsync(position.Instrument.InstrumentKey, ct);
        await _positionRepository.CloseAsync(position.Id, position.LastKnownPremium, exitTime, reason, position.PnlRupees, position.PnlPercent, ct);
        await BroadcastAsync(position, "Closed", reason, ct);

        _logger.LogInformation("Virtual breakout position closed. Reason: {Reason}. P&L: {Pnl:N2} ({PnlPct:N1}%)",
            reason, position.PnlRupees, position.PnlPercent);
    }

    /// <summary>Safety-net force close, e.g. if the process is shutting down for the day.</summary>
    public async Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        if (_active is { IsOpen: true } position)
            await CloseAsync(position, "Market closed for the day", ct);
    }

    // >>> NEW (Task 5): Command API support.

    /// <summary>Manual close from the Dashboard's "Close Position" button (POST /api/positions/{id}/close). Returns false if no OPEN position with this Id exists here.</summary>
    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Id != id)
            return false;

        await CloseAsync(position, "Manually closed from Dashboard", ct);
        return true;
    }

    /// <summary>Snapshot of the currently OPEN position (if any) for GET /api/positions/open.</summary>
    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot()
    {
        if (_active is not { IsOpen: true } position)
            return Enumerable.Empty<PositionUpdateDto>();

        return new[] { ToDto(position, "Open", null) };
    }

    // >>> NEW (Task 3 + Task 4): DB persistence + SignalR broadcast helpers.

    private PositionUpdateDto ToDto(VajraPosition p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: "Breakout",
        Direction: p.Signal.Direction.ToString(),
        Leg: null,
        TradingSymbol: p.Instrument.TradingSymbol,
        Strike: p.Instrument.Strike,
        OptionType: p.Instrument.Type == OptionType.Call ? "CE" : "PE",
        Expiry: p.Instrument.Expiry,
        EntryPremium: p.EntryPremium,
        EntryTime: p.OpenedAt,
        CurrentPremium: p.LastKnownPremium,
        PnlRupees: p.PnlRupees,
        PnlPercent: p.PnlPercent,
        Status: status,
        ExitReason: exitReason,
        StopLossPremium: p.CurrentStopLossPremium,
        Underlying: _profile.Underlying);

    /// <summary>Broadcasts on PositionHub's "PositionChanged" event -- the Dashboard's Live page (Task 8) listens for this.</summary>
    private async Task BroadcastAsync(VajraPosition position, string status, string? exitReason, CancellationToken ct)
    {
        await PositionBroadcast.PublishAsync(_hub, ToDto(position, status, exitReason), _logger, ct);
    }

    private SharedModels.PositionEntity ToEntity(VajraPosition position, decimal entryPremium) => new()
    {
        Strategy = SharedModels.StrategyType.Breakout,
        Underlying = _profile.Underlying,
        Direction = position.Signal.Direction.ToString(),
        Leg = null,
        InstrumentKey = position.Instrument.InstrumentKey,
        TradingSymbol = position.Instrument.TradingSymbol,
        Strike = position.Instrument.Strike,
        OptionType = position.Instrument.Type == OptionType.Call ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = position.Instrument.Expiry,
        LotSize = position.LotSize,
        SpotAtEntry = position.Signal.NiftySpotAtConfirmation,
        EntryPremium = entryPremium,
        EntryTime = position.OpenedAt,
        BrokenLevel = position.Signal.BrokenLevel,
        StopLossPremium = position.CurrentStopLossPremium,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = entryPremium,
        LastUpdateTime = position.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(VajraSignal signal, bool positionOpened, int? positionId, string? skipReason, CancellationToken ct)
    {
        var entry = new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.Breakout,
            Underlying = _profile.Underlying,
            Direction = signal.Direction.ToString(),
            SignalTime = signal.ConfirmedAtCandleTime,
            SpotPrice = signal.NiftySpotAtConfirmation,
            BrokenLevel = signal.BrokenLevel,
            IsCatchUp = false,
            PositionOpened = positionOpened,
            PositionId = positionId,
            SkipReason = skipReason,
            CreatedAt = _clock.UtcNow
        };
        await _signalLogRepository.LogAsync(entry, ct);
    }
}
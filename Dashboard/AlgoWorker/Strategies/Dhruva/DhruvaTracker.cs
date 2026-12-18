using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Models;
using AlgoWorker.Services.Indicators;
using AlgoWorker.Strategies.Shared.EmaTrail;
using AlgoWorker.Services.Persistence;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Dhruva;

/// <summary>
/// Owns the lifecycle of the active virtual position(s). Only ONE signal's
/// trade can be "in play" at a time (user requirement: no simultaneous long +
/// short), but per the user's latest request, each accepted signal now opens
/// TWO legs together -- a current-week ITM contract and a next-week ATM
/// contract -- both tracked and alerted independently, and both must close
/// before a new signal is allowed to open the next pair.
/// </summary>
public sealed class DhruvaTracker
{
    private string Label => _brand.Title;

    private readonly OptionInstrumentResolver _instrumentResolver;
    private readonly UpstoxRestClient _restClient;
    private readonly UpstoxWebSocketClient _webSocketClient;
    private readonly TelegramAlertService _telegram;
    private readonly DhruvaOptions _options;
    private readonly GlobalOptions _global;
    private readonly IndexTarget _target;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly IPositionRepository _positionRepository;
    private readonly ISignalLogRepository _signalLogRepository;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger _logger;

    // >>> CHANGED: was a single `_activePosition`. Now a list because every
    // signal opens up to 2 legs (current-week ITM + next-week ATM) together.
    private readonly List<DhruvaPosition> _activePositions = new();

    public DhruvaTracker(
        OptionInstrumentResolver instrumentResolver,
        UpstoxRestClient restClient,
        UpstoxWebSocketClient webSocketClient,
        TelegramAlertService telegram,
        IOptions<DhruvaOptions> options,
        IOptions<GlobalOptions> global,
        IndexProfile profile,
        StrategyBrand brand,
        IPositionRepository positionRepository,
        ISignalLogRepository signalLogRepository,
        IHubContext<PositionHub> hub,
        IClock clock,
        ILogger<DhruvaTracker> logger)
    {
        _instrumentResolver = instrumentResolver;
        _restClient = restClient;
        _webSocketClient = webSocketClient;
        _telegram = telegram;
        _options = options.Value;
        _global = global.Value;
        _profile = profile;
        _brand = brand;
        _target = profile.Target;
        _positionRepository = positionRepository;
        _signalLogRepository = signalLogRepository;
        _hub = hub;
        _clock = clock;
        _logger = logger;
    }

    public bool AnyLegOpen => _activePositions.Any(p => p.IsOpen);

    public async Task OnSignalConfirmedAsync(DhruvaSignal signal, CancellationToken ct)
    {
        // Only one signal's pair of legs can be open at a time.
        if (AnyLegOpen)
        {
            var openDirs = string.Join(", ", _activePositions.Where(p => p.IsOpen).Select(p => p.Leg));
            _logger.LogInformation(
                "Legs still open ({OpenLegs}) -- ignoring new {NewDirection} signal (only one signal's trade at a time).",
                openDirs, signal.Direction);
            await LogSignalAsync(signal, positionOpened: false, positionId: null,
                skipReason: $"Legs still open from a previous signal ({openDirs})", ct);
            return;
        }

        if (!_profile.EntryAllowed(DateTimeOffset.UtcNow))
        {
            _logger.LogInformation("{Brand}: {Direction} signal outside the entry window ({Window}) -- not traded.", _brand.Name, signal.Direction, _profile.EntryWindowText);
            await LogSignalAsync(signal, positionOpened: false, positionId: null, skipReason: $"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})", ct);
            return;
        }

        // Clear out any fully-closed legs from the previous signal before starting fresh.
        _activePositions.Clear();

        List<ResolvedLeg> resolvedLegs;
        if (_profile.Picker is not null)
        {
            // Bank Nifty: ONE contract chosen by premium band (no ITM / next-expiry pair).
            var type = signal.Direction == SignalDirection.GoldenCross ? OptionType.Call : OptionType.Put;
            var one = await _instrumentResolver.ResolveForProfileAsync(_profile, signal.NiftySpotAtConfirmation, type, AlgoData.Models.MarketTime.DateOf(signal.ConfirmedAtCandleTime), ct);
            resolvedLegs = one is null ? new List<ResolvedLeg>() : new List<ResolvedLeg> { new(OptionLeg.Single, one) };
        }
        else
            resolvedLegs = await _instrumentResolver.ResolveAllLegsAsync(signal, _target.UnderlyingKey, _profile.StrikeStep, _options.ItmStrikeDepth, ct);
        if (resolvedLegs.Count == 0)
        {
            await _telegram.SendWarningAsync(
                $"{signal.Direction} confirmed but neither leg (current-expiry ITM / next-expiry ATM) could be resolved (check logs). No virtual positions opened.", ct);
            await LogSignalAsync(signal, positionOpened: false, positionId: null,
                skipReason: "Neither leg (current-week ITM / next-week ATM) could be resolved", ct);
            return;
        }

        int? firstOpenedDbId = null;
        foreach (var resolvedLeg in resolvedLegs)
        {
            var dbId = await OpenLegAsync(signal, resolvedLeg, ct);
            firstOpenedDbId ??= dbId;
        }

        await LogSignalAsync(signal, positionOpened: firstOpenedDbId is not null, positionId: firstOpenedDbId,
            skipReason: firstOpenedDbId is null ? "Both legs failed to open (see logs -- likely an LTP fetch failure)" : null, ct);
    }

    /// <summary>Opens one leg. Returns its DB-assigned Id, or null if the leg failed to open (LTP fetch failure).</summary>
    private async Task<int?> OpenLegAsync(DhruvaSignal signal, ResolvedLeg resolvedLeg, CancellationToken ct)
    {
        var instrument = resolvedLeg.Instrument;

        decimal entryPremium;
        try
        {
            entryPremium = await _restClient.GetLastTradedPriceAsync(instrument.InstrumentKey, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch entry LTP for {Instrument} ({Leg}) -- this leg not opened.",
                instrument.InstrumentKey, resolvedLeg.Leg);
            await _telegram.SendWarningAsync(
                $"Signal confirmed but could not fetch entry price for {instrument.TradingSymbol} ({resolvedLeg.Leg}). This leg not opened.", ct);
            return null;
        }

        var position = new DhruvaPosition
        {
            Signal = signal,
            Instrument = instrument,
            Leg = resolvedLeg.Leg,
            LotSize = _profile.Quantity,
            EntryPremium = entryPremium,
            OpenedAt = DateTimeOffset.UtcNow,
            LastKnownPremium = entryPremium,
            AdxPeakSinceEntry = signal.AdxAtConfirmation,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            PeakPremium = entryPremium,
            CurrentStopLossPremium = 0m,
            UsesEmaTrail = true
        };

        // EmaTrail rules: initial stop-loss = the signal candle's low (CE) / high (PE) on the Nifty chart, checked on every index tick;
        // the premium stop-loss is the EMA of this option's own premium chart (EMA 50), which starts once the premium closes above it.
        position.IndexStopLoss = signal.Direction == SignalDirection.GoldenCross ? signal.SignalCandleLow : signal.SignalCandleHigh;
        position.Trail = new EmaTrailState();
        position.Series = new OptionPremiumSeries(_restClient, instrument.InstrumentKey, _options.CandleMinutes, _options.TrailPeriod, _logger);
        await position.Series.SeedAsync(ct);

        _activePositions.Add(position);

        // >>> NEW (Task 3): persist, then use the DB-assigned Id as this
        // position's identity going forward (Command API, SignalR, snapshot).
        // -1 means the write failed -- non-fatal (matches PositionRepository's
        // own "never let a DB hiccup interrupt live trading" philosophy);
        // the leg still trades and alerts normally, it just won't have a
        // durable Id until the next successful write (there isn't one for
        // this leg's lifetime today, so it simply won't appear in
        // Dashboard's Live/History views -- Telegram alerts are unaffected).
        var dbId = await _positionRepository.SaveOpenedAsync(ToEntity(position, entryPremium), ct);
        position.Id = dbId;

        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        {
            var bullish = signal.Direction == SignalDirection.GoldenCross;
            await _telegram.SendEmaTrailEntryAlertAsync(Label, bullish, resolvedLeg.Instrument, signal.NiftySpotAtConfirmation, signal.ConfirmedAtCandleTime,
                entryPremium, _profile.Quantity, position.IndexStopLoss, _options.TrailPeriod,
                signal.EntryKind == "Pullback"
                    ? (bullish ? "EMA 21 crossed above EMA 50; price pulled back to the EMA and a candle closed above the pullback candle's high, so the trade is entered. Stop-loss = pullback candle low."
                               : "EMA 21 crossed below EMA 50; price pulled back to the EMA and a candle closed below the pullback candle's low, so the trade is entered. Stop-loss = pullback candle high.")
                    : (bullish ? "EMA 21 crossed above EMA 50 and the next candle was a bullish candle closing above the signal candle, so the crossover is confirmed."
                               : "EMA 21 crossed below EMA 50 and the next candle was a bearish candle closing below the signal candle, so the crossover is confirmed."),
                $"<i>📝 Virtual trade · ADX {signal.AdxAtConfirmation:0.0}</i>", ct, _target.Name);
        }
        await BroadcastAsync(position, "Open", null, ct);

        _logger.LogInformation("Virtual {Direction} position opened [{Leg}]: {Symbol} @ {Premium}",
            signal.Direction, resolvedLeg.Leg, instrument.TradingSymbol, entryPremium);

        return dbId >= 0 ? dbId : null;
    }

    /// <summary>
    /// Tracks each open leg's live premium / peak on every option tick and pushes it to the Dashboard (throttled).
    /// </summary>
    public async Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        foreach (var position in _activePositions.ToList())
        {
            if (!position.IsOpen || position.Instrument.InstrumentKey != tick.InstrumentKey)
                continue;

            position.LastTickAt = DateTimeOffset.UtcNow;
            position.LastKnownPremium = tick.LastTradedPrice;

            if (tick.LastTradedPrice > position.PeakPremium)
                position.PeakPremium = tick.LastTradedPrice;

            // The trailing stop-loss is evaluated on completed option candles (OnCandleClosedAsync), not on every tick.
            if (DateTimeOffset.UtcNow - position.LastBroadcastAt >= TimeSpan.FromSeconds(1))
            {
                position.LastBroadcastAt = DateTimeOffset.UtcNow;
                await BroadcastAsync(position, "Open", null, ct);
            }
        }
    }

    /// <summary>
    /// Nifty (index) tick. EmaTrail legs: the initial stop-loss -- the signal candle's low (CE) / high (PE) -- exits on the first
    /// tick that touches it.
    /// </summary>
    public async Task OnSpotTick(decimal spot, CancellationToken ct)
    {
        foreach (var position in _activePositions.ToList())
        {
            if (!position.IsOpen || position.IndexStopLoss <= 0) continue;
            if (SlMode.IsCandleClose(_options.SlTriggerMode)) continue;   // CandleClose mode: checked when the candle closes

            var bullish = position.Signal.Direction == SignalDirection.GoldenCross;
            var hit = bullish ? spot <= position.IndexStopLoss : spot >= position.IndexStopLoss;
            if (hit)
                await ClosePositionAsync(position,
                    $"Initial stop-loss hit: {_target.Name} {spot:N2} reached the signal candle's {(bullish ? "low" : "high")} ({position.IndexStopLoss:N2})", ct);
        }
    }

    /// <summary>Timer hook: sends the running-trade update of every open leg to Telegram when it is due (every TradeUpdateIntervalMinutes).</summary>
    public async Task SendDueUpdatesAsync(CancellationToken ct)
    {
        foreach (var position in _activePositions.Where(p => p.IsOpen).ToList())
        {
            await CheckFeedAsync(position, ct);   // silent feed -> re-subscribe and take the premium from REST
            if (DateTimeOffset.UtcNow - position.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) continue;

            await _telegram.SendEmaTrailUpdateAsync(Label, position, _target.Name, ct);
            await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
            position.LastUpdateSentAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Safety net: if no tick for a leg's option arrived for 20s, re-send the subscription and take the latest 5-min candle close from REST
    /// as the premium, so the displayed price and P&amp;L never freeze. (The trailing exit itself is candle-based and already reads REST.)
    /// </summary>
    private async Task CheckFeedAsync(DhruvaPosition position, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - position.LastTickAt < TimeSpan.FromSeconds(20) || now - position.LastFeedCheckAt < TimeSpan.FromSeconds(20)) return;
        position.LastFeedCheckAt = now;
        _logger.LogWarning("Dhruva [{Leg}]: no tick for {Key} in {Sec:N0}s - re-subscribing and using REST candles.", position.Leg, position.Instrument.InstrumentKey, (now - position.LastTickAt).TotalSeconds);
        try
        {
            await _webSocketClient.SubscribeAsync(position.Instrument.InstrumentKey, ct);
            var candles = await _restClient.GetIntraday5MinCandlesAsync(position.Instrument.InstrumentKey, ct);
            var last = candles.OrderBy(c => c.OpenTime).LastOrDefault();
            if (last is null || last.Close <= 0) return;
            position.LastKnownPremium = last.Close;
            if (last.High > position.PeakPremium) position.PeakPremium = last.High;
            await BroadcastAsync(position, "Open", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Dhruva [{Leg}]: feed fallback failed.", position.Leg);
        }
    }

    /// <summary>Call once per closed Nifty candle -- drives both the periodic P&amp;L update and the exit checks for BOTH legs.</summary>
    public async Task OnCandleClosedAsync(DhruvaIndicatorEngine engine, IndicatorSnapshot current, bool isExpiryDay, CancellationToken ct)
    {
        // Snapshot the list since ClosePositionAsync doesn't mutate _activePositions itself.
        foreach (var position in _activePositions.ToList())
        {
            if (!position.IsOpen) continue;
            await EvaluatePositionAsync(position, engine, current, isExpiryDay, ct);
        }
    }

    private async Task EvaluatePositionAsync(
        DhruvaPosition position, DhruvaIndicatorEngine engine, IndicatorSnapshot current, bool isExpiryDay, CancellationToken ct)
    {
        await EvaluateEmaTrailAsync(position, current, ct);
    }

    /// <summary>
    /// EmaTrail legs, once per closed Nifty candle: the contract's expiry day is a hard stop; otherwise the option's own premium
    /// chart is advanced and the trailing stop-loss (EMA of the premium, only ever up) is updated / checked on each completed candle.
    /// </summary>
    private async Task EvaluateEmaTrailAsync(DhruvaPosition position, IndicatorSnapshot current, CancellationToken ct)
    {
        // CandleClose mode: the Nifty stop-loss is judged on the candle that just closed (its low / high touched the level).
        if (SlMode.IsCandleClose(_options.SlTriggerMode) && position.IndexStopLoss > 0 && current.High > 0)
        {
            var bullishLeg = position.Signal.Direction == SignalDirection.GoldenCross;
            if (bullishLeg ? current.Low <= position.IndexStopLoss : current.High >= position.IndexStopLoss)
            {
                await ClosePositionAsync(position,
                    $"Initial stop-loss hit: the candle {(bullishLeg ? $"low {current.Low:N2}" : $"high {current.High:N2}")} reached {position.IndexStopLoss:N2} ({(position.Signal.EntryKind == "Pullback" ? "pullback" : "signal")} candle {(bullishLeg ? "low" : "high")})", ct);
                return;
            }
        }

        if (position.Instrument.Expiry <= _clock.Today)
        {
            await ClosePositionAsync(position, $"Option expiry day reached ({position.Instrument.Expiry:dd-MMM}) -- forced exit", ct);
            return;
        }

        if (position.Series is { } series && position.Trail is { } trail)
        {
            foreach (var candle in await series.AdvanceAsync(ct))
            {
                if (trail.OnPremiumCandleClosed(candle.Close, (decimal)candle.Ema, out var why))
                {
                    await ClosePositionAsync(position, why, ct);
                    return;
                }

                if (trail.Level != position.CurrentStopLossPremium)
                {
                    position.CurrentStopLossPremium = trail.Level;
                    position.TrailingActive = trail.Active;
                    await _positionRepository.UpdateStopLossAsync(position.Id, trail.Level > 0 ? trail.Level : null, position.IndexStopLoss, ct);
                    _logger.LogInformation("EMA trail [{Leg}] {Symbol}: trailing stop-loss now ₹{Level:N2} (EMA {Ema:N2}, premium close ₹{Close:N2}).",
                        position.Leg, position.Instrument.TradingSymbol, trail.Level, candle.Ema, candle.Close);
                }
            }
        }

        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt >= TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes))
        {
            await _telegram.SendEmaTrailUpdateAsync(Label, position, _target.Name, ct);
            await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
            await BroadcastAsync(position, "Open", null, ct);
            position.LastUpdateSentAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task ClosePositionAsync(DhruvaPosition position, string reason, CancellationToken ct)
    {
        position.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendExitAlertAsync(position, reason, ct, _target.Name, _brand.Title);
        await _webSocketClient.UnsubscribeAsync(position.Instrument.InstrumentKey, ct);
        await _positionRepository.CloseAsync(position.Id, position.LastKnownPremium, exitTime, reason, position.PnlRupees, position.PnlPercent, ct);
        await BroadcastAsync(position, "Closed", reason, ct);

        _logger.LogInformation("Virtual {Direction} position closed [{Leg}]. Reason: {Reason}. P&L: {Pnl:N2} ({PnlPct:N1}%)",
            position.Signal.Direction, position.Leg, reason, position.PnlRupees, position.PnlPercent);
    }

    /// <summary>
    /// End of the trading day. With carry-forward ON (the default) open legs are NOT squared off: their state is saved and they
    /// stay open for the next session. With it OFF, every open leg is closed as before.
    /// </summary>
    public async Task CloseAllForMarketCloseAsync(CancellationToken ct)
    {
        var open = _activePositions.Where(p => p.IsOpen).ToList();
        if (open.Count == 0) return;

        if (_options.CarryForwardEnabled)
        {
            foreach (var position in open)
            {
                await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
                await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
            }
            await _telegram.SendCarryForwardAsync(Label,
                open.Select(p => new CarriedOption(p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, p.PnlPercent)).ToList(), restored: false, ct);
            _logger.LogInformation("EMA 21/50: {Count} open leg(s) carried forward overnight.", open.Count);
            return;
        }

        foreach (var position in open)
            await ClosePositionAsync(position, "Market closed for the day", ct);
    }

    /// <summary>
    /// Startup: put back the legs that were open when the Worker stopped (carry-forward). A leg whose contract has expired in the
    /// meantime is closed at its last known premium instead.
    /// </summary>
    public async Task RestoreOpenPositionsAsync(IReadOnlyList<SharedModels.PositionEntity> rows, CancellationToken ct)
    {
        var today = _clock.Today;
        var restored = new List<DhruvaPosition>();

        foreach (var row in rows)
        {
            if (_activePositions.Any(p => p.Id == row.Id)) continue;

            if (row.Expiry < today)
            {
                var pnl = (row.LastKnownPremium - row.EntryPremium) * row.LotSize;
                var pct = row.EntryPremium == 0 ? 0 : (double)((row.LastKnownPremium - row.EntryPremium) / row.EntryPremium) * 100.0;
                await _positionRepository.CloseAsync(row.Id, row.LastKnownPremium, DateTimeOffset.UtcNow,
                    $"Option expired ({row.Expiry:dd-MMM}) while the Worker was not running", pnl, pct, ct);
                _logger.LogWarning("EMA 21/50: {Symbol} expired while the Worker was off -- closed at its last known premium.", row.TradingSymbol);
                continue;
            }

            var direction = Enum.TryParse<SignalDirection>(row.Direction, out var d) ? d : SignalDirection.GoldenCross;
            var signal = new DhruvaSignal(direction, MapConfidenceBack(row.Confidence), row.EntryTime, row.SpotAtEntry,
                row.AdxAtEntry ?? 0, row.AdxNCandlesAgo ?? 0);
            var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike,
                row.OptionType == SharedModels.OptionType.CE ? OptionType.Call : OptionType.Put, row.Expiry);

            var peak = Math.Max(row.PeakPremium ?? 0m, Math.Max(row.EntryPremium, row.LastKnownPremium));
            var position = new DhruvaPosition
            {
                Id = row.Id,
                Signal = signal,
                Instrument = instrument,
                Leg = row.Leg == SharedModels.PositionLeg.NextWeekAtm ? OptionLeg.NextWeekAtm : row.Leg == SharedModels.PositionLeg.Single ? OptionLeg.Single : OptionLeg.CurrentWeekItm,
                LotSize = row.LotSize,
                EntryPremium = row.EntryPremium,
                OpenedAt = row.EntryTime,
                LastKnownPremium = row.LastKnownPremium,
                AdxPeakSinceEntry = row.AdxAtEntry ?? 0,   // the post-entry ADX peak is not stored; start again from the entry value
                LastUpdateSentAt = DateTimeOffset.UtcNow,
                PeakPremium = peak,
                CurrentStopLossPremium = row.StopLossPremium ?? 0m,
                TrailingActive = (row.StopLossPremium ?? 0m) > 0m,
                UsesEmaTrail = true,
                IndexStopLoss = row.StopLossSpot ?? 0m,
                Trail = new EmaTrailState(row.StopLossPremium ?? 0m),
                Series = new OptionPremiumSeries(_restClient, instrument.InstrumentKey, _options.CandleMinutes, _options.TrailPeriod, _logger)
            };
            await position.Series!.SeedAsync(ct);   // rebuild the option's premium chart + EMA from its history

            _activePositions.Add(position);
            restored.Add(position);
            await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
            await BroadcastAsync(position, "Open", null, ct);
        }

        if (restored.Count > 0)
        {
            _logger.LogInformation("EMA 21/50: restored {Count} carried-forward leg(s) after the restart.", restored.Count);
            await _telegram.SendCarryForwardAsync(Label,
                restored.Select(p => new CarriedOption(p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, p.PnlPercent)).ToList(), restored: true, ct);
        }
    }

    // >>> NEW (Task 5): Command API support.

    /// <summary>Manual close from the Dashboard's "Close Position" button (POST /api/positions/{id}/close). Returns false if no OPEN leg with this Id exists here.</summary>
    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        var position = _activePositions.FirstOrDefault(p => p.Id == id && p.IsOpen);
        if (position is null)
            return false;

        await ClosePositionAsync(position, "Manually closed from Dashboard", ct);
        return true;
    }

    /// <summary>Snapshot of currently OPEN legs for GET /api/positions/open (also what the Dashboard's Live page loads on first paint, before SignalR takes over).</summary>
    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot()
    {
        return _activePositions
            .Where(p => p.IsOpen)
            .Select(p => ToDto(p, "Open", null));
    }

    // >>> NEW (Task 3 + Task 4): DB persistence + SignalR broadcast helpers.

    private PositionUpdateDto ToDto(DhruvaPosition p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: "Ema",
        Direction: p.Signal.Direction.ToString(),
        Leg: p.Leg.ToString(),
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
        StopLossSpot: p.IndexStopLoss,
        StopLossTrailing: p.TrailingActive,
        Underlying: _target.Underlying);

    /// <summary>Broadcasts on PositionHub's "PositionChanged" event -- the Dashboard's Live page (Task 8) listens for this.</summary>
    private async Task BroadcastAsync(DhruvaPosition position, string status, string? exitReason, CancellationToken ct)
    {
        await PositionBroadcast.PublishAsync(_hub, ToDto(position, status, exitReason), _logger, ct);
    }

    private SharedModels.PositionEntity ToEntity(DhruvaPosition position, decimal entryPremium) => new()
    {
        Strategy = SharedModels.StrategyType.Ema,
        Underlying = _target.Underlying,
        Direction = position.Signal.Direction.ToString(),
        Leg = position.Leg switch { OptionLeg.CurrentWeekItm => SharedModels.PositionLeg.CurrentWeekItm, OptionLeg.Single => SharedModels.PositionLeg.Single, _ => SharedModels.PositionLeg.NextWeekAtm },
        InstrumentKey = position.Instrument.InstrumentKey,
        TradingSymbol = position.Instrument.TradingSymbol,
        Strike = position.Instrument.Strike,
        OptionType = position.Instrument.Type == OptionType.Call ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = position.Instrument.Expiry,
        LotSize = position.LotSize,
        SpotAtEntry = position.Signal.NiftySpotAtConfirmation,
        EntryPremium = entryPremium,
        EntryTime = position.OpenedAt,
        StopLossPremium = null,   // the premium stop-loss starts later (EMA trail)
        StopLossSpot = position.IndexStopLoss,
        Confidence = MapConfidence(position.Signal.Confidence),
        AdxAtEntry = position.Signal.AdxAtConfirmation,
        AdxNCandlesAgo = position.Signal.AdxNCandlesAgo,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = entryPremium,
        LastUpdateTime = position.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(DhruvaSignal signal, bool positionOpened, int? positionId, string? skipReason, CancellationToken ct)
    {
        var entry = new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.Ema,
            Underlying = _target.Underlying,
            Direction = signal.Direction.ToString(),
            Confidence = MapConfidence(signal.Confidence),
            SignalTime = signal.ConfirmedAtCandleTime,
            SpotPrice = signal.NiftySpotAtConfirmation,
            AdxAtSignal = signal.AdxAtConfirmation,
            AdxNCandlesAgo = signal.AdxNCandlesAgo,
            IsCatchUp = signal.IsCatchUp,
            PositionOpened = positionOpened,
            PositionId = positionId,
            SkipReason = skipReason,
            CreatedAt = _clock.UtcNow
        };
        await _signalLogRepository.LogAsync(entry, ct);
    }

    private static ConfidenceLevel MapConfidenceBack(SharedModels.ConfidenceLevel? confidence) => confidence switch
    {
        SharedModels.ConfidenceLevel.High => ConfidenceLevel.High,
        SharedModels.ConfidenceLevel.Low => ConfidenceLevel.Low,
        _ => ConfidenceLevel.Medium
    };

    private static SharedModels.ConfidenceLevel MapConfidence(ConfidenceLevel confidence) => confidence switch
    {
        ConfidenceLevel.High => SharedModels.ConfidenceLevel.High,
        ConfidenceLevel.Medium => SharedModels.ConfidenceLevel.Medium,
        _ => SharedModels.ConfidenceLevel.Low
    };
}
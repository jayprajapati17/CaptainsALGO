using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Models;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Sudarshan;

/// <summary>
/// Virtual position lifecycle for the Liquidity Sweep (CE) strategy. One position at a time (buy ATM CE, current week).
///   stop-loss: the previous (red) candle's low, a NIFTY SPOT level -- spot &lt;= SL closes the trade, always.
///   EMA 9 &gt;= EMA 21 (or price above EMA 21) -> TrendHold: no target; the app's existing step-trailing stop-loss
///                                                (premium based, see TrailingStop) protects the profit.
///   EMA 9 &lt;  EMA 21 -> Ema21Target: hold until Nifty reaches (touches / nears) EMA 21. With "wait for candle close" a 5-min
///                      candle closing ABOVE EMA 21 turns it into TrendHold; otherwise the trade exits at the close.
///   force-exit time  -> intraday cutoff
/// Risk rules: max trades per day, and no more trades after N consecutive losses.
/// </summary>
public sealed class SudarshanTracker
{
    private readonly OptionInstrumentResolver _instrumentResolver;
    private readonly UpstoxRestClient _restClient;
    private readonly UpstoxWebSocketClient _webSocketClient;
    private readonly TelegramAlertService _telegram;
    private readonly SudarshanOptions _options;
    private readonly GlobalOptions _global;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly IndexTarget _target;   // index name / Underlying tag / Upstox key (shared record with the EMA tracker)
    private readonly IPositionRepository _positionRepository;
    private readonly ISignalLogRepository _signalLogRepository;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger _logger;

    private SudarshanPosition? _active;

    public SudarshanTracker(
        OptionInstrumentResolver instrumentResolver,
        UpstoxRestClient restClient,
        UpstoxWebSocketClient webSocketClient,
        TelegramAlertService telegram,
        IOptions<SudarshanOptions> options,
        IOptions<GlobalOptions> global,
        IndexProfile profile,
        StrategyBrand brand,
        IPositionRepository positionRepository,
        ISignalLogRepository signalLogRepository,
        IHubContext<PositionHub> hub,
        IClock clock,
        ILogger<SudarshanTracker> logger)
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

    public async Task OnReversalConfirmedAsync(SudarshanSignal signal, CancellationToken ct)
    {
        if (!_options.Enabled) return;

        if (_active is { IsOpen: true })
        {
            await LogSignalAsync(signal, false, null, "A liquidity-sweep position is already open", ct);
            return;
        }

        var today = AlgoData.Models.MarketTime.DateOf(signal.ConfirmedAtCandleTime);
        if (!_profile.EntryAllowed(DateTimeOffset.UtcNow))
        {
            _logger.LogInformation("{Brand}: sweep outside the {Index} entry window ({Window}) -- not traded.", _brand.Name, _profile.Name, _profile.EntryWindowText);
            await LogSignalAsync(signal, false, null, $"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})", ct);
            return;
        }

        var (opened, consecutiveLosses) = await _positionRepository.GetReversalDayStatsAsync(today, ct, _target.Underlying);
        if (opened >= _options.MaxTradesPerDay)
        {
            await LogSignalAsync(signal, false, null, $"Daily limit of {_options.MaxTradesPerDay} liquidity-sweep trades reached", ct);
            return;
        }
        if (consecutiveLosses >= _options.MaxConsecutiveLosses)
        {
            await LogSignalAsync(signal, false, null, $"{consecutiveLosses} consecutive losses today -- liquidity-sweep trading stopped for the day", ct);
            return;
        }

        var instrument = await _instrumentResolver.ResolveForProfileAsync(_profile, signal.EntrySpot, OptionType.Call, today, ct);
        if (instrument is null)
        {
            await _telegram.SendWarningAsync($"{_target.Name} Liquidity sweep confirmed but could not resolve an ATM CE instrument. No position opened.", ct);
            await LogSignalAsync(signal, false, null, "Could not resolve an ATM option instrument", ct);
            return;
        }

        decimal entryPremium;
        try
        {
            entryPremium = await _restClient.GetLastTradedPriceAsync(instrument.InstrumentKey, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch entry LTP for liquidity-sweep instrument {Instrument}.", instrument.InstrumentKey);
            await _telegram.SendWarningAsync($"Liquidity sweep confirmed but could not fetch entry price for {instrument.TradingSymbol}. Position not opened.", ct);
            await LogSignalAsync(signal, false, null, "Entry LTP fetch failed", ct);
            return;
        }

        _active = new SudarshanPosition
        {
            Signal = signal,
            Instrument = instrument,
            LotSize = _profile.Quantity,
            EntryPremium = entryPremium,
            OpenedAt = DateTimeOffset.UtcNow,
            LastKnownPremium = entryPremium,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            StopLossSpot = signal.StopLossSpot,
            LastSpot = signal.EntrySpot,
            Mode = signal.HoldWithTrailing ? ReversalHoldMode.TrendHold : ReversalHoldMode.Ema21Target,
            EmaShort = signal.EmaShort,
            EmaLong = signal.EmaLong,
            PeakPremium = entryPremium,
            EntryCandleTime = signal.ConfirmedAtCandleTime
        };

        var dbId = await _positionRepository.SaveOpenedAsync(ToEntity(_active, entryPremium), ct);
        _active.Id = dbId;
        await LogSignalAsync(signal, dbId >= 0, dbId >= 0 ? dbId : null, dbId < 0 ? "Position DB write failed (see logs)" : null, ct);

        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await _telegram.SendReversalEntryAlertAsync(signal, instrument, entryPremium, _profile.Quantity, ct, _target.Name, _brand.Title);
        await BroadcastAsync(_active, "Open", null, ct);

        _logger.LogInformation("Virtual liquidity-sweep position opened: {Symbol} @ {Premium} ({Mode}).", instrument.TradingSymbol, entryPremium, _active.Mode);
    }

    /// <summary>
    /// Startup after a restart inside today's session: continue the trade that is still Open in the DB. The Nifty stop-loss, the trailing
    /// stop-loss and the peak premium are stored with the row. The hold mode is not stored: a trade whose trailing stop-loss has started is
    /// in TrendHold; otherwise it resumes as Ema21Target and the next closed candle decides again (close above EMA 21 / EMA 9 above EMA 21
    /// -> TrendHold). The EMA 21 target check stays idle until that candle has supplied the EMA values.
    /// </summary>
    public async Task RestoreAsync(SharedModels.PositionEntity row, CancellationToken ct)
    {
        if (_active is { IsOpen: true }) return;

        var last = row.LastKnownPremium > 0m ? row.LastKnownPremium : row.EntryPremium;
        var stopSpot = row.StopLossSpot ?? 0m;
        var signal = new SudarshanSignal(row.EntryTime, row.SpotAtEntry, stopSpot, row.BrokenLevel ?? 0m, 0m, 0m);
        var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike, OptionType.Call, row.Expiry);
        var trailing = row.StopLossPremium ?? 0m;

        _active = new SudarshanPosition
        {
            Id = row.Id,
            Signal = signal,
            Instrument = instrument,
            LotSize = row.LotSize,
            EntryPremium = row.EntryPremium,
            OpenedAt = row.EntryTime,
            LastKnownPremium = last,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            StopLossSpot = stopSpot,
            LastSpot = row.SpotAtEntry,
            Mode = trailing > 0m ? ReversalHoldMode.TrendHold : ReversalHoldMode.Ema21Target,
            PeakPremium = Math.Max(row.PeakPremium ?? 0m, Math.Max(row.EntryPremium, last)),
            TrailingStopPremium = trailing,
            EntryCandleTime = row.EntryTime
        };

        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await BroadcastAsync(_active, "Open", null, ct);
        await _telegram.SendStatusAsync($"{_target.Name} liquidity-sweep trade restored after the restart: {instrument.TradingSymbol} entry ₹{row.EntryPremium:N2}, {_target.Name} stop-loss {stopSpot:N2}.", ct);
        _logger.LogInformation("Liquidity sweep: restored {Symbol} (entry {Entry}, spot stop-loss {Stop}, mode {Mode}) after the restart.", instrument.TradingSymbol, row.EntryPremium, stopSpot, _active.Mode);
    }

    /// <summary>Index SPOT tick: the stop-loss and the "reached EMA 21" check are evaluated on every tick.</summary>
    public async Task OnSpotTick(decimal spot, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position) return;
        position.LastSpot = spot;

        if (spot <= position.StopLossSpot)
        {
            await CloseAsync(position, $"Stop-loss hit: {_target.Name} {spot:N2} reached the previous candle's low ({position.StopLossSpot:N2})", ct);
            return;
        }

        // EMA 9 below EMA 21: the trade is held until Nifty reaches (touches / nears) EMA 21.
        if (position.Mode == ReversalHoldMode.Ema21Target && !position.AtEma21Zone && position.EmaLong > 0
            && spot >= position.EmaLong - (decimal)_options.EmaTouchTolerancePoints)
        {
            if (!_options.WaitForCandleCloseAtEma)
            {
                await CloseAsync(position, $"Target: {_target.Name} {spot:N2} reached EMA {_options.EmaLongPeriod} ({position.EmaLong:N2})", ct);
                return;
            }

            position.AtEma21Zone = true;
            await _telegram.SendReversalNoteAsync(position,
                $"{_target.Name} <code>{spot:N2}</code> reached EMA {_options.EmaLongPeriod} <code>{position.EmaLong:N2}</code>.\n" +
                "Waiting for the 5-min candle close: a close above it keeps the trade (trailing stop-loss), otherwise it exits.", ct, _target.Name, _brand.Title);
            await BroadcastAsync(position, "Open", null, ct);
        }
    }

    /// <summary>Option tick: keeps the premium (and so the P&amp;L) fresh and runs the existing trailing stop-loss in TrendHold.</summary>
    public async Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Instrument.InstrumentKey != tick.InstrumentKey)
            return;

        position.LastTickAt = DateTimeOffset.UtcNow;
        position.LastKnownPremium = tick.LastTradedPrice;
        if (tick.LastTradedPrice > position.PeakPremium) position.PeakPremium = tick.LastTradedPrice;

        if (position.Mode == ReversalHoldMode.TrendHold)
        {
            // The app's existing step-trailing rule (premium points). It stays out of the way until the premium has gained one
            // step, so until then only the previous-candle-low stop-loss (a Nifty level) applies.
            var trail = TrailingParams.From(_options);
            if (TrailingStop.IsTrailing(position.EntryPremium, position.PeakPremium, trail))
            {
                var sl = TrailingStop.Compute(position.EntryPremium, position.PeakPremium, trail);
                if (sl > position.TrailingStopPremium)
                {
                    position.TrailingStopPremium = sl;
                    await _positionRepository.UpdateStopLossAsync(position.Id, sl, position.StopLossSpot, ct);
                    await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
                }
            }

            if (position.TrailingActive && tick.LastTradedPrice <= position.TrailingStopPremium)
            {
                await CloseAsync(position, $"Trailing stop-loss hit (premium {position.TrailingStopPremium:N2})", ct);
                return;
            }
        }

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
        await CheckFeedAsync(position, ct);      // silent option feed -> re-subscribe and fall back to REST candles
        if (!position.IsOpen) return;
        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) return;

        await _telegram.SendReversalPositionUpdateAsync(position, ct, _target.Name, _brand.Title);
        await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
        await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
        position.LastUpdateSentAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Safety net for the OPTION feed: if no tick arrived for 20s, re-send the subscription and take the latest 5-min candle close from REST
    /// as the premium (so P&amp;L and the premium trailing stop never freeze). The spot stop-loss runs on the index feed and is unaffected.
    /// </summary>
    private async Task CheckFeedAsync(SudarshanPosition position, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - position.LastTickAt < TimeSpan.FromSeconds(20) || now - position.LastFeedCheckAt < TimeSpan.FromSeconds(20)) return;
        position.LastFeedCheckAt = now;
        _logger.LogWarning("{Brand}: no option tick for {Key} in {Sec:N0}s - re-subscribing and using REST candles.", _brand.Name, position.Instrument.InstrumentKey, (now - position.LastTickAt).TotalSeconds);
        try
        {
            await _webSocketClient.SubscribeAsync(position.Instrument.InstrumentKey, ct);
            var candles = await _restClient.GetIntraday5MinCandlesAsync(position.Instrument.InstrumentKey, ct);
            var last = candles.OrderBy(c => c.OpenTime).LastOrDefault();
            if (last is null || last.Close <= 0) return;
            position.LastKnownPremium = last.Close;
            if (last.High > position.PeakPremium) position.PeakPremium = last.High;
            if (position.Mode == ReversalHoldMode.TrendHold && position.TrailingActive && position.LastKnownPremium <= position.TrailingStopPremium)
            {
                await CloseAsync(position, $"Trailing stop-loss hit (premium {position.TrailingStopPremium:N2}) -- detected from REST candles, live feed was silent", ct);
                return;
            }
            await BroadcastAsync(position, "Open", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Brand}: feed fallback failed.", _brand.Name);
        }
    }

    /// <summary>Called after every closed 5-min candle with the EMA values the signal engine has just updated.</summary>
    public async Task OnCandleClosedAsync(DateTimeOffset candleTime, decimal candleClose, decimal emaShort, decimal emaLong, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position) return;

        var cutoff = TimeOfDay.Parse(_profile.ForceExitTime);
        if (TimeOfDay.Of(candleTime) >= cutoff)
        {
            await CloseAsync(position, $"Intraday cutoff reached ({_profile.ForceExitTime}) -- trades are never carried overnight", ct);
            return;
        }

        // The entry candle itself is not evaluated again; the rules below start from the next candle.
        if (candleTime > position.EntryCandleTime)
        {
            position.EmaShort = emaShort;
            position.EmaLong = emaLong;

            if (position.Mode == ReversalHoldMode.Ema21Target)
            {
                if (candleClose > emaLong || emaShort >= emaLong)
                {
                    // Price closed above EMA 21 (or EMA 9 crossed above it): no longer a short bounce -- hold long, trail the stop-loss.
                    position.Mode = ReversalHoldMode.TrendHold;
                    position.AtEma21Zone = false;
                    await _telegram.SendReversalNoteAsync(position,
                        $"{_target.Name} closed above EMA {_options.EmaLongPeriod} <code>{emaLong:N2}</code> (candle close <code>{candleClose:N2}</code>).\n" +
                        "Holding the long trade with the trailing stop-loss; no fixed target.", ct, _target.Name, _brand.Title);
                    await BroadcastAsync(position, "Open", null, ct);
                }
                else if (position.AtEma21Zone)
                {
                    await CloseAsync(position, $"Target: {_target.Name} reached EMA {_options.EmaLongPeriod} ({emaLong:N2}) but the candle closed below it ({candleClose:N2})", ct);
                    return;
                }
            }
        }

        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt >= TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes))
        {
            await _telegram.SendReversalPositionUpdateAsync(position, ct, _target.Name, _brand.Title);
            await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
            await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
            await BroadcastAsync(position, "Open", null, ct);
            position.LastUpdateSentAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task CloseAsync(SudarshanPosition position, string reason, CancellationToken ct)
    {
        if (!position.IsOpen) return;
        position.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendReversalExitAlertAsync(position, reason, ct, _target.Name, _brand.Title);
        await _webSocketClient.UnsubscribeAsync(position.Instrument.InstrumentKey, ct);
        await _positionRepository.CloseAsync(position.Id, position.LastKnownPremium, exitTime, reason, position.PnlRupees, position.PnlPercent, ct);
        await BroadcastAsync(position, "Closed", reason, ct);

        _logger.LogInformation("Virtual liquidity-sweep position closed. Reason: {Reason}. P&L: {Pnl:N2} ({PnlPct:N1}%)", reason, position.PnlRupees, position.PnlPercent);
    }

    public async Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        if (_active is { IsOpen: true } position)
            await CloseAsync(position, "Market closed for the day", ct);
    }

    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Id != id)
            return false;

        await CloseAsync(position, "Manually closed from Dashboard", ct);
        return true;
    }

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot()
    {
        if (_active is not { IsOpen: true } position)
            return Enumerable.Empty<PositionUpdateDto>();
        return new[] { ToDto(position, "Open", null) };
    }

    private PositionUpdateDto ToDto(SudarshanPosition p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: "Reversal",   // stored/filtered under this key; shown as "Liquidity sweep (CE)"
        Direction: "Bullish",
        Leg: null,
        TradingSymbol: p.Instrument.TradingSymbol,
        Strike: p.Instrument.Strike,
        OptionType: "CE",
        Expiry: p.Instrument.Expiry,
        EntryPremium: p.EntryPremium,
        EntryTime: p.OpenedAt,
        CurrentPremium: p.LastKnownPremium,
        PnlRupees: p.PnlRupees,
        PnlPercent: p.PnlPercent,
        Status: status,
        ExitReason: exitReason,
        StopLossPremium: p.TrailingStopPremium,   // 0 until the trailing stop-loss has started; the Nifty-level stop-loss is StopLossSpot
        StopLossSpot: p.StopLossSpot,
        StopLossTrailing: p.TrailingActive,
        Underlying: _target.Underlying);

    private async Task BroadcastAsync(SudarshanPosition position, string status, string? exitReason, CancellationToken ct)
    {
        await PositionBroadcast.PublishAsync(_hub, ToDto(position, status, exitReason), _logger, ct);
    }

    private SharedModels.PositionEntity ToEntity(SudarshanPosition position, decimal entryPremium) => new()
    {
        Strategy = SharedModels.StrategyType.Reversal,
        Underlying = _target.Underlying,
        Direction = "Bullish",
        Leg = null,
        InstrumentKey = position.Instrument.InstrumentKey,
        TradingSymbol = position.Instrument.TradingSymbol,
        Strike = position.Instrument.Strike,
        OptionType = SharedModels.OptionType.CE,
        Expiry = position.Instrument.Expiry,
        LotSize = position.LotSize,
        SpotAtEntry = position.Signal.EntrySpot,
        EntryPremium = entryPremium,
        EntryTime = position.OpenedAt,
        BrokenLevel = position.Signal.SweepLowSpot,
        StopLossSpot = position.StopLossSpot,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = entryPremium,
        LastUpdateTime = position.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(SudarshanSignal signal, bool positionOpened, int? positionId, string? skipReason, CancellationToken ct)
    {
        var entry = new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.Reversal,
            Underlying = _target.Underlying,
            Direction = "Bullish",
            SignalTime = signal.ConfirmedAtCandleTime,
            SpotPrice = signal.EntrySpot,
            BrokenLevel = signal.SweepLowSpot,
            IsCatchUp = false,
            PositionOpened = positionOpened,
            PositionId = positionId,
            SkipReason = skipReason,
            CreatedAt = _clock.UtcNow
        };
        await _signalLogRepository.LogAsync(entry, ct);
    }
}
using AlgoWorker.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Trishul;

/// <summary>
/// Virtual position lifecycle of TRISHUL (EMA 9 + MACD + RSI). One position per index at a time; ATM CE (bullish) / PE (bearish).
///   initial stop-loss : low of the previous COMPLETED 5-min candle of the chosen option (trade rejected if it is at / above the entry price)
///   trailing          : starting with the VERY NEXT completed option candle after the entry, if it CLOSES above the option's EMA 9, its low becomes the new stop-loss
///                       when higher than the active one; the stop-loss never moves down
///   exits             : option price touches the active stop-loss (checked on every tick) | the opposite MACD crossover on a
///                       completed index candle | the force-exit time. No fixed target. No automatic reversal.
/// </summary>
public sealed class TrishulTracker
{
    private readonly OptionInstrumentResolver _instrumentResolver;
    private readonly UpstoxRestClient _restClient;
    private readonly UpstoxWebSocketClient _webSocketClient;
    private readonly TelegramAlertService _telegram;
    private readonly TrishulOptions _options;
    private readonly GlobalOptions _global;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly IPositionRepository _positionRepository;
    private readonly ISignalLogRepository _signalLogRepository;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger<TrishulTracker> _logger;
    private readonly SemaphoreSlim _trailLock = new(1, 1);

    private TrishulPosition? _active;
    private DateTimeOffset _lastEntryCandle;   // the same MACD crossover candle never opens two trades

    public TrishulTracker(
        OptionInstrumentResolver instrumentResolver, UpstoxRestClient restClient, UpstoxWebSocketClient webSocketClient,
        TelegramAlertService telegram, IOptions<TrishulOptions> options, IOptions<GlobalOptions> global,
        IndexProfile profile, StrategyBrand brand, IPositionRepository positionRepository, ISignalLogRepository signalLogRepository,
        IHubContext<PositionHub> hub, IClock clock, ILogger<TrishulTracker> logger)
    {
        _instrumentResolver = instrumentResolver; _restClient = restClient; _webSocketClient = webSocketClient; _telegram = telegram;
        _options = options.Value; _global = global.Value; _profile = profile; _brand = brand;
        _positionRepository = positionRepository; _signalLogRepository = signalLogRepository; _hub = hub; _clock = clock; _logger = logger;
    }

    // ------------------------------------------------------------------ candle close (exits first, then a possible entry)
    public async Task OnCandleClosedAsync(Candle candle, TrishulCandleResult result, CancellationToken ct)
    {
        var closedHere = false;
        if (_active is { IsOpen: true } position)
        {
            var cutoff = TimeOfDay.Parse(_profile.ForceExitTime);
            if (TimeOfDay.Of(candle.OpenTime.AddMinutes(5)) >= cutoff)   // the candle that CLOSES at the force-exit time
            {
                await CloseAsync(position, $"Intraday cutoff reached ({_profile.ForceExitTime}) -- trades are never carried overnight", ct);
                return;
            }

            await AdvanceTrailAsync(position, ct);
            if (!position.IsOpen) return;

            // the entry candle itself never exits the trade it opened
            if (candle.OpenTime > position.Signal.CandleOpenTime && (position.Bullish ? result.CrossDown : result.CrossUp))
            {
                await CloseAsync(position, $"MACD {(position.Bullish ? "bearish" : "bullish")} crossover on the {_profile.Name} 5-min candle ({candle.Close:N2})", ct);
                closedHere = true;
            }
            else if (DateTimeOffset.UtcNow - position.LastUpdateSentAt >= TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes))
            {
                await SendUpdateAsync(position, ct);
            }
        }

        if (result.Entry is { } signal)
        {
            if (closedHere && !_options.ReverseOnOppositeSignal)
            {
                await LogSignalAsync(signal, false, null, "Opposite signal closed the open trade on this candle -- no automatic reversal", ct);
                return;
            }
            await OnEntrySignalAsync(signal, ct);
        }
    }

    // ------------------------------------------------------------------ entry
    private async Task OnEntrySignalAsync(TrishulSignal signal, CancellationToken ct)
    {
        if (!_options.Enabled) return;
        if (signal.CandleOpenTime == _lastEntryCandle) return;   // duplicate protection
        _lastEntryCandle = signal.CandleOpenTime;

        var dir = signal.Bullish ? "bullish" : "bearish";
        if (_active is { IsOpen: true })
        {
            await LogSignalAsync(signal, false, null, "A position is already open", ct);
            return;
        }

        if (!_profile.EntryAllowed(DateTimeOffset.UtcNow))
        {
            await LogSignalAsync(signal, false, null, $"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})", ct);
            return;
        }

        var today = AlgoData.Models.MarketTime.DateOf(signal.CandleOpenTime);
        var (opened, losses) = await _positionRepository.GetDayStatsAsync(SharedModels.StrategyType.MacdRsi, today, ct, _profile.Underlying);
        if (opened >= _options.MaxTradesPerDay)
        {
            await LogSignalAsync(signal, false, null, $"Daily limit of {_options.MaxTradesPerDay} trades reached", ct);
            return;
        }
        if (losses >= _options.MaxConsecutiveLosses)
        {
            await LogSignalAsync(signal, false, null, $"{losses} consecutive losses today -- trading stopped for the day", ct);
            return;
        }

        var optionType = signal.Bullish ? OptionType.Call : OptionType.Put;
        var instrument = await _instrumentResolver.ResolveForProfileAsync(_profile, signal.Spot, optionType, today, ct);
        if (instrument is null)
        {
            await _telegram.SendWarningAsync($"{_brand.Name}: {dir} signal but could not resolve an ATM option. No position opened.", ct);
            await LogSignalAsync(signal, false, null, "Could not resolve an ATM option instrument", ct);
            return;
        }

        decimal entryPremium;
        List<Candle> optionCandles;
        try
        {
            entryPremium = await _restClient.GetLastTradedPriceAsync(instrument.InstrumentKey, ct);
            optionCandles = await _restClient.GetIntraday5MinCandlesAsync(instrument.InstrumentKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "{Brand}: could not fetch the entry price / candles of {Instrument}.", _brand.Name, instrument.InstrumentKey);
            await LogSignalAsync(signal, false, null, "Entry price or option candles unavailable", ct);
            return;
        }

        var nowIst = AlgoData.Models.MarketTime.ToIst(DateTimeOffset.UtcNow).DateTime;
        var previous = optionCandles
            .Where(c => AlgoData.Models.MarketTime.ToIst(c.OpenTime).DateTime.AddMinutes(5) <= nowIst)
            .OrderBy(c => c.OpenTime).LastOrDefault();
        if (previous is null)
        {
            await LogSignalAsync(signal, false, null, "No previous completed option candle for the stop-loss", ct);
            return;
        }
        var initialSl = previous.Low;
        if (initialSl >= entryPremium)
        {
            _logger.LogInformation("{Brand}: stop-loss {Sl} is at / above the entry price {Entry} -- trade rejected.", _brand.Name, initialSl, entryPremium);
            await LogSignalAsync(signal, false, null, $"Initial stop-loss ₹{initialSl:N2} is at or above the entry price ₹{entryPremium:N2}", ct);
            return;
        }

        _active = new TrishulPosition
        {
            Signal = signal,
            Instrument = instrument,
            LotSize = _profile.Quantity,
            EntryPremium = entryPremium,
            OpenedAt = DateTimeOffset.UtcNow,
            LastKnownPremium = entryPremium,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            PeakPremium = entryPremium,
            InitialStopLoss = initialSl,
            CurrentStopLoss = initialSl,
            LastProcessedCandleStart = FloorTo5(nowIst).AddMinutes(-5)
        };

        var dbId = await _positionRepository.SaveOpenedAsync(ToEntity(_active), ct);
        _active.Id = dbId;
        await LogSignalAsync(signal, dbId >= 0, dbId >= 0 ? dbId : null, dbId < 0 ? "Position DB write failed (see logs)" : null, ct);
        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await _telegram.SendMacdRsiEntryAlertAsync(signal, instrument, entryPremium, _profile.Quantity, initialSl, ct, _profile.Name, _brand.Title);
        await BroadcastAsync(_active, "Open", null, ct);
        _logger.LogInformation("{Brand}: virtual {Dir} position opened: {Symbol} @ {Premium}, stop-loss {Sl}.", _brand.Name, dir, instrument.TradingSymbol, entryPremium, initialSl);
    }

    // ------------------------------------------------------------------ restart
    public async Task RestoreAsync(SharedModels.PositionEntity row, CancellationToken ct)
    {
        if (_active is { IsOpen: true }) return;
        var bullish = row.OptionType == SharedModels.OptionType.CE;
        var signal = new TrishulSignal(bullish, row.EntryTime, row.SpotAtEntry, 0, 0, 0, 0);
        var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike, bullish ? OptionType.Call : OptionType.Put, row.Expiry);
        var sl = row.StopLossPremium is > 0m ? row.StopLossPremium.Value : Math.Round(row.EntryPremium * 0.9m, 2);
        if (row.StopLossPremium is not > 0m)
            _logger.LogWarning("{Brand}: restored position {Id} had no stored stop-loss; using 90% of the entry premium ({Sl}).", _brand.Name, row.Id, sl);
        var entryIst = AlgoData.Models.MarketTime.ToIst(row.EntryTime).DateTime;
        _active = new TrishulPosition
        {
            Id = row.Id,
            Signal = signal,
            Instrument = instrument,
            LotSize = row.LotSize,
            EntryPremium = row.EntryPremium,
            OpenedAt = row.EntryTime,
            LastKnownPremium = row.LastKnownPremium > 0m ? row.LastKnownPremium : row.EntryPremium,
            LastUpdateSentAt = DateTimeOffset.UtcNow,
            PeakPremium = Math.Max(row.PeakPremium ?? 0m, row.EntryPremium),
            InitialStopLoss = sl,
            CurrentStopLoss = sl,   // the trailing rule keeps raising it from here; candles missed while off are replayed
            LastProcessedCandleStart = FloorTo5(entryIst).AddMinutes(-5)
        };
        await _webSocketClient.SubscribeAsync(instrument.InstrumentKey, ct);
        await BroadcastAsync(_active, "Open", null, ct);
        await _telegram.SendStatusAsync($"{_brand.Name} trade restored after the restart: {instrument.TradingSymbol} entry ₹{row.EntryPremium:N2}, stop-loss ₹{sl:N2}.", ct);
        _logger.LogInformation("{Brand}: restored {Symbol} (entry {Entry}, stop-loss {Sl}) after the restart.", _brand.Name, instrument.TradingSymbol, row.EntryPremium, sl);
    }

    // ------------------------------------------------------------------ ticks / timers
    /// <summary>The stop-loss is watched on EVERY option tick, not only at candle close.</summary>
    public async Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Instrument.InstrumentKey != tick.InstrumentKey) return;
        position.LastTickAt = DateTimeOffset.UtcNow;
        position.LastKnownPremium = tick.LastTradedPrice;
        if (tick.LastTradedPrice > position.PeakPremium) position.PeakPremium = tick.LastTradedPrice;

        if (tick.LastTradedPrice <= position.CurrentStopLoss)
        {
            await CloseAsync(position, $"{(position.TrailingActive ? "Trailing stop-loss" : "Stop-loss")} hit at ₹{position.CurrentStopLoss:N2} (peak ₹{position.PeakPremium:N2})", ct);
            return;
        }
        if (DateTimeOffset.UtcNow - position.LastBroadcastAt >= TimeSpan.FromSeconds(1))
        {
            position.LastBroadcastAt = DateTimeOffset.UtcNow;
            await BroadcastAsync(position, "Open", null, ct);
        }
    }

    public async Task SendDueUpdatesAsync(CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position) return;
        await CheckFeedAsync(position, ct);      // silent feed -> re-subscribe and fall back to REST candles
        if (!position.IsOpen) return;
        await AdvanceTrailAsync(position, ct);   // the option candle may complete after the index candle did
        if (!position.IsOpen) return;
        if (DateTimeOffset.UtcNow - position.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) return;
        await SendUpdateAsync(position, ct);
    }

    /// <summary>
    /// Safety net: if no live tick for the open option arrived for 20s, re-send the subscription and take the latest 5-min candle close
    /// from REST as the premium, so the displayed price and the stop-loss check never freeze with the feed.
    /// </summary>
    private async Task CheckFeedAsync(TrishulPosition position, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - position.LastTickAt < TimeSpan.FromSeconds(20)) return;
        if (now - position.LastFeedCheckAt < TimeSpan.FromSeconds(20)) return;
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
            await CheckStopLossAsync(position, ct);
            if (position.IsOpen) await BroadcastAsync(position, "Open", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Brand}: feed fallback failed.", _brand.Name);
        }
    }

    private async Task CheckStopLossAsync(TrishulPosition position, CancellationToken ct)
    {
        if (!position.IsOpen || position.LastKnownPremium > position.CurrentStopLoss) return;
        await CloseAsync(position, $"{(position.TrailingActive ? "Trailing stop-loss" : "Stop-loss")} hit at ₹{position.CurrentStopLoss:N2} (peak ₹{position.PeakPremium:N2})", ct);
    }

    private async Task SendUpdateAsync(TrishulPosition position, CancellationToken ct)
    {
        await _telegram.SendMacdRsiUpdateAsync(position, ct, _profile.Name, _brand.Title);
        await _positionRepository.UpdateLivePremiumAsync(position.Id, position.LastKnownPremium, DateTimeOffset.UtcNow, ct);
        await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
        await BroadcastAsync(position, "Open", null, ct);
        position.LastUpdateSentAt = DateTimeOffset.UtcNow;
    }

    // ------------------------------------------------------------------ trailing stop-loss
    /// <summary>
    /// Feeds the option's newly COMPLETED 5-min candles into the trailing rule: a candle that closes above the option's EMA (period
    /// <see cref="TrishulOptions.OptionEmaPeriod"/>) proposes its low as the new stop-loss, which is taken only when higher than the active one.
    /// The EMA is built from all of today's completed option candles (it needs no history before the contract's first candle).
    /// </summary>
    private async Task AdvanceTrailAsync(TrishulPosition position, CancellationToken ct)
    {
        var nowIst = AlgoData.Models.MarketTime.ToIst(DateTimeOffset.UtcNow).DateTime;
        if (nowIst < position.LastProcessedCandleStart.AddMinutes(10)) return;                        // no newer candle can be complete yet
        if (DateTimeOffset.UtcNow - position.LastTrailCheckAt < TimeSpan.FromSeconds(20)) return;     // throttle REST calls
        if (!await _trailLock.WaitAsync(0, ct)) return;
        try
        {
            position.LastTrailCheckAt = DateTimeOffset.UtcNow;
            List<Candle> candles;
            try { candles = await _restClient.GetIntraday5MinCandlesAsync(position.Instrument.InstrumentKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "{Brand} trailing: could not fetch the 5-min candles of {Key}.", _brand.Name, position.Instrument.InstrumentKey);
                return;
            }

            var period = Math.Max(1, _options.OptionEmaPeriod);
            var k = 2.0 / (period + 1);
            double? ema = null; var changed = false;
            foreach (var c in candles.OrderBy(c => c.OpenTime))
            {
                var start = AlgoData.Models.MarketTime.ToIst(c.OpenTime).DateTime;
                if (start.AddMinutes(5) > nowIst) continue;                                           // still forming
                var close = (double)c.Close;
                ema = ema is null ? close : close * k + ema.Value * (1 - k);
                if (start <= position.LastProcessedCandleStart) continue;                              // already used
                position.LastProcessedCandleStart = start;
                if (c.High > position.PeakPremium) position.PeakPremium = c.High;
                if (close > ema.Value && c.Low > position.CurrentStopLoss)
                {
                    position.CurrentStopLoss = c.Low;
                    changed = true;
                    _logger.LogInformation("{Brand}: trailing stop-loss raised to ₹{Sl:N2} (option candle {Time} closed {Close:N2} above EMA{P} {Ema:N2}).",
                        _brand.Name, c.Low, start.ToString("HH:mm"), close, period, ema.Value);
                }
            }
            if (changed)
            {
                await _positionRepository.UpdateStopLossAsync(position.Id, position.CurrentStopLoss, null, ct);
                await _positionRepository.UpdatePeaksAsync(position.Id, position.PeakPremium, null, ct);
                await BroadcastAsync(position, "Open", null, ct);
                await CheckStopLossAsync(position, ct);   // the new stop may already be above the last known price
            }
        }
        finally { _trailLock.Release(); }
    }

    // ------------------------------------------------------------------ closing
    private async Task CloseAsync(TrishulPosition position, string reason, CancellationToken ct)
    {
        if (!position.IsOpen) return;
        position.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendMacdRsiExitAlertAsync(position, reason, ct, _profile.Name, _brand.Title);
        await _webSocketClient.UnsubscribeAsync(position.Instrument.InstrumentKey, ct);
        await _positionRepository.CloseAsync(position.Id, position.LastKnownPremium, exitTime, reason, position.PnlRupees, position.PnlPercent, ct);
        await BroadcastAsync(position, "Closed", reason, ct);
        _logger.LogInformation("{Brand}: position closed. Reason: {Reason}. P&L: {Pnl:N2} ({Pct:N1}%)", _brand.Name, reason, position.PnlRupees, position.PnlPercent);
    }

    public async Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        if (_active is { IsOpen: true } position) await CloseAsync(position, "Market closed for the day", ct);
    }

    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } position || position.Id != id) return false;
        await CloseAsync(position, "Manually closed from Dashboard", ct);
        return true;
    }

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() =>
        _active is { IsOpen: true } p ? new[] { ToDto(p, "Open", null) } : Enumerable.Empty<PositionUpdateDto>();

    // ------------------------------------------------------------------ persistence / dashboard
    private PositionUpdateDto ToDto(TrishulPosition p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: nameof(SharedModels.StrategyType.MacdRsi),
        Direction: p.Bullish ? "Up" : "Down",
        Leg: null,
        TradingSymbol: p.Instrument.TradingSymbol,
        Strike: p.Instrument.Strike,
        OptionType: p.Bullish ? "CE" : "PE",
        Expiry: p.Instrument.Expiry,
        EntryPremium: p.EntryPremium,
        EntryTime: p.OpenedAt,
        CurrentPremium: p.LastKnownPremium,
        PnlRupees: p.PnlRupees,
        PnlPercent: p.PnlPercent,
        Status: status,
        ExitReason: exitReason,
        StopLossPremium: p.CurrentStopLoss,
        StopLossTrailing: p.TrailingActive,
        Underlying: _profile.Underlying);

    private Task BroadcastAsync(TrishulPosition p, string status, string? exitReason, CancellationToken ct) =>
        PositionBroadcast.PublishAsync(_hub, ToDto(p, status, exitReason), _logger, ct);

    private SharedModels.PositionEntity ToEntity(TrishulPosition p) => new()
    {
        Strategy = SharedModels.StrategyType.MacdRsi,
        Underlying = _profile.Underlying,
        Direction = p.Bullish ? "Up" : "Down",
        Leg = null,
        InstrumentKey = p.Instrument.InstrumentKey,
        TradingSymbol = p.Instrument.TradingSymbol,
        Strike = p.Instrument.Strike,
        OptionType = p.Bullish ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = p.Instrument.Expiry,
        LotSize = p.LotSize,
        SpotAtEntry = p.Signal.Spot,
        EntryPremium = p.EntryPremium,
        EntryTime = p.OpenedAt,
        StopLossPremium = p.CurrentStopLoss,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = p.EntryPremium,
        LastUpdateTime = p.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(TrishulSignal signal, bool opened, int? positionId, string? skipReason, CancellationToken ct)
    {
        await _signalLogRepository.LogAsync(new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.MacdRsi,
            Underlying = _profile.Underlying,
            Direction = signal.Bullish ? "Up" : "Down",
            SignalTime = signal.CandleOpenTime,
            SpotPrice = signal.Spot,
            PositionOpened = opened,
            PositionId = positionId,
            SkipReason = skipReason,
            CreatedAt = _clock.UtcNow
        }, ct);
    }

    private static DateTime FloorTo5(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute - t.Minute % 5, 0);
}
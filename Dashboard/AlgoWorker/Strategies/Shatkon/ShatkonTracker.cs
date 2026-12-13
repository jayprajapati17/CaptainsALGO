using AlgoWorker.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Shatkon;

/// <summary>
/// Paper-position lifecycle of SHATKON. One position at a time; ATM / ITM CE (bullish) or PE (bearish), intraday only.
///   initial stop-loss : entry premium - InitialSlPoints
///   trailing          : SL = entry - 12 + 3 x floor((highest - entry) / 5); never moves down; updated on every option tick
///   exits             : stop-loss touched (every tick) | a COMPLETED option 5-min candle closes below its EMA 9 | (optional) index reaches the target |
///                       the force-exit time. Every step is logged.
/// </summary>
public sealed class ShatkonTracker
{
    private readonly UpstoxRestClient _rest;
    private readonly UpstoxWebSocketClient _ws;
    private readonly ExpiryProvider _expiries;
    private readonly TelegramAlertService _telegram;
    private readonly ShatkonOptions _o;
    private readonly GlobalOptions _global;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly IPositionRepository _positions;
    private readonly ISignalLogRepository _signalLog;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger<ShatkonTracker> _log;
    private readonly SemaphoreSlim _emaLock = new(1, 1);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ShatkonPosition? _active;
    private DateTimeOffset _lastSignalCandle;

    public ShatkonTracker(UpstoxRestClient rest, UpstoxWebSocketClient ws, ExpiryProvider expiries, TelegramAlertService telegram,
        IOptions<ShatkonOptions> options, IOptions<GlobalOptions> global, IndexProfile profile, StrategyBrand brand,
        IPositionRepository positions, ISignalLogRepository signalLog, IHubContext<PositionHub> hub, IClock clock, ILogger<ShatkonTracker> log)
    {
        _rest = rest; _ws = ws; _expiries = expiries; _telegram = telegram; _o = options.Value; _global = global.Value; _profile = profile; _brand = brand;
        _positions = positions; _signalLog = signalLog; _hub = hub; _clock = clock; _log = log;
    }

    /// <summary>The trailing stop for a given highest premium (the formula of the strategy document).</summary>
    public static decimal TrailingStop(decimal entry, decimal highest, double initialPoints, double trigger, double increment)
    {
        var initial = entry - (decimal)initialPoints;
        if (trigger <= 0) return initial;
        var steps = (int)Math.Floor((highest - entry) / (decimal)trigger);
        return Math.Max(initial, initial + steps * (decimal)increment);
    }

    // ================================================================== signal -> trade (or logged skip)
    public async Task OnSignalAsync(ShatkonSignal signal, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _log.LogInformation("[TRADE] Signal received: {Summary}", signal.Summary);
            async Task Skip(string reason)
            {
                _log.LogInformation("[TRADE] SKIPPED -- {Reason}", reason);
                await LogSignalAsync(signal, false, null, reason, ct);
            }

            if (signal.CandleOpenTime == _lastSignalCandle) { await Skip("Duplicate of a signal already handled for this candle"); return; }
            _lastSignalCandle = signal.CandleOpenTime;

            if (!_o.Enabled) { await Skip("Strategy is switched off in Settings"); return; }
            if (!_o.TradingEnabled) { await Skip("Signal-log mode (Shatkon:TradingEnabled is off) -- no paper trade opened"); return; }
            if (_active is { IsOpen: true }) { await Skip("A SHATKON position is already open"); return; }
            if (!_profile.EntryAllowed(DateTimeOffset.UtcNow)) { await Skip($"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})"); return; }

            var today = SharedModels.MarketTime.Today;
            var (opened, losses) = await _positions.GetDayStatsAsync(SharedModels.StrategyType.FibPivot, today, ct, _profile.Underlying);
            if (opened >= _o.MaxTradesPerDay) { await Skip($"Daily limit of {_o.MaxTradesPerDay} trades reached ({opened} opened today)"); return; }
            if (losses >= _o.MaxConsecutiveLosses) { await Skip($"{losses} consecutive losses today -- trading stopped for the day"); return; }
            _log.LogInformation("[TRADE] Day check ok: {Opened}/{Max} trades today, {Losses} consecutive loss(es).", opened, _o.MaxTradesPerDay, losses);

            // ---- contract: nearest tradable expiry (never today's expiring contract), ATM or N strikes ITM
            var expiry = await _expiries.ResolveTradableCurrentAsync(_profile.UnderlyingKey, today, ct);
            var step = _profile.StrikeStep;
            var atm = (int)(Math.Round(signal.Spot / step, MidpointRounding.AwayFromZero) * step);
            var depth = Math.Max(0, _o.ItmStrikes);
            var type = signal.Bullish ? OptionType.Call : OptionType.Put;
            var strike = signal.Bullish ? atm - depth * step : atm + depth * step;
            var instrument = await _rest.FindNearestStrikeContractAsync(_profile.UnderlyingKey, expiry, strike, type, ct);
            if (instrument is null) { await Skip($"No {(signal.Bullish ? "CE" : "PE")} contract found for strike {strike}, expiry {expiry:dd-MMM-yyyy}"); return; }
            _log.LogInformation("[TRADE] Contract: spot {Spot:N2} -> ATM {Atm}, {Depth} strike(s) ITM -> {Symbol} ({Key}), expiry {Expiry:dd-MMM-yyyy}.", signal.Spot, atm, depth, instrument.TradingSymbol, instrument.InstrumentKey, instrument.Expiry);

            decimal premium;
            try { premium = await _rest.GetLastTradedPriceAsync(instrument.InstrumentKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "[TRADE] Could not read the option price of {Key}.", instrument.InstrumentKey);
                await Skip("Option price unavailable");
                return;
            }
            if (premium <= 0) { await Skip("Option quote is empty (price 0) -- quote freshness / liquidity check failed"); return; }
            var sl = premium - (decimal)_o.InitialSlPoints;
            if (sl <= 0) { await Skip($"Premium ₹{premium:N2} is not above the {_o.InitialSlPoints:0.#}-point stop distance"); return; }

            var qty = _profile.Quantity;
            var now = DateTimeOffset.UtcNow;
            var nowIst = SharedModels.MarketTime.ToIst(now).DateTime;
            _active = new ShatkonPosition
            {
                Bullish = signal.Bullish, Setup = signal.Setup, SpotAtEntry = signal.Spot, TargetSpot = signal.TargetSpot,
                Instrument = instrument, Quantity = qty, EntryPremium = premium, OpenedAt = now,
                LastKnownPremium = premium, PeakPremium = premium, LastUpdateSentAt = now,
                InitialStopLoss = sl, CurrentStopLoss = sl,
                LastProcessedCandleStart = FloorTo5(nowIst).AddMinutes(-5)
            };
            _active.Id = await _positions.SaveOpenedAsync(ToEntity(_active), ct);
            await LogSignalAsync(signal, _active.Id >= 0, _active.Id >= 0 ? _active.Id : null, _active.Id < 0 ? "Position DB write failed (see logs)" : null, ct);
            await _ws.SubscribeAsync(instrument.InstrumentKey, ct);
            await _telegram.SendShatkonEntryAlertAsync(_brand.Title, signal.Bullish, _profile.Name, signal.Spot, now, instrument, premium, qty,
                sl, $"{signal.Setup}: {signal.Summary}", ct);
            await BroadcastAsync(_active, "Open", null, ct);
            _log.LogInformation("[TRADE] OPENED {Symbol} @ {Premium:N2}, qty {Qty}, stop {Sl:N2} (-{Pts:0.#}), reference target {Target:N2} (exit on target: {UseTarget}).",
                instrument.TradingSymbol, premium, qty, sl, _o.InitialSlPoints, signal.TargetSpot, _o.UseTargetExit ? "ON" : "off");
        }
        finally { _gate.Release(); }
    }

    // ================================================================== restart
    public async Task RestoreAsync(SharedModels.PositionEntity row, CancellationToken ct)
    {
        if (_active is { IsOpen: true }) return;
        var bullish = row.OptionType == SharedModels.OptionType.CE;
        var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike, bullish ? OptionType.Call : OptionType.Put, row.Expiry);
        var entry = row.EntryPremium;
        var peak = Math.Max(row.PeakPremium ?? 0m, entry);
        var computed = TrailingStop(entry, peak, _o.InitialSlPoints, _o.TrailTriggerPoints, _o.TrailIncrementPoints);
        var sl = Math.Max(row.StopLossPremium ?? 0m, computed);
        var entryIst = SharedModels.MarketTime.ToIst(row.EntryTime).DateTime;
        _active = new ShatkonPosition
        {
            Id = row.Id, Bullish = bullish, Setup = "restored", SpotAtEntry = row.SpotAtEntry, TargetSpot = 0m,
            Instrument = instrument, Quantity = row.LotSize, EntryPremium = entry, OpenedAt = row.EntryTime,
            LastKnownPremium = row.LastKnownPremium > 0m ? row.LastKnownPremium : entry, PeakPremium = peak, LastUpdateSentAt = DateTimeOffset.UtcNow,
            InitialStopLoss = entry - (decimal)_o.InitialSlPoints, CurrentStopLoss = sl,
            LastProcessedCandleStart = FloorTo5(entryIst).AddMinutes(-5)
        };
        await _ws.SubscribeAsync(instrument.InstrumentKey, ct);
        await BroadcastAsync(_active, "Open", null, ct);
        await _telegram.SendStatusAsync($"{_brand.Name} trade restored after the restart: {instrument.TradingSymbol} entry ₹{entry:N2}, stop-loss ₹{sl:N2}, peak ₹{peak:N2}. Index target exit is not available after a restart.", ct);
        _log.LogInformation("[RESTORE] {Symbol}: entry {Entry:N2}, peak {Peak:N2}, stop {Sl:N2}; option candles missed while off are replayed for the EMA exit.", instrument.TradingSymbol, entry, peak, sl);
    }

    // ================================================================== ticks
    public async Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } p || p.Instrument.InstrumentKey != tick.InstrumentKey) return;
        p.LastTickAt = DateTimeOffset.UtcNow;
        await ApplyPremiumAsync(p, tick.LastTradedPrice, ct);
    }

    /// <summary>Peak, trailing stop and stop-loss check for one new premium (live tick, or a REST fallback value).</summary>
    private async Task ApplyPremiumAsync(ShatkonPosition p, decimal premium, CancellationToken ct)
    {
        if (!p.IsOpen) return;
        p.LastKnownPremium = premium;
        if (premium > p.PeakPremium)
        {
            p.PeakPremium = premium;
            var trail = TrailingStop(p.EntryPremium, p.PeakPremium, _o.InitialSlPoints, _o.TrailTriggerPoints, _o.TrailIncrementPoints);
            if (trail > p.CurrentStopLoss)
            {
                _log.LogInformation("[TRAIL] Peak {Peak:N2} -> stop-loss raised {Old:N2} -> {New:N2} (entry {Entry:N2}).", p.PeakPremium, p.CurrentStopLoss, trail, p.EntryPremium);
                p.CurrentStopLoss = trail;
                await _positions.UpdateStopLossAsync(p.Id, trail, null, ct);
                await _positions.UpdatePeaksAsync(p.Id, p.PeakPremium, null, ct);
            }
        }
        if (premium <= p.CurrentStopLoss)
        {
            await CloseAsync(p, $"{(p.TrailingActive ? "Trailing stop-loss" : "Stop-loss")} hit at ₹{p.CurrentStopLoss:N2} (premium ₹{premium:N2}, peak ₹{p.PeakPremium:N2})", ct);
            return;
        }
        if (DateTimeOffset.UtcNow - p.LastBroadcastAt >= TimeSpan.FromSeconds(1))
        {
            p.LastBroadcastAt = DateTimeOffset.UtcNow;
            await BroadcastAsync(p, "Open", null, ct);
        }
    }

    /// <summary>Index tick: only used for the optional underlying-target exit.</summary>
    public async Task OnSpotTickAsync(decimal spot, CancellationToken ct)
    {
        if (!_o.UseTargetExit || _active is not { IsOpen: true } p || p.TargetSpot <= 0) return;
        if (p.Bullish ? spot >= p.TargetSpot : spot <= p.TargetSpot)
            await CloseAsync(p, $"Underlying target reached: {_profile.Name} {spot:N2} vs {p.TargetSpot:N2}", ct);
    }

    // ================================================================== index candle close / timers
    public async Task OnCandleClosedAsync(Candle candle, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } p) return;
        var cutoff = TimeOfDay.Parse(_profile.ForceExitTime);
        if (TimeOfDay.Of(candle.OpenTime.AddMinutes(5)) >= cutoff)
        {
            await CloseAsync(p, $"Intraday cutoff reached ({_profile.ForceExitTime}) -- trades are never carried overnight", ct);
            return;
        }
        await CheckOptionEmaExitAsync(p, ct);
    }

    public async Task SendDueUpdatesAsync(CancellationToken ct)
    {
        if (_active is not { IsOpen: true } p) return;
        await CheckFeedAsync(p, ct);
        if (!p.IsOpen) return;
        await CheckOptionEmaExitAsync(p, ct);   // the option candle may complete after the index candle did
        if (!p.IsOpen) return;
        if (DateTimeOffset.UtcNow - p.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) return;
        await _telegram.SendTradeUpdateAsync(_brand.Title, p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt,
            new[] { ("Stop-loss", $"₹{p.CurrentStopLoss:N2}" + (p.TrailingActive ? "  ▲ trailing" : "")), ("Peak", $"₹{p.PeakPremium:N2}") }, ct, _profile.Name);
        await _positions.UpdateLivePremiumAsync(p.Id, p.LastKnownPremium, DateTimeOffset.UtcNow, ct);
        await _positions.UpdatePeaksAsync(p.Id, p.PeakPremium, null, ct);
        await BroadcastAsync(p, "Open", null, ct);
        p.LastUpdateSentAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Silent feed (no tick for 20s): re-subscribe and take the latest REST 5-min candle as the premium, so the price and the stop never freeze.</summary>
    private async Task CheckFeedAsync(ShatkonPosition p, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - p.LastTickAt < TimeSpan.FromSeconds(20) || now - p.LastFeedCheckAt < TimeSpan.FromSeconds(20)) return;
        p.LastFeedCheckAt = now;
        _log.LogWarning("[FEED] No tick for {Key} in {Sec:N0}s -- re-subscribing and using REST candles.", p.Instrument.InstrumentKey, (now - p.LastTickAt).TotalSeconds);
        try
        {
            await _ws.SubscribeAsync(p.Instrument.InstrumentKey, ct);
            var last = (await _rest.GetIntraday5MinCandlesAsync(p.Instrument.InstrumentKey, ct)).OrderBy(c => c.OpenTime).LastOrDefault();
            if (last is null || last.Close <= 0) return;
            if (last.High > p.PeakPremium) await ApplyPremiumAsync(p, last.High, ct);
            if (p.IsOpen) await ApplyPremiumAsync(p, last.Close, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[FEED] Fallback failed.");
        }
    }

    /// <summary>A COMPLETED option 5-min candle (after the entry) closing below the option's EMA exits the trade.</summary>
    private async Task CheckOptionEmaExitAsync(ShatkonPosition p, CancellationToken ct)
    {
        var nowIst = SharedModels.MarketTime.ToIst(DateTimeOffset.UtcNow).DateTime;
        if (nowIst < p.LastProcessedCandleStart.AddMinutes(10)) return;
        if (DateTimeOffset.UtcNow - p.LastEmaCheckAt < TimeSpan.FromSeconds(20)) return;
        if (!await _emaLock.WaitAsync(0, ct)) return;
        try
        {
            p.LastEmaCheckAt = DateTimeOffset.UtcNow;
            List<Candle> candles;
            try { candles = await _rest.GetIntraday5MinCandlesAsync(p.Instrument.InstrumentKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "[EMA-EXIT] Could not fetch the option's 5-min candles.");
                return;
            }

            var period = Math.Max(1, _o.OptionEmaPeriod);
            var k = 2.0 / (period + 1);
            double? ema = null; var count = 0;
            foreach (var c in candles.OrderBy(c => c.OpenTime))
            {
                var start = SharedModels.MarketTime.ToIst(c.OpenTime).DateTime;
                if (start.AddMinutes(5) > nowIst) continue;   // still forming
                var close = (double)c.Close;
                ema = ema is null ? close : close * k + ema.Value * (1 - k);
                count++;
                if (start <= p.LastProcessedCandleStart) continue;
                p.LastProcessedCandleStart = start;
                if (c.High > p.PeakPremium) await ApplyPremiumAsync(p, c.High, ct);
                if (!p.IsOpen) return;
                var armed = count >= _o.OptionEmaMinCandles;
                _log.LogInformation("[EMA-EXIT] Option candle {Time} closed {Close:N2}, EMA{P} {Ema:N2} ({N} candle(s) today) -> {Result}",
                    start.ToString("HH:mm"), close, period, ema.Value, count,
                    !armed ? $"EMA exit not armed yet (needs {_o.OptionEmaMinCandles} candles)" : close < ema.Value ? "CLOSED BELOW EMA -> EXIT" : "above EMA, hold");
                if (armed && close < ema.Value)
                {
                    await ApplyPremiumAsync(p, c.Close, ct);
                    if (p.IsOpen)
                        await CloseAsync(p, $"Option candle {start:HH:mm} closed ₹{close:N2} below its EMA {period} ({ema.Value:N2})", ct);
                    return;
                }
            }
        }
        finally { _emaLock.Release(); }
    }

    // ================================================================== closing
    private async Task CloseAsync(ShatkonPosition p, string reason, CancellationToken ct)
    {
        if (!p.IsOpen) return;
        p.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendTradeExitAsync(_brand.Title, p.Instrument, reason, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt, ct, _profile.Name);
        await _ws.UnsubscribeAsync(p.Instrument.InstrumentKey, ct);
        await _positions.CloseAsync(p.Id, p.LastKnownPremium, exitTime, reason, p.PnlRupees, p.PnlPercent, ct);
        await BroadcastAsync(p, "Closed", reason, ct);
        _log.LogInformation("[EXIT] Closed. Reason: {Reason}. P&L {Pnl:N2} ({Pct:N1}%), peak {Peak:N2}.", reason, p.PnlRupees, p.PnlPercent, p.PeakPremium);
    }

    public async Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        if (_active is { IsOpen: true } p) await CloseAsync(p, "Market closed for the day", ct);
    }

    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        if (_active is not { IsOpen: true } p || p.Id != id) return false;
        await CloseAsync(p, "Manually closed from Dashboard", ct);
        return true;
    }

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() =>
        _active is { IsOpen: true } p ? new[] { ToDto(p, "Open", null) } : Enumerable.Empty<PositionUpdateDto>();

    // ================================================================== persistence / dashboard
    private PositionUpdateDto ToDto(ShatkonPosition p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: nameof(SharedModels.StrategyType.FibPivot),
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

    private Task BroadcastAsync(ShatkonPosition p, string status, string? exitReason, CancellationToken ct) =>
        PositionBroadcast.PublishAsync(_hub, ToDto(p, status, exitReason), _log, ct);

    private SharedModels.PositionEntity ToEntity(ShatkonPosition p) => new()
    {
        Strategy = SharedModels.StrategyType.FibPivot,
        Underlying = _profile.Underlying,
        Direction = p.Bullish ? "Up" : "Down",
        Leg = null,
        InstrumentKey = p.Instrument.InstrumentKey,
        TradingSymbol = p.Instrument.TradingSymbol,
        Strike = p.Instrument.Strike,
        OptionType = p.Bullish ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = p.Instrument.Expiry,
        LotSize = p.Quantity,
        SpotAtEntry = p.SpotAtEntry,
        EntryPremium = p.EntryPremium,
        EntryTime = p.OpenedAt,
        StopLossPremium = p.CurrentStopLoss,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = p.EntryPremium,
        LastUpdateTime = p.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(ShatkonSignal s, bool opened, int? positionId, string? skipReason, CancellationToken ct)
    {
        var text = skipReason is null ? null : $"[{s.Setup}] {skipReason}";
        if (text is { Length: > 480 }) text = text[..480];
        await _signalLog.LogAsync(new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.FibPivot,
            Underlying = _profile.Underlying,
            Direction = s.Bullish ? "Up" : "Down",
            SignalTime = s.CandleOpenTime,
            SpotPrice = s.Spot,
            BrokenLevel = s.LevelValue,
            PositionOpened = opened,
            PositionId = positionId,
            SkipReason = text,
            CreatedAt = _clock.UtcNow
        }, ct);
    }

    private static DateTime FloorTo5(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute - t.Minute % 5, 0);
}

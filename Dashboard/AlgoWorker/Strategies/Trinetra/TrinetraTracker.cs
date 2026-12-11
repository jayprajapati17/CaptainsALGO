using AlgoWorker.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// Paper-position lifecycle of TRINETRA. One trade at a time; next-week ATM CE (bullish) / PE (bearish). Stop-loss and targets are Nifty levels checked on every
/// index tick. Positions are CARRIED over the night: there is no force-exit at 15:15 and nothing is closed at the market close. A carried trade ends at its
/// stop, its targets, after the maximum number of sessions, or on the day before the option expires. Every step is logged.
/// </summary>
public sealed class TrinetraTracker
{
    private readonly UpstoxRestClient _rest;
    private readonly UpstoxWebSocketClient _ws;
    private readonly ExpiryProvider _expiries;
    private readonly TelegramAlertService _telegram;
    private readonly TrinetraOptions _o;
    private readonly GlobalOptions _global;
    private readonly IndexProfile _profile;
    private readonly StrategyBrand _brand;
    private readonly TrinetraEngine _engine;
    private readonly IPositionRepository _positions;
    private readonly ISignalLogRepository _signalLog;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger<TrinetraTracker> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<TrinetraLeg> _legs = new();
    private decimal _lastSpot;

    public TrinetraTracker(UpstoxRestClient rest, UpstoxWebSocketClient ws, ExpiryProvider expiries, TelegramAlertService telegram,
        IOptions<TrinetraOptions> options, IOptions<GlobalOptions> global, IndexProfile profile, StrategyBrand brand, TrinetraEngine engine,
        IPositionRepository positions, ISignalLogRepository signalLog, IHubContext<PositionHub> hub, IClock clock, ILogger<TrinetraTracker> log)
    {
        _rest = rest; _ws = ws; _expiries = expiries; _telegram = telegram; _o = options.Value; _global = global.Value; _profile = profile; _brand = brand;
        _engine = engine; _positions = positions; _signalLog = signalLog; _hub = hub; _clock = clock; _log = log;
    }

    private IEnumerable<TrinetraLeg> Open => _legs.Where(l => l.IsOpen);

    // ================================================================== a trigger fired: take the trade (or log why not)
    public async Task OnTradeAsync(TrinetraTrade trade, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var dir = trade.Bullish ? "bullish" : "bearish";
            _log.LogInformation("[TRADE] Signal received: {Summary}", trade.Summary);

            async Task Skip(string reason)
            {
                _log.LogInformation("[TRADE] SKIPPED -- {Reason}", reason);
                await LogSignalAsync(trade, false, null, reason, ct);
            }

            if (!_o.Enabled) { await Skip("Strategy is switched off in Settings"); return; }
            if (!_o.TradingEnabled) { await Skip("Signal-log mode (Trinetra:TradingEnabled is off) -- no paper trade opened"); return; }
            if (Open.Any()) { await Skip("A TRINETRA position is already open"); return; }
            if (!_profile.EntryAllowed(DateTimeOffset.UtcNow)) { await Skip($"Outside the {_profile.Name} entry window ({_profile.EntryWindowText})"); return; }

            var today = SharedModels.MarketTime.Today;
            var (opened, _) = await _positions.GetDayStatsAsync(SharedModels.StrategyType.Sweep3Tf, today, ct, _profile.Underlying);
            if (opened >= _o.MaxTradesPerDay) { await Skip($"Daily limit of {_o.MaxTradesPerDay} trades reached ({opened} opened today)"); return; }
            var pnlToday = await _positions.GetDayRealizedPnlAsync(SharedModels.StrategyType.Sweep3Tf, today, ct, _profile.Underlying);
            if (pnlToday <= -(decimal)_o.DailyLossLimitRupees) { await Skip($"Daily loss limit reached: realised {pnlToday:N0} today (limit -{_o.DailyLossLimitRupees:N0})"); return; }
            _log.LogInformation("[TRADE] Day check ok: {Opened}/{Max} trades today, realised P&L today {Pnl:N0}.", opened, _o.MaxTradesPerDay, pnlToday);

            // ---- next-week expiry
            var expiries = await _expiries.GetExpiriesAsync(_profile.UnderlyingKey, ct);
            var thisWeek = MondayOf(today);
            var expiry = expiries.Where(d => MondayOf(d) > thisWeek).OrderBy(d => d).Select(d => (DateOnly?)d).FirstOrDefault();
            _log.LogInformation("[TRADE] Listed expiries: {List}. This week starts {Week:dd-MMM}; next-week expiry = {Expiry}.",
                string.Join(", ", expiries.Take(6).Select(e => e.ToString("dd-MMM ddd"))), thisWeek, expiry?.ToString("dd-MMM-yyyy ddd") ?? "NONE");
            if (expiry is null) { await Skip("Next-week expiry is not listed in the instrument master -- not substituting the current week"); return; }

            // ---- ATM contract
            var step = _profile.StrikeStep;
            var strike = (int)(Math.Round(trade.EntrySpot / step, MidpointRounding.AwayFromZero) * step);
            var type = trade.Bullish ? OptionType.Call : OptionType.Put;
            var instrument = await _rest.FindNearestStrikeContractAsync(_profile.UnderlyingKey, expiry.Value, strike, type, ct);
            if (instrument is null) { await Skip($"No {(trade.Bullish ? "CE" : "PE")} contract found for strike {strike}, expiry {expiry:dd-MMM-yyyy}"); return; }
            _log.LogInformation("[TRADE] Contract: spot {Spot:N2} -> ATM strike {Strike}; {Symbol} ({Key}), expiry {Expiry:dd-MMM-yyyy}.", trade.EntrySpot, strike, instrument.TradingSymbol, instrument.InstrumentKey, instrument.Expiry);

            decimal premium;
            try { premium = await _rest.GetLastTradedPriceAsync(instrument.InstrumentKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "[TRADE] Could not read the option price of {Key}.", instrument.InstrumentKey);
                await Skip("Option price unavailable");
                return;
            }
            if (premium <= 0) { await Skip("Option quote is empty (price 0) -- quote freshness / liquidity check failed"); return; }

            // ---- size by risk
            var lotSize = _profile.LotSize;
            var lossPerLot = trade.RiskPoints * (decimal)_o.AssumedDelta * lotSize;
            var maxLots = lossPerLot <= 0 ? 0 : (int)Math.Floor((decimal)_o.MaxRiskRupees / lossPerLot);
            _log.LogInformation("[TRADE] Sizing: index risk {Risk:N2} pts x delta {Delta:N2} x lot size {Lot} = ₹{Loss:N0} loss per lot; budget ₹{Budget:N0} -> {Lots} lot(s) allowed.",
                trade.RiskPoints, _o.AssumedDelta, lotSize, lossPerLot, _o.MaxRiskRupees, maxLots);
            if (maxLots < 1) { await Skip($"Stop is too wide for the risk budget: one lot risks about ₹{lossPerLot:N0} (budget ₹{_o.MaxRiskRupees:N0})"); return; }
            var lots = Math.Min(maxLots, IndexProfile.MaxLots);

            var firstLots = 0;
            if (lots >= 2)
            {
                firstLots = Math.Max(1, (int)Math.Floor(lots * _o.PartialExitPercent / 100.0));
                if (firstLots >= lots) firstLots = lots - 1;
            }
            _log.LogInformation("[TRADE] Plan: {Lots} lot(s) = {Qty} qty. {Split}", lots, lots * lotSize,
                firstLots > 0 ? $"Leg 1: {firstLots} lot(s) exit at T1 {trade.Target1Spot:N2}; leg 2: {lots - firstLots} lot(s) exit at T2 {trade.Target2Spot:N2} with the stop moved to cost after T1."
                              : $"Single lot: the whole position exits at T1 {trade.Target1Spot:N2} (a lot cannot be split).");

            var now = DateTimeOffset.UtcNow;
            var legs = new List<TrinetraLeg>();
            if (firstLots > 0)
            {
                legs.Add(NewLeg(trade, instrument, premium, firstLots * lotSize, now, trade.Target1Spot, true));
                legs.Add(NewLeg(trade, instrument, premium, (lots - firstLots) * lotSize, now.AddSeconds(1), trade.Target2Spot, false));   // +1s keeps the two rows apart on the Live page
            }
            else legs.Add(NewLeg(trade, instrument, premium, lots * lotSize, now, trade.Target1Spot, true));

            foreach (var leg in legs)
            {
                leg.Id = await _positions.SaveOpenedAsync(ToEntity(leg), ct);
                _legs.Add(leg);
                _log.LogInformation("[TRADE] Leg saved: PositionId {Id}, {Qty} qty, target {Target:N2}, stop {Stop:N2}.", leg.Id, leg.Quantity, leg.TargetSpot, leg.StopSpot);
            }
            await LogSignalAsync(trade, true, legs[0].Id >= 0 ? legs[0].Id : null, null, ct);
            await _ws.SubscribeAsync(instrument.InstrumentKey, ct);

            var totalQty = legs.Sum(l => l.Quantity);
            await _telegram.SendTrinetraEntryAlertAsync(_brand.Title, trade.Bullish, _profile.Name, trade.EntrySpot, now, instrument, premium, totalQty,
                $"{_profile.Name} {(trade.Bullish ? "≤" : "≥")} {trade.StopSpot:N2}  ({trade.RiskPoints:N1} pts)",
                firstLots > 0 ? $"T1 {trade.Target1Spot:N2} ({firstLots} lot)  ·  T2 {trade.Target2Spot:N2} ({lots - firstLots} lot)" : $"T1 {trade.Target1Spot:N2} (full exit)",
                $"3-timeframe {dir} liquidity sweep: setup #{trade.SetupId}, entry from the OB+FVG zone {trade.Zone.Low:N2}-{trade.Zone.High:N2}.", ct);
            foreach (var leg in legs) await BroadcastAsync(leg, "Open", null, ct);
            _log.LogInformation("[TRADE] OPENED {Dir} {Symbol} @ {Premium:N2}, {Qty} qty, stop {Stop:N2}, T1 {T1:N2}, T2 {T2:N2}. Carried overnight until stop / target / {Max} sessions / the day before expiry {Expiry:dd-MMM}.",
                dir, instrument.TradingSymbol, premium, totalQty, trade.StopSpot, trade.Target1Spot, trade.Target2Spot, _o.MaxHoldingSessions, instrument.Expiry);
        }
        finally { _gate.Release(); }
    }

    private TrinetraLeg NewLeg(TrinetraTrade trade, OptionInstrument instrument, decimal premium, int qty, DateTimeOffset at, decimal target, bool first) => new()
    {
        Bullish = trade.Bullish,
        Instrument = instrument,
        Quantity = qty,
        EntryPremium = premium,
        OpenedAt = at,
        EntrySpot = trade.EntrySpot,
        StopSpot = trade.StopSpot,
        TargetSpot = target,
        IsFirstTargetLeg = first,
        LastPremium = premium,
        PeakPremium = premium
    };

    // ================================================================== index tick: stop and targets
    public async Task OnSpotTickAsync(decimal spot, CancellationToken ct)
    {
        _lastSpot = spot;
        if (!_legs.Any(l => l.IsOpen)) return;
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var leg in Open.ToList())
            {
                if (!leg.IsOpen) continue;
                var stopHit = leg.Bullish ? spot <= leg.StopSpot : spot >= leg.StopSpot;
                if (!stopHit) continue;
                var what = leg.BreakevenMoved ? "Breakeven stop" : "Stop-loss";
                _log.LogInformation("[EXIT] {What} touched: {Index} {Spot:N2} vs {Stop:N2} (leg {Id}).", what, _profile.Name, spot, leg.StopSpot, leg.Id);
                await CloseLegAsync(leg, $"{what} hit: {_profile.Name} {spot:N2} reached {leg.StopSpot:N2}", ct);
            }

            foreach (var leg in Open.ToList())
            {
                if (!leg.IsOpen) continue;
                var targetHit = leg.Bullish ? spot >= leg.TargetSpot : spot <= leg.TargetSpot;
                if (!targetHit) continue;
                _log.LogInformation("[EXIT] Target touched: {Index} {Spot:N2} vs {Target:N2} (leg {Id}).", _profile.Name, spot, leg.TargetSpot, leg.Id);
                await CloseLegAsync(leg, $"Target hit: {_profile.Name} {spot:N2} reached {leg.TargetSpot:N2}", ct);
                if (leg.IsFirstTargetLeg) await MoveStopToCostAsync(ct);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task MoveStopToCostAsync(CancellationToken ct)
    {
        foreach (var other in Open.Where(l => !l.BreakevenMoved).ToList())
        {
            var be = other.Bullish ? other.EntrySpot + (decimal)_o.BreakevenCostPoints : other.EntrySpot - (decimal)_o.BreakevenCostPoints;
            if (other.Bullish ? be <= other.StopSpot : be >= other.StopSpot) continue;   // never loosen a stop
            _log.LogInformation("[STOP] Leg {Id}: stop moved {Old:N2} -> {New:N2} (entry {Entry:N2} {Sign} {Cost:N1} cost cover) after target 1.", other.Id, other.StopSpot, be, other.EntrySpot, other.Bullish ? "+" : "-", _o.BreakevenCostPoints);
            other.StopSpot = be;
            other.BreakevenMoved = true;
            await _positions.UpdateStopLossAsync(other.Id, null, be, ct);
            await BroadcastAsync(other, "Open", null, ct);
        }
    }

    // ================================================================== option tick: premium
    public Task OnOptionTick(MarketTick tick, CancellationToken ct)
    {
        foreach (var leg in Open)
        {
            if (leg.Instrument.InstrumentKey != tick.InstrumentKey) continue;
            leg.LastTickAt = DateTimeOffset.UtcNow;
            leg.LastPremium = tick.LastTradedPrice;
            if (tick.LastTradedPrice > leg.PeakPremium) leg.PeakPremium = tick.LastTradedPrice;
            if (DateTimeOffset.UtcNow - leg.LastBroadcastAt >= TimeSpan.FromSeconds(1))
            {
                leg.LastBroadcastAt = DateTimeOffset.UtcNow;
                _ = BroadcastAsync(leg, "Open", null, ct);
            }
        }
        return Task.CompletedTask;
    }

    // ================================================================== candle close: fallback stop check + holding rules
    public async Task OnCandleClosedAsync(Candle candle, TrinetraCandleResult result, CancellationToken ct)
    {
        if (!_legs.Any(l => l.IsOpen)) return;
        await _gate.WaitAsync(ct);
        try
        {
            var bar = TfBar.From5Min(candle);
            foreach (var leg in Open.ToList())
            {
                if (!leg.IsOpen) continue;
                if (leg.Bullish ? bar.Low <= leg.StopSpot : bar.High >= leg.StopSpot)
                {
                    _log.LogInformation("[EXIT] Candle {TfBar} touched the stop {Stop:N2} (no tick caught it).", bar, leg.StopSpot);
                    await CloseLegAsync(leg, $"Stop-loss touched within the 5M candle {bar.Start:HH:mm}: {(leg.Bullish ? "low" : "high")} {(leg.Bullish ? bar.Low : bar.High):N2} vs {leg.StopSpot:N2}", ct);
                }
            }

            var today = bar.Day;
            var forceTime = TimeOfDay.Parse(_profile.ForceExitTime);
            foreach (var leg in Open.ToList())
            {
                if (!leg.IsOpen) continue;
                var expiryExitDay = leg.Instrument.Expiry.AddDays(-_o.ExitDaysBeforeExpiry);
                if (result.NewSession)
                {
                    var entryDay = SharedModels.MarketTime.DateOf(leg.OpenedAt);
                    var entrySession = _engine.SessionIndexOf(entryDay);
                    var held = entrySession is null ? int.MaxValue : _engine.CurrentSession - entrySession.Value + 1;
                    _log.LogInformation("[HOLD] New session {Day:ddd dd-MMM}: leg {Id} held {Held} session(s) (limit {Max}); expiry {Expiry:dd-MMM}, expiry-exit day {Exit:dd-MMM}.",
                        today, leg.Id, held == int.MaxValue ? -1 : held, _o.MaxHoldingSessions, leg.Instrument.Expiry, expiryExitDay);
                    if (held > _o.MaxHoldingSessions)
                    { await CloseLegAsync(leg, $"Maximum holding reached: {(held == int.MaxValue ? "entry older than the replayed history" : held + " sessions")} (limit {_o.MaxHoldingSessions})", ct); continue; }
                    if (today >= expiryExitDay)
                    { await CloseLegAsync(leg, $"Option expires {leg.Instrument.Expiry:dd-MMM}: exiting on the opening of {today:dd-MMM} (exit day {expiryExitDay:dd-MMM})", ct); continue; }
                }
                if (today >= expiryExitDay && TimeOfDay.Of(candle.OpenTime.AddMinutes(5)) >= forceTime)
                    await CloseLegAsync(leg, $"Exit before expiry: {_profile.ForceExitTime} on {today:dd-MMM} (option expires {leg.Instrument.Expiry:dd-MMM})", ct);
            }
        }
        finally { _gate.Release(); }
    }

    // ================================================================== timer: refresh stale prices, send updates
    public async Task SendDueUpdatesAsync(CancellationToken ct)
    {
        if (!_legs.Any(l => l.IsOpen)) return;
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var leg in Open.ToList())
            {
                // The option feed can go quiet (or has not started yet after a restart): re-subscribe and take the price from REST.
                if (DateTimeOffset.UtcNow - leg.LastTickAt >= TimeSpan.FromSeconds(30) && DateTimeOffset.UtcNow - leg.LastFeedCheckAt >= TimeSpan.FromSeconds(30)
                    && TimeOfDay.Of(DateTimeOffset.UtcNow) is var t && t >= new TimeOnly(9, 15) && t <= new TimeOnly(15, 30))
                {
                    leg.LastFeedCheckAt = DateTimeOffset.UtcNow;
                    _log.LogWarning("[FEED] No option tick for {Key} in {Sec:N0}s -- re-subscribing and reading the price from REST.", leg.Instrument.InstrumentKey, (DateTimeOffset.UtcNow - leg.LastTickAt).TotalSeconds);
                    try
                    {
                        await _ws.SubscribeAsync(leg.Instrument.InstrumentKey, ct);
                        var p = await _rest.GetLastTradedPriceAsync(leg.Instrument.InstrumentKey, ct);
                        if (p > 0) { leg.LastPremium = p; leg.LastTickAt = DateTimeOffset.UtcNow; }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "[FEED] REST price fallback failed."); }
                }

                if (DateTimeOffset.UtcNow - leg.LastUpdateSentAt < TimeSpan.FromMinutes(_global.TradeUpdateIntervalMinutes)) continue;
                leg.LastUpdateSentAt = DateTimeOffset.UtcNow;
                await _positions.UpdateLivePremiumAsync(leg.Id, leg.LastPremium, DateTimeOffset.UtcNow, ct);
                await _positions.UpdatePeaksAsync(leg.Id, leg.PeakPremium, null, ct);
                await _telegram.SendTradeUpdateAsync(_brand.Title, leg.Instrument, leg.EntryPremium, leg.LastPremium, leg.PnlRupees, (decimal)leg.PnlPercent, leg.OpenedAt,
                    new[] { ("Index stop", $"{leg.StopSpot:N2}{(leg.BreakevenMoved ? " (cost)" : "")}"), ("Index target", $"{leg.TargetSpot:N2}"), ("Index now", $"{_lastSpot:N2}") }, ct, _profile.Name);
                await BroadcastAsync(leg, "Open", null, ct);
                _log.LogInformation("[UPDATE] Leg {Id} {Symbol}: premium {Prem:N2}, P&L {Pnl:N0} ({Pct:N1}%), index {Spot:N2}, stop {Stop:N2}, target {Target:N2}.",
                    leg.Id, leg.Instrument.TradingSymbol, leg.LastPremium, leg.PnlRupees, leg.PnlPercent, _lastSpot, leg.StopSpot, leg.TargetSpot);
            }
        }
        finally { _gate.Release(); }
    }

    // ================================================================== closing
    private async Task<decimal> FreshPremiumAsync(TrinetraLeg leg, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - leg.LastTickAt < TimeSpan.FromSeconds(15)) return leg.LastPremium;
        try
        {
            var p = await _rest.GetLastTradedPriceAsync(leg.Instrument.InstrumentKey, ct);
            if (p > 0) { _log.LogInformation("[EXIT] Option price was stale ({Sec:N0}s); REST price {P:N2} used instead of {Old:N2}.", (DateTimeOffset.UtcNow - leg.LastTickAt).TotalSeconds, p, leg.LastPremium); leg.LastPremium = p; leg.LastTickAt = DateTimeOffset.UtcNow; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[EXIT] REST price unavailable; closing at the last known premium {P:N2}.", leg.LastPremium);
        }
        return leg.LastPremium;
    }

    private async Task CloseLegAsync(TrinetraLeg leg, string reason, CancellationToken ct)
    {
        if (!leg.IsOpen) return;
        await FreshPremiumAsync(leg, ct);
        leg.IsOpen = false;
        var exitTime = DateTimeOffset.UtcNow;
        await _telegram.SendTradeExitAsync(_brand.Title, leg.Instrument, reason, leg.EntryPremium, leg.LastPremium, leg.PnlRupees, (decimal)leg.PnlPercent, leg.OpenedAt, ct, _profile.Name);
        if (!Open.Any(l => l.Instrument.InstrumentKey == leg.Instrument.InstrumentKey))
            await _ws.UnsubscribeAsync(leg.Instrument.InstrumentKey, ct);
        await _positions.CloseAsync(leg.Id, leg.LastPremium, exitTime, reason, leg.PnlRupees, leg.PnlPercent, ct);
        await BroadcastAsync(leg, "Closed", reason, ct);
        _log.LogInformation("[EXIT] CLOSED leg {Id} {Symbol}: {Reason}. Entry {Entry:N2} -> exit {Exit:N2}, {Qty} qty, P&L ₹{Pnl:N2} ({Pct:N1}%).",
            leg.Id, leg.Instrument.TradingSymbol, reason, leg.EntryPremium, leg.LastPremium, leg.Quantity, leg.PnlRupees, leg.PnlPercent);
    }

    /// <summary>The market closed: a TRINETRA position is carried, so nothing is closed.</summary>
    public Task CloseForMarketCloseAsync(CancellationToken ct)
    {
        foreach (var l in Open)
            _log.LogInformation("[HOLD] Market closed: leg {Id} {Symbol} is carried over the night (stop {Stop:N2}, target {Target:N2}).", l.Id, l.Instrument.TradingSymbol, l.StopSpot, l.TargetSpot);
        return Task.CompletedTask;
    }

    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var leg = Open.FirstOrDefault(l => l.Id == id);
            if (leg is null) return false;
            _log.LogInformation("[EXIT] Manual close requested from the Dashboard for leg {Id}.", id);
            await CloseLegAsync(leg, "Manually closed from Dashboard", ct);
            return true;
        }
        finally { _gate.Release(); }
    }

    // ================================================================== restart
    public async Task RestoreAsync(IReadOnlyList<SharedModels.PositionEntity> rows, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var row in rows)
            {
                if (_legs.Any(l => l.IsOpen && l.Id == row.Id)) continue;
                var bullish = row.OptionType == SharedModels.OptionType.CE;
                var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike, bullish ? OptionType.Call : OptionType.Put, row.Expiry);
                var stop = row.StopLossSpot ?? 0m;
                if (stop <= 0m)
                {
                    stop = bullish ? row.SpotAtEntry * 0.99m : row.SpotAtEntry * 1.01m;
                    _log.LogWarning("[RESTORE] Row {Id} has no stored index stop; using 1% beyond the entry spot ({Stop:N2}).", row.Id, stop);
                }
                var leg = new TrinetraLeg
                {
                    Id = row.Id,
                    Bullish = bullish,
                    Instrument = instrument,
                    Quantity = row.LotSize,
                    EntryPremium = row.EntryPremium,
                    OpenedAt = row.EntryTime,
                    EntrySpot = row.SpotAtEntry,
                    StopSpot = stop,
                    TargetSpot = row.BrokenLevel ?? 0m,
                    LastPremium = row.LastKnownPremium > 0 ? row.LastKnownPremium : row.EntryPremium,
                    PeakPremium = Math.Max(row.PeakPremium ?? 0m, row.EntryPremium)
                };
                leg.BreakevenMoved = bullish ? stop >= row.SpotAtEntry : stop <= row.SpotAtEntry;
                _legs.Add(leg);
            }

            // the leg with the nearer target is the "first target" leg of its trade
            foreach (var group in Open.GroupBy(l => (l.Instrument.InstrumentKey, l.OpenedAt.ToUnixTimeSeconds() / 5)))
            {
                var ordered = group.OrderBy(l => Math.Abs(l.TargetSpot - l.EntrySpot)).ToList();
                if (ordered.Count > 1) ordered[0].IsFirstTargetLeg = true;
                else ordered[0].IsFirstTargetLeg = true;
            }

            foreach (var leg in Open.ToList())
            {
                await _ws.SubscribeAsync(leg.Instrument.InstrumentKey, ct);
                await BroadcastAsync(leg, "Open", null, ct);
                _log.LogInformation("[RESTORE] Leg {Id} {Symbol} restored: {Qty} qty, entry premium {Entry:N2}, index entry {EntrySpot:N2}, stop {Stop:N2}{Be}, target {Target:N2}, expiry {Expiry:dd-MMM}.",
                    leg.Id, leg.Instrument.TradingSymbol, leg.Quantity, leg.EntryPremium, leg.EntrySpot, leg.StopSpot, leg.BreakevenMoved ? " (at cost)" : "", leg.TargetSpot, leg.Instrument.Expiry);
            }
        }
        finally { _gate.Release(); }
    }

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() => Open.Select(l => ToDto(l, "Open", null)).ToList();

    // ================================================================== persistence / dashboard
    private PositionUpdateDto ToDto(TrinetraLeg p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: nameof(SharedModels.StrategyType.Sweep3Tf),
        Direction: p.Bullish ? "Up" : "Down",
        Leg: null,
        TradingSymbol: p.Instrument.TradingSymbol,
        Strike: p.Instrument.Strike,
        OptionType: p.Bullish ? "CE" : "PE",
        Expiry: p.Instrument.Expiry,
        EntryPremium: p.EntryPremium,
        EntryTime: p.OpenedAt,
        CurrentPremium: p.LastPremium,
        PnlRupees: p.PnlRupees,
        PnlPercent: p.PnlPercent,
        Status: status,
        ExitReason: exitReason,
        StopLossPremium: 0m,
        StopLossSpot: p.StopSpot,
        StopLossTrailing: p.BreakevenMoved,
        Underlying: _profile.Underlying);

    private Task BroadcastAsync(TrinetraLeg p, string status, string? exitReason, CancellationToken ct) =>
        PositionBroadcast.PublishAsync(_hub, ToDto(p, status, exitReason), _log, ct);

    private SharedModels.PositionEntity ToEntity(TrinetraLeg p) => new()
    {
        Strategy = SharedModels.StrategyType.Sweep3Tf,
        Underlying = _profile.Underlying,
        Direction = p.Bullish ? "Up" : "Down",
        Leg = null,
        InstrumentKey = p.Instrument.InstrumentKey,
        TradingSymbol = p.Instrument.TradingSymbol,
        Strike = p.Instrument.Strike,
        OptionType = p.Bullish ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = p.Instrument.Expiry,
        LotSize = p.Quantity,
        SpotAtEntry = p.EntrySpot,
        EntryPremium = p.EntryPremium,
        EntryTime = p.OpenedAt,
        StopLossSpot = p.StopSpot,
        BrokenLevel = p.TargetSpot,
        PeakPremium = p.EntryPremium,
        PeakSpot = p.EntrySpot,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = p.EntryPremium,
        LastUpdateTime = p.OpenedAt,
        CreatedAt = _clock.UtcNow
    };

    private async Task LogSignalAsync(TrinetraTrade trade, bool opened, int? positionId, string? skipReason, CancellationToken ct)
    {
        await _signalLog.LogAsync(new SharedModels.SignalLogEntity
        {
            Strategy = SharedModels.StrategyType.Sweep3Tf,
            Underlying = _profile.Underlying,
            Direction = trade.Bullish ? "Up" : "Down",
            SignalTime = SharedModels.MarketTime.FromIstWallClock(trade.TriggeredAt),
            SpotPrice = trade.EntrySpot,
            BrokenLevel = trade.TriggerLevel,
            PositionOpened = opened,
            PositionId = positionId,
            SkipReason = skipReason is null ? null : (skipReason.Length > 480 ? skipReason[..480] : skipReason),
            CreatedAt = _clock.UtcNow
        }, ct);
    }

    private static DateOnly MondayOf(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
}
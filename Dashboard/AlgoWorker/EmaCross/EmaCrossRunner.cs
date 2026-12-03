using AlgoData.Models;
using AlgoWorker.EmaCross.Core;
using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Models;
using AlgoWorker.Services;
using AlgoWorker.Services.EmaTrail;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.SignalR;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.EmaCross;

/// <summary>
/// One EMA 9/21 strategy (A or B): the dependency-free <see cref="StrategyEngine"/> plus the paper-trading executor around it.
///
/// How the engine's "fill at the next open" maps to live: the engine is fed each CLOSED candle (Upstox's own candle data).
/// Right after, <see cref="StrategyEngine.PendingExit"/> / <see cref="StrategyEngine.PendingEntry"/> tell this class what to do
/// at the next open, which is now -- the new candle has just started. A signal on the day's last candle is carried to the next
/// session open (section 9.2). The index stop-loss is checked on every index tick; breakeven / trailing levels are taken from
/// the engine at candle close (section 9.3), so live matches the backtest.
/// </summary>
public sealed class EmaCrossRunner
{
    private readonly EmaCrossVariant _v;
    private readonly EmaCrossOptions _opt;
    private readonly UpstoxOptions _upstox;
    private readonly EmaCrossOptionSelector _selector;
    private readonly UpstoxRestClient _rest;
    private readonly UpstoxWebSocketClient _ws;
    private readonly TelegramAlertService _telegram;
    private readonly IPositionRepository _positions;
    private readonly ISignalLogRepository _signalLog;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IClock _clock;
    private readonly ILogger _logger;

    private readonly StrategyEngine _engine;
    private readonly CprTracker _cpr = new();
    private readonly WilderAdx _adx;
    private double? _prevAdx;
    private double? _lastSignalAdx;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // ---- EmaTrail rules (default): confirm on the next candle, signal-candle stop-loss, EMA trailing stop-loss on the option premium ----
    private readonly bool _emaTrailMode;
    private readonly EntrySetupMachine _machine = new();
    private readonly IEntryFilter _filter;
    private readonly Ema _fastEma, _slowEma;
    private double _prevFast, _prevSlow;
    private int _candleCount;
    private (SignalCandle Signal, string Why)? _deferredSignal;    // an entry triggered on the day's last candle: executed at the next session open

    private EmaCrossLeg? _leg;
    private bool _deferredToOpen;
    private Position? _restoredEnginePosition;   // applied by FinishSeeding, once the EMAs are warm

    public EmaCrossRunner(EmaCrossVariant variant, EmaCrossOptions options, UpstoxOptions upstox, EmaCrossOptionSelector selector,
        UpstoxRestClient rest, UpstoxWebSocketClient ws, TelegramAlertService telegram, IPositionRepository positions,
        ISignalLogRepository signalLog, IHubContext<PositionHub> hub, IClock clock, ILogger logger)
    {
        _v = variant; _opt = options; _upstox = upstox; _selector = selector; _rest = rest; _ws = ws; _telegram = telegram;
        _positions = positions; _signalLog = signalLog; _hub = hub; _clock = clock; _logger = logger;
        _engine = new StrategyEngine(variant.Engine, variant.CreateFilter());
        _adx = new WilderAdx(variant.AdxPeriod);
        _emaTrailMode = SlMode.IsEmaTrail(options.SlMode);
        _filter = variant.CreateFilter();
        _fastEma = new Ema(variant.Engine.FastPeriod);
        _slowEma = new Ema(variant.Engine.SlowPeriod);
    }

    public string Name => _v.Name;
    public StrategyType Strategy => _v.Strategy;
    public int CandleMinutes => _v.CandleMinutes;
    public bool HasOpenLeg => _leg != null;

    // ------------------------------------------------------------------ candles

    /// <summary>Feeds one CLOSED candle of this strategy's timeframe (history replay when <paramref name="seeding"/>).</summary>
    public async Task OnCandleAsync(Bar bar, bool seeding, bool lastOfDay, CancellationToken ct)
    {
        if (_emaTrailMode)
        {
            await OnCandleEmaTrailAsync(bar, seeding, lastOfDay, ct);
            return;
        }

        var cpr = _cpr.Update(bar);
        var adxRaw = _adx.Update(bar);
        double? adx = double.IsNaN(adxRaw) ? null : adxRaw;

        _engine.OnCandleClosed(bar, new FilterContext(bar, adx, _prevAdx, cpr));
        _lastSignalAdx = adx;
        _prevAdx = adx;
        if (seeding) return;

        await _gate.WaitAsync(ct);
        try
        {
            // The engine closed its position on this candle (stop touched, found in candle data): make sure the leg follows.
            if (_leg != null && _engine.OpenPosition == null)
            {
                var last = _engine.Trades.LastOrDefault();
                await CloseLegAsync(last is null ? "Engine is flat" : $"{Describe(last.Reason)} (candle {bar.Time:HH:mm})", ct);
            }

            if (lastOfDay && (_engine.PendingExit || _engine.PendingEntry != null))
            {
                _deferredToOpen = true;   // section 9.2: parity = act at the next session's open
                await _telegram.SendStatusAsync($"{_v.Label}: signal on the day's last candle ({bar.Time:HH:mm}) -- will act at tomorrow's open " +
                                                $"(entry {_engine.PendingEntry?.ToString() ?? "none"}, exit {(_engine.PendingExit ? "yes" : "no")}).", ct);
                return;
            }

            await ExecutePendingAsync(ct);
            await SyncStopAsync(ct);
            await PersistLiveAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Live restart: forget simulated trades of the replayed history; keep the warmed EMA / ADX / CPR state.</summary>
    public void FinishSeeding()
    {
        if (_emaTrailMode) return;   // EmaTrail: the replay only warmed the EMAs and a possibly pending crossover, which stays valid

        _engine.ResetPositionState();
        // A carried-forward trade restored at startup: give the engine its position back (entry, stop, best price).
        if (_restoredEnginePosition is { } restored && _leg != null)
        {
            _engine.RestorePosition(restored);
            _restoredEnginePosition = null;
        }
    }

    /// <summary>First thing each trading day once the market is confirmed open: carry out a deferred signal, then check the expiry roll.</summary>
    public async Task OnSessionOpenAsync(DateOnly today, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_emaTrailMode && _deferredSignal is { } deferred)
            {
                _deferredSignal = null;
                if (_leg == null) await OpenLegAsync(deferred.Signal.Bullish ? Side.Long : Side.Short, null, ct, deferred.Signal, whyOverride: deferred.Why + " (entered at the next session open)");
            }

            if (!_emaTrailMode && _deferredToOpen)
            {
                _deferredToOpen = false;
                await ExecutePendingAsync(ct);
                await SyncStopAsync(ct);
            }

            if (_leg is { } leg && leg.Instrument.Expiry.DayNumber - today.DayNumber <= _opt.RollWhenDaysToExpiryAtMost)
            {
                var side = leg.Side;
                var carriedStop = leg.Trail != null ? leg.IndexStop : (decimal?)null;   // EmaTrail: the Nifty stop-loss carries over to the new contract
                await CloseLegAsync($"Roll: expiry {leg.Instrument.Expiry:dd-MMM} is {leg.Instrument.Expiry.DayNumber - today.DayNumber} day(s) away", ct);
                await OpenLegAsync(side, signalNote: "roll", ct, carriedIndexStop: carriedStop);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task ExecutePendingAsync(CancellationToken ct)
    {
        if (_engine.PendingExit && _leg != null)
            await CloseLegAsync("Opposite EMA 9/21 crossover (exit at next open)", ct);

        if (_engine.PendingEntry is Side side && _leg == null)
            await OpenLegAsync(side, signalNote: null, ct);
    }

    private async Task SyncStopAsync(CancellationToken ct)
    {
        if (_leg is not { } leg || _engine.OpenPosition is not { } p || (int)p.Side != (int)leg.Side) return;
        var stop = (decimal)p.Stop;
        if (stop == leg.IndexStop) return;

        leg.IndexStop = stop;
        if (leg.Id >= 0)
            await _positions.UpdateStopLossAsync(leg.Id, leg.PremiumStop, leg.IndexStop, ct);
        await BroadcastAsync(leg, "Open", null, ct);
        _logger.LogInformation("EMA 9/21 {Name}: index stop moved to {Stop:N2}.", _v.Name, stop);
    }

    private async Task PersistLiveAsync(CancellationToken ct)
    {
        if (_leg is { Id: >= 0 } leg)
        {
            await _positions.UpdateLivePremiumAsync(leg.Id, leg.LastPremium, DateTimeOffset.UtcNow, ct);
            // Best Nifty level since entry: the anchor of the breakeven / trailing stop, saved so a restart can restore it.
            if (_engine.OpenPosition is { } ep)
                await _positions.UpdatePeaksAsync(leg.Id, null, (decimal)ep.Best, ct);
            await BroadcastAsync(leg, "Open", null, ct);
        }
    }

    // ------------------------------------------------------------------ EmaTrail rules

    /// <summary>
    /// The common entry / stop-loss rules, once per CLOSED strategy candle:
    ///   1. an open leg's trailing stop-loss (EMA of the option premium) is advanced and checked;
    ///   2. the crossover candle (EMA fast crossing EMA slow, after the entry filter) is recorded as the signal candle;
    ///   3. the immediate next candle must close beyond the signal candle's High (PE: Low), otherwise the fallback starts: the first live
    ///      tick beyond the previous completed candle's High (PE: Low) is the entry (stop-loss = that candle's Low / High);
    ///   4. on confirmation the option is bought at once, with the initial stop-loss at the signal candle's low / high (Nifty chart);
    ///   5. the exit is a completed option candle closing below its EMA (EMA 9), checked for CE and PE alike.
    /// A crossover that confirms while a trade is open is ignored (one trade at a time); a trade ends only through its stop-losses.
    /// </summary>
    private async Task OnCandleEmaTrailAsync(Bar bar, bool seeding, bool lastOfDay, CancellationToken ct)
    {
        var cpr = _cpr.Update(bar);
        var adxRaw = _adx.Update(bar);
        double? adx = double.IsNaN(adxRaw) ? null : adxRaw;

        double f = _fastEma.Update(bar.Close);
        double s = _slowEma.Update(bar.Close);
        _candleCount++;
        bool warm = _candleCount > _v.Engine.SlowPeriod + 1;   // the first candles never signal (EMA warm-up)

        bool? crossedUp = null;          // a crossover that passed the entry filter -> becomes the signal candle
        bool? rawCross = null;           // any crossover at all (also one the filter rejected) -> always reported
        if (warm)
        {
            bool up = _prevFast <= _prevSlow && f > s;
            bool down = _prevFast >= _prevSlow && f < s;
            Side? sg = up ? Side.Long : down ? Side.Short : null;
            if (sg is Side side)
            {
                rawCross = side == Side.Long;
                if (_filter.Allows(side, new FilterContext(bar, adx, _prevAdx, cpr)))
                    crossedUp = side == Side.Long;
            }
        }
        _prevFast = f;
        _prevSlow = s;
        _lastSignalAdx = adx;
        _prevAdx = adx;

        var time = MarketTime.FromIstWallClock(bar.Time);
        var rules = new SetupRules(_opt.PullbackEnabled, _opt.RequireBullishConfirmation, "EMA 9", "EMA 21");
        var events = _machine.OnCandleClosed(new SetupCandle(time, (decimal)bar.Open, (decimal)bar.High, (decimal)bar.Low, (decimal)bar.Close),
            (decimal)f, (decimal)s, crossedUp, rules, breakOnCandleData: seeding);
        if (seeding) return;   // history replay: EMAs and the setup state are kept, nothing is ever traded

        await _gate.WaitAsync(ct);
        try
        {
            // CandleClose mode: the Nifty stop-loss is judged on the candle that just closed (its low / high reached the level)
            if (_leg is { } open && SlMode.IsCandleClose(_opt.SlTriggerMode))
            {
                var hit = open.Side == Side.Long ? (decimal)bar.Low <= open.IndexStop : (decimal)bar.High >= open.IndexStop;
                if (hit) await CloseLegAsync($"Initial stop-loss hit: the candle {(open.Side == Side.Long ? $"low {bar.Low:N2}" : $"high {bar.High:N2}")} reached {open.IndexStop:N2}", ct);
            }

            if (_leg != null) await EvaluateTrailAsync(ct);

            // Telegram: every crossover is reported as it happens, with what happens next
            if (rawCross is bool isUp)
            {
                var status = crossedUp is not null
                    ? $"Waiting for the next candle: a bullish candle closing {(isUp ? "above" : "below")} {bar.Close:N2} confirms it."
                    : "Skipped: the entry filter (" + (_v.Name == "A" ? "CPR" : "ADX") + ") did not allow this crossover.";
                _logger.LogInformation("EMA 9/21 {Name}: {Dir} crossover at {Time:HH:mm}. {Status}", _v.Name, isUp ? "bullish" : "bearish", bar.Time, status);
                await _telegram.SendCrossoverAlertAsync(_v.Label, isUp, isUp ? "EMA 9 crossed above EMA 21" : "EMA 9 crossed below EMA 21", "Nifty",
                    (decimal)bar.High, (decimal)bar.Low, (decimal)bar.Close, time, status, ct);
            }

            foreach (var e in events)
            {
                var bullish = e.Signal.Bullish;
                var side = bullish ? Side.Long : Side.Short;
                switch (e.Kind)
                {
                    case SetupEventKind.NotConfirmed:
                        _logger.LogInformation("EMA 9/21 {Name}: the {Dir} crossover of {Time:HH:mm} was NOT confirmed (next candle closed at {Close} vs signal close {Sig}) -- skipped.",
                            _v.Name, bullish ? "bullish" : "bearish", e.Signal.Time.ToIst(), bar.Close, e.Signal.Close);
                        await _telegram.SendCrossoverNotConfirmedAsync(_v.Label, bullish, (decimal)bar.Close, bullish ? e.Signal.High : e.Signal.Low, ct);
                        break;

                    case SetupEventKind.PullbackStarted:
                        _logger.LogInformation("EMA 9/21 {Name}: {Dir} crossover not confirmed ({Why}) -- waiting for the previous candle's {Lvl} to break.", _v.Name, bullish ? "bullish" : "bearish", e.Detail, bullish ? "high" : "low");
                        await _telegram.SendPullbackStartedAsync(_v.Label, bullish, e.Pullback!.High, e.Pullback.Low, e.Detail ?? "", ct);
                        break;

                    case SetupEventKind.PullbackCancelled:
                        _logger.LogInformation("EMA 9/21 {Name}: pullback setup cancelled: {Reason}.", _v.Name, e.Detail);
                        await _telegram.SendPullbackCancelledAsync(_v.Label, bullish, e.Detail ?? "", ct);
                        break;

                    case SetupEventKind.Confirmed:
                        await TakeEntryAsync(side, e.Signal,
                            bullish ? "EMA 9 crossed above EMA 21 and the next candle closed above the signal candle's high, so the crossover is confirmed. Stop-loss = signal candle low."
                                    : "EMA 9 crossed below EMA 21 and the next candle closed below the signal candle's low, so the crossover is confirmed. Stop-loss = signal candle high.",
                            lastOfDay, ct);
                        break;

                    case SetupEventKind.PullbackEntry:
                        {
                            var r = e.Pullback!;
                            var reference = new SignalCandle(time, r.High, r.Low, r.Close, bullish);
                            await TakeEntryAsync(side, reference, FallbackWhy(bullish), lastOfDay, ct);
                            break;
                        }
                }
            }

            await PersistLiveAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>An entry condition was met on this candle: buy now, or at the next open when it came on the day's last candle.</summary>
    private async Task TakeEntryAsync(Side side, SignalCandle reference, string why, bool lastOfDay, CancellationToken ct)
    {
        if (_leg != null)
        {
            _logger.LogInformation("EMA 9/21 {Name}: {Side} entry condition met but a trade is already open -- ignored.", _v.Name, side);
            return;
        }

        if (TimeOfDay.TryParse(_opt.LastEntryTime, out var cutoff) && TimeOfDay.Of(DateTimeOffset.UtcNow) >= cutoff)
        {
            _logger.LogInformation("EMA 9/21 {Name}: {Side} entry condition met after the last entry time {Cutoff} -- no trade.", _v.Name, side, _opt.LastEntryTime);
            return;
        }

        if (lastOfDay)
        {
            _deferredSignal = (reference, why);   // the candle closed with the market: act at the next session's open
            await _telegram.SendStatusAsync($"{_v.Label}: {side} entry triggered on the day's last candle -- will enter at tomorrow's open (initial SL {(reference.Bullish ? "low" : "high")} {(reference.Bullish ? reference.Low : reference.High):N2}).", ct);
            return;
        }

        await OpenLegAsync(side, signalNote: null, ct, reference, whyOverride: why);
    }

    /// <summary>Advances the open leg's option premium chart; each completed candle updates (or triggers) the EMA trailing stop-loss.</summary>
    private async Task EvaluateTrailAsync(CancellationToken ct)
    {
        if (_leg is not { } leg || leg.Series is null || leg.Trail is null) return;

        if (leg.Instrument.Expiry <= _clock.Today)
        {
            await CloseLegAsync($"Option expiry day reached ({leg.Instrument.Expiry:dd-MMM}) -- forced exit", ct);
            return;
        }

        foreach (var c in await leg.Series.AdvanceAsync(ct))
        {
            var before = leg.Trail.Level;
            if (leg.Trail.OnPremiumCandleClosed(c.Close, (decimal)c.Ema, out var why))
            {
                await CloseLegAsync(why, ct);
                return;
            }

            if (leg.Trail.Level != before)
            {
                if (leg.Id >= 0) await _positions.UpdateStopLossAsync(leg.Id, leg.Trail.Level, leg.IndexStop, ct);
                await BroadcastAsync(leg, "Open", null, ct);
                _logger.LogInformation("EMA 9/21 {Name}: trailing stop-loss now ₹{Level:N2} (option EMA {Ema:N2}, premium close ₹{Close:N2}).", _v.Name, leg.Trail.Level, c.Ema, c.Close);
            }
        }
    }

    // ------------------------------------------------------------------ ticks

    /// <summary>Index SL on every Nifty tick (section 9.3). Skipped (not queued) while an order is being processed.</summary>
    private static string FallbackWhy(bool bullish) => bullish
        ? "EMA 9 crossed above EMA 21; the next candle did not confirm, then price broke the previous candle's high, so the trade is entered. Stop-loss = previous candle low."
        : "EMA 9 crossed below EMA 21; the next candle did not confirm, then price broke the previous candle's low, so the trade is entered. Stop-loss = previous candle high.";

    public async Task OnIndexTickAsync(decimal price, CancellationToken ct)
    {
        if (_leg is null)
        {
            // fallback entry: the first tick beyond the previous completed candle's high / low
            if (!_machine.InPullbackMode) return;
            if (!await _gate.WaitAsync(0, ct)) return;
            try
            {
                if (_leg != null) return;
                if (_machine.OnTick(price) is { Kind: SetupEventKind.PullbackEntry } ev && ev.Pullback is { } r)
                {
                    var bullish = ev.Signal.Bullish;
                    var reference = new SignalCandle(r.Time, r.High, r.Low, r.Close, bullish);
                    await TakeEntryAsync(bullish ? Side.Long : Side.Short, reference, FallbackWhy(bullish), lastOfDay: false, ct);
                    await PersistLiveAsync(ct);
                }
            }
            finally { _gate.Release(); }
            return;
        }
        if (_leg is not { } leg) return;
        if (_emaTrailMode && SlMode.IsCandleClose(_opt.SlTriggerMode)) return;   // CandleClose mode: judged when the candle closes
        bool hit = leg.Side == Side.Long ? price <= leg.IndexStop : price >= leg.IndexStop;
        if (!hit) return;

        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            if (_leg is not { } l || l != leg) return;
            await CloseLegAsync($"Index stop-loss hit: Nifty {price:N2} vs stop {l.IndexStop:N2}" + (l.StopMoved ? " (breakeven / trailing)" : ""), ct);
        }
        finally { _gate.Release(); }
    }

    public async Task OnOptionTickAsync(MarketTick tick, CancellationToken ct)
    {
        if (_leg is not { } leg || leg.Instrument.InstrumentKey != tick.InstrumentKey) return;
        leg.LastPremium = tick.LastTradedPrice;

        if (leg.PremiumStop > 0 && tick.LastTradedPrice <= leg.PremiumStop)
        {
            if (!await _gate.WaitAsync(0, ct)) return;
            try
            {
                if (_leg is { } l && l == leg)
                    await CloseLegAsync($"Premium safety cap hit: ₹{tick.LastTradedPrice:N2} <= ₹{leg.PremiumStop:N2} ({_v.PremiumStopPercent():0}% below entry)", ct);
            }
            finally { _gate.Release(); }
            return;
        }

        if (DateTimeOffset.UtcNow - leg.LastBroadcastAt >= TimeSpan.FromSeconds(1))
        {
            leg.LastBroadcastAt = DateTimeOffset.UtcNow;
            await BroadcastAsync(leg, "Open", null, ct);
        }
    }

    // ------------------------------------------------------------------ leg lifecycle (paper)

    private async Task OpenLegAsync(Side side, string? signalNote, CancellationToken ct, SignalCandle? signal = null, decimal? carriedIndexStop = null, string? whyOverride = null)
    {
        var today = _clock.Today;
        var dir = side == Side.Long ? "Up" : "Down";
        decimal spot;
        try { spot = await _rest.GetLastTradedPriceAsync(_upstox.NiftyInstrumentKey, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
        {
            _logger.LogError(ex, "EMA 9/21 {Name}: could not read the Nifty spot -- {Side} entry skipped.", _v.Name, side);
            await LogSignalAsync(dir, 0, opened: false, null, "Nifty spot unavailable", ct);
            return;
        }

        var (choice, skip) = await _selector.SelectAsync(side, today, _v.ExpiryRule(), ct);
        if (choice is null)
        {
            _logger.LogWarning("EMA 9/21 {Name}: {Side} signal skipped -- {Reason}", _v.Name, side, skip);
            await _telegram.SendSignalNotTradedAsync(_v.Label, $"{side} signal confirmed.", skip ?? "no suitable option contract", ct);
            await LogSignalAsync(dir, spot, opened: false, null, skip, ct);
            return;
        }

        int d = (int)side;
        var emaTrail = _emaTrailMode && (signal is not null || carriedIndexStop is not null);
        // EmaTrail: initial stop-loss = the signal candle's low (CE) / high (PE) on the Nifty chart; Legacy: a fixed number of points.
        var stop = emaTrail
            ? carriedIndexStop ?? (side == Side.Long ? signal!.Low : signal!.High)
            : spot - d * (decimal)_v.Engine.StopPoints;
        var pct = (decimal)_v.PremiumStopPercent();
        var leg = new EmaCrossLeg
        {
            Side = side,
            Instrument = choice.Instrument,
            LotSize = _opt.LotSize,
            IndexEntry = spot,
            IndexStop = stop,
            InitialIndexStop = stop,
            EntryPremium = choice.Premium,
            LastPremium = choice.Premium,
            PremiumStop = emaTrail ? 0m : Math.Round(choice.Premium * (1 - pct / 100m), 2),
            OpenedAt = DateTimeOffset.UtcNow
        };

        if (emaTrail)
        {
            leg.Trail = new EmaTrailState();
            leg.Series = new OptionPremiumSeries(_rest, choice.Instrument.InstrumentKey, _v.CandleMinutes, _opt.EmaTrailPeriod, _logger);
            await leg.Series.SeedAsync(ct);
        }

        leg.Id = await _positions.SaveOpenedAsync(ToEntity(leg, dir), ct);
        _leg = leg;
        await LogSignalAsync(dir, spot, opened: leg.Id >= 0, leg.Id >= 0 ? leg.Id : null, leg.Id < 0 ? "Position DB write failed (see logs)" : signalNote, ct);

        // The subscription is kept while the trade is open; the shared feed re-subscribes it after every daily reconnect.
        await _ws.SubscribeAsync(choice.Instrument.InstrumentKey, ct);
        if (emaTrail)
            await _telegram.SendEmaTrailEntryAlertAsync(_v.Label, side == Side.Long, choice.Instrument, spot, DateTimeOffset.UtcNow, choice.Premium, leg.LotSize,
                stop, _opt.EmaTrailPeriod,
                whyOverride ?? (signalNote is null
                    ? (side == Side.Long ? "EMA 9 crossed above EMA 21 and the next candle closed above the signal candle, so the crossover is confirmed."
                                         : "EMA 9 crossed below EMA 21 and the next candle closed below the signal candle, so the crossover is confirmed.")
                    : $"Rolled to the next expiry ({signalNote}); the Nifty stop-loss is unchanged."),
                $"<i>📝 Virtual trade · ADX {(_lastSignalAdx is { } a ? a.ToString("0.0") : "n/a")}</i>", ct);
        else
            await _telegram.SendStatusAsync(
                $"{_v.Label}: PAPER BUY {choice.Instrument.TradingSymbol} @ ₹{choice.Premium:N2} (lot {leg.LotSize}). " +
                $"Nifty {spot:N2}, index stop {stop:N2} ({_v.Engine.StopPoints:0} pts), premium cap ₹{leg.PremiumStop:N2}, expiry {choice.Instrument.Expiry:dd-MMM-yyyy}." +
                (signalNote is null ? "" : $" ({signalNote})"), ct);
        await BroadcastAsync(leg, "Open", null, ct);
        _logger.LogInformation("EMA 9/21 {Name}: opened {Symbol} @ {Premium} (spot {Spot}, stop {Stop}).", _v.Name, choice.Instrument.TradingSymbol, choice.Premium, spot, stop);
    }

    private async Task CloseLegAsync(string reason, CancellationToken ct)
    {
        if (_leg is not { } leg) return;
        _leg = null;   // first, so a concurrent tick can't close it twice

        try { leg.LastPremium = await _rest.GetLastTradedPriceAsync(leg.Instrument.InstrumentKey, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "EMA 9/21 {Name}: could not fetch the exit LTP -- using the last tick ({Premium}).", _v.Name, leg.LastPremium);
        }

        await _ws.UnsubscribeAsync(leg.Instrument.InstrumentKey, ct);
        if (leg.Id >= 0)
            await _positions.CloseAsync(leg.Id, leg.LastPremium, DateTimeOffset.UtcNow, reason, leg.PnlRupees, leg.PnlPercent, ct);
        await BroadcastAsync(leg, "Closed", reason, ct);
        await _telegram.SendTradeExitAsync(_v.Label, leg.Instrument, reason, leg.EntryPremium, leg.LastPremium, leg.PnlRupees, (decimal)leg.PnlPercent, leg.OpenedAt, ct);
        _logger.LogInformation("EMA 9/21 {Name}: closed {Symbol} -- {Reason} -- P&L {Pnl:N2}.", _v.Name, leg.Instrument.TradingSymbol, reason, leg.PnlRupees);
    }

    /// <summary>Timer hook: sends the running-trade update to Telegram when it is due (every TradeUpdateIntervalMinutes) while a trade is open.</summary>
    public async Task SendDueUpdateAsync(TimeSpan interval, CancellationToken ct)
    {
        if (_leg is not { } leg || DateTimeOffset.UtcNow - leg.LastUpdateSentAt < interval) return;
        leg.LastUpdateSentAt = DateTimeOffset.UtcNow;

        var extra = leg.Trail != null
            ? new[]
            {
                ("Index SL", $"Nifty {(leg.Side == Side.Long ? "≤" : "≥")} {leg.IndexStop:N2}"),
                ("Trailing exit", leg.TrailLevel > 0m ? $"option closes below its EMA ₹{leg.TrailLevel:N2}" : "first option candle pending")
            }
            : new[]
            {
                ("Index SL", $"Nifty {(leg.Side == Side.Long ? "≤" : "≥")} {leg.IndexStop:N2}"),
                ("Premium cap", $"₹{leg.PremiumStop:N2}")
            };
        await _telegram.SendTradeUpdateAsync(_v.Label, leg.Instrument, leg.EntryPremium, leg.LastPremium, leg.PnlRupees, (decimal)leg.PnlPercent, leg.OpenedAt, extra, ct);
    }

    /// <summary>The open option (if any) as shown in the overnight message: entry price, LTP and current profit / loss.</summary>
    public IReadOnlyList<CarriedOption> GetCarriedOptions() =>
        _leg is { } leg ? new[] { new CarriedOption(leg.Instrument, leg.EntryPremium, leg.LastPremium, leg.PnlRupees, leg.PnlPercent) } : Array.Empty<CarriedOption>();

    public string Label => _v.Label;

    // ------------------------------------------------------------------ restart (carry-forward)

    /// <summary>
    /// Startup: take over a trade that was still open when the Worker stopped (these strategies are held overnight). The paper
    /// leg is rebuilt from the saved row; the engine's own position is restored right after the warm-up (FinishSeeding).
    /// A contract that expired in the meantime is closed at its last known premium.
    /// </summary>
    public async Task RestoreAsync(SharedModels.PositionEntity row, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_leg != null) return;   // one trade at a time

            var pnl = (row.LastKnownPremium - row.EntryPremium) * row.LotSize;
            if (row.Expiry < _clock.Today)
            {
                var pct = row.EntryPremium == 0 ? 0 : (double)((row.LastKnownPremium - row.EntryPremium) / row.EntryPremium) * 100.0;
                await _positions.CloseAsync(row.Id, row.LastKnownPremium, DateTimeOffset.UtcNow,
                    $"Option expired ({row.Expiry:dd-MMM}) while the Worker was not running", pnl, pct, ct);
                _logger.LogWarning("EMA 9/21 {Name}: {Symbol} expired while the Worker was off -- closed at its last known premium.", _v.Name, row.TradingSymbol);
                return;
            }

            var side = string.Equals(row.Direction, "Down", StringComparison.OrdinalIgnoreCase) ? Side.Short : Side.Long;
            int d = (int)side;
            var instrument = new OptionInstrument(row.InstrumentKey, row.TradingSymbol, row.Strike,
                row.OptionType == SharedModels.OptionType.CE ? AlgoWorker.Models.OptionType.Call : AlgoWorker.Models.OptionType.Put, row.Expiry);

            var entry = (double)row.SpotAtEntry;
            var initialStop = entry - d * _v.Engine.StopPoints;
            var stop = row.StopLossSpot is { } s ? (double)s : initialStop;
            var best = row.PeakSpot is { } b ? (double)b : entry;

            _restoredEnginePosition = new Position
            {
                Side = side,
                EntryTime = row.EntryTime.ToIst().DateTime,
                Entry = entry,
                InitialStop = initialStop,
                Stop = stop,
                Best = best
            };

            _leg = new EmaCrossLeg
            {
                Id = row.Id,
                Side = side,
                Instrument = instrument,
                LotSize = row.LotSize,
                IndexEntry = row.SpotAtEntry,
                IndexStop = (decimal)stop,
                InitialIndexStop = (decimal)initialStop,
                EntryPremium = row.EntryPremium,
                LastPremium = row.LastKnownPremium,
                OpenedAt = row.EntryTime,
                PremiumStop = _emaTrailMode ? 0m : row.StopLossPremium ?? 0m
            };

            if (_emaTrailMode)
            {
                // EmaTrail: no engine position; the leg carries its own trailing state, rebuilt from the option's history.
                _restoredEnginePosition = null;
                _leg.Trail = new EmaTrailState(row.StopLossPremium ?? 0m);
                _leg.Series = new OptionPremiumSeries(_rest, instrument.InstrumentKey, _v.CandleMinutes, _opt.EmaTrailPeriod, _logger);
                await _leg.Series.SeedAsync(ct);
            }

            await _ws.SubscribeAsync(instrument.InstrumentKey, ct);
            await BroadcastAsync(_leg, "Open", null, ct);
            await _telegram.SendCarryForwardAsync(_v.Label, new[] { new CarriedOption(instrument, row.EntryPremium, row.LastKnownPremium, pnl, row.EntryPremium == 0 ? 0 : (double)((row.LastKnownPremium - row.EntryPremium) / row.EntryPremium) * 100.0) }, restored: true, ct);
            _logger.LogInformation("EMA 9/21 {Name}: restored {Symbol} (index stop {Stop}).", _v.Name, instrument.TradingSymbol, stop);
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ Dashboard / API

    public async Task<bool> ForceCloseAsync(int id, CancellationToken ct)
    {
        if (_leg is not { } leg || leg.Id != id) return false;
        await _gate.WaitAsync(ct);
        try
        {
            if (_leg is not { } l || l.Id != id) return false;
            await CloseLegAsync("Manually closed from Dashboard", ct);
            return true;
        }
        finally { _gate.Release(); }
    }

    public IEnumerable<PositionUpdateDto> GetOpenPositionsSnapshot() =>
        _leg is { } leg ? new[] { ToDto(leg, "Open", null) } : Enumerable.Empty<PositionUpdateDto>();

    private PositionUpdateDto ToDto(EmaCrossLeg p, string status, string? exitReason) => new(
        PositionId: p.Id,
        Strategy: _v.Strategy.ToString(),
        Direction: p.Side == Side.Long ? "Up" : "Down",
        Leg: null,
        TradingSymbol: p.Instrument.TradingSymbol,
        Strike: p.Instrument.Strike,
        OptionType: p.IsCall ? "CE" : "PE",
        Expiry: p.Instrument.Expiry,
        EntryPremium: p.EntryPremium,
        EntryTime: p.OpenedAt,
        CurrentPremium: p.LastPremium,
        PnlRupees: p.PnlRupees,
        PnlPercent: p.PnlPercent,
        Status: status,
        ExitReason: exitReason,
        StopLossPremium: p.Trail != null ? p.TrailLevel : p.PremiumStop,
        StopLossSpot: p.IndexStop,
        StopLossTrailing: p.Trail != null ? p.TrailLevel > 0m : p.StopMoved,
        Underlying: Underlyings.Nifty50);

    private Task BroadcastAsync(EmaCrossLeg leg, string status, string? exitReason, CancellationToken ct) =>
        PositionBroadcast.PublishAsync(_hub, ToDto(leg, status, exitReason), _logger, ct);

    private SharedModels.PositionEntity ToEntity(EmaCrossLeg leg, string direction) => new()
    {
        Strategy = _v.Strategy,
        Direction = direction,
        Leg = null,
        Underlying = Underlyings.Nifty50,
        InstrumentKey = leg.Instrument.InstrumentKey,
        TradingSymbol = leg.Instrument.TradingSymbol,
        Strike = leg.Instrument.Strike,
        OptionType = leg.IsCall ? SharedModels.OptionType.CE : SharedModels.OptionType.PE,
        Expiry = leg.Instrument.Expiry,
        LotSize = leg.LotSize,
        SpotAtEntry = leg.IndexEntry,
        EntryPremium = leg.EntryPremium,
        EntryTime = leg.OpenedAt,
        AdxAtEntry = _lastSignalAdx,
        Status = SharedModels.PositionStatus.Open,
        LastKnownPremium = leg.EntryPremium,
        LastUpdateTime = leg.OpenedAt,
        StopLossPremium = leg.Trail != null ? null : leg.PremiumStop,
        StopLossSpot = leg.IndexStop,
        CreatedAt = _clock.UtcNow
    };

    private Task LogSignalAsync(string direction, decimal spot, bool opened, int? positionId, string? note, CancellationToken ct) =>
        _signalLog.LogAsync(new SharedModels.SignalLogEntity
        {
            Strategy = _v.Strategy,
            Underlying = Underlyings.Nifty50,
            Direction = direction,
            SignalTime = DateTimeOffset.UtcNow,
            SpotPrice = spot,
            AdxAtSignal = _lastSignalAdx,
            IsCatchUp = false,
            PositionOpened = opened,
            PositionId = positionId,
            SkipReason = opened ? null : note,
            CreatedAt = _clock.UtcNow
        }, ct);

    private static string Describe(ExitReason r) => r switch
    {
        ExitReason.StopLoss => "Index stop-loss",
        ExitReason.BreakevenOrTrail => "Index stop-loss (breakeven / trailing)",
        ExitReason.Crossover => "Opposite crossover",
        _ => r.ToString()
    };
}
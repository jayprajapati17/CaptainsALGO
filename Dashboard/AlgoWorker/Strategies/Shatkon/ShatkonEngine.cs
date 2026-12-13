using AlgoWorker.Models;
using Microsoft.Extensions.Options;
using SharedModels = AlgoData.Models;

namespace AlgoWorker.Strategies.Shatkon;

/// <summary>
/// Signal engine of SHATKON. Works only on COMPLETED 5-min Nifty candles. Pivot levels are built by the engine itself from the
/// previous trading day's High / Low / Close (tracked from the candle stream, so a restart replay rebuilds them with no extra data).
///   Normal levels P, R1, R2, S1, S2 : price closes beyond a level -> pending setup on that exact level -> EMA 9 crosses and closes beyond
///                                     the same level while price never closed back -> signal.
///   Opening gap                      : the highest (gap-up) / lowest (gap-down) crossed level is the reference; EMA already beyond = confirm on the
///                                     first candle if it closes beyond, otherwise wait for the EMA cross.
///   R3 / S3                          : price approaches the level -> watch; once enough candles exist, a close beyond the rolling range of the
///                                     previous N candles with the candle also beyond EMA 9 -> signal.
/// State rebuilt in "seeding" mode never produces a signal, but a setup that would have fired is consumed.
/// </summary>
public sealed class ShatkonEngine
{
    private readonly ShatkonOptions _o;
    private readonly ILogger<ShatkonEngine> _log;
    private readonly object _lock = new();

    public bool IsSeeding { get; set; }
    public event Action<string>? Notify;

    // ---- EMA / candle memory
    private double _ema, _emaSum; private int _emaCount;
    private double? _prevEma; private decimal? _prevClose;
    private DateTimeOffset _lastCandle;

    // ---- day state
    private DateOnly _day; private bool _haveDay;
    private decimal _dayHigh, _dayLow, _dayClose;
    private PivotLevels? _lv;
    private bool _firstOfDay;
    private readonly List<Pending> _pending = new();
    private readonly HashSet<string> _used = new();          // "R1|U": this breakout already produced / consumed a setup
    private readonly Dictionary<string, Watch> _watches = new();
    private readonly HashSet<string> _blocked = new();       // R3 / S3 that just traded: re-armed once price leaves the band

    public PivotLevels? Levels { get { lock (_lock) return _lv; } }
    public double? CurrentEma { get { lock (_lock) return _emaCount >= _o.EmaPeriod ? _ema : null; } }

    private sealed class Pending
    {
        public required string Name; public required decimal Value; public required bool Bull;
        public required DateTimeOffset StartedAt; public required bool EmaBeyondAtStart; public required string Origin;
        public int Age;
    }

    private sealed class Watch
    {
        public required string Name; public required decimal Value; public int Age;
        public readonly List<Candle> Candles = new();
    }

    public ShatkonEngine(IOptions<ShatkonOptions> options, ILogger<ShatkonEngine> log) { _o = options.Value; _log = log; }

    public void Reset()
    {
        lock (_lock)
        {
            _ema = 0; _emaSum = 0; _emaCount = 0; _prevEma = null; _prevClose = null; _lastCandle = default;
            _haveDay = false; _lv = null; _pending.Clear(); _used.Clear(); _watches.Clear(); _blocked.Clear();
        }
    }

    public void EndSeeding()
    {
        lock (_lock)
        {
            IsSeeding = false;
            _log.LogInformation("[SEED] Done. EMA{P} {Ema}; levels: {Lv}; pending setups {Pend}; R3/S3 watches {W}.",
                _o.EmaPeriod, _emaCount >= _o.EmaPeriod ? _ema.ToString("N2") : "not ready", _lv?.ToString() ?? "none yet", _pending.Count, _watches.Count);
        }
    }

    private void Say(string stage, string msg, bool notify = false)
    {
        var line = IsSeeding ? $"[{stage}] (replay) {msg}" : $"[{stage}] {msg}";
        _log.LogInformation("{Line}", line);
        if (notify && !IsSeeding && _o.NotifyStages) Notify?.Invoke($"SHATKON · {msg}");
    }

    // ================================================================== candle
    public ShatkonCandleResult OnCandleClosed(Candle c)
    {
        lock (_lock)
        {
            if (c.OpenTime <= _lastCandle) return default;
            _lastCandle = c.OpenTime;
            var day = SharedModels.MarketTime.DateOf(c.OpenTime);
            var hhmm = SharedModels.MarketTime.ToIst(c.OpenTime).ToString("HH:mm");

            if (!_haveDay || day != _day) RollDay(day);
            _dayHigh = _firstOfDay ? c.High : Math.Max(_dayHigh, c.High);
            _dayLow = _firstOfDay ? c.Low : Math.Min(_dayLow, c.Low);
            _dayClose = c.Close;

            var prevEma = _prevEma;
            var ema = UpdateEma((double)c.Close);
            var ready = _emaCount >= _o.EmaPeriod;
            var close = c.Close;
            var prevClose = _prevClose ?? c.Open;
            var first = _firstOfDay;
            _firstOfDay = false;
            _prevClose = close;
            if (ready) _prevEma = ema;

            if (_o.VerboseCandleLog && !IsSeeding)
                _log.LogInformation("[CANDLE] {Time} O {O:N2} H {H:N2} L {L:N2} C {C:N2} | EMA{P} {Ema} | pending {Pend} | watches {W}",
                    hhmm, c.Open, c.High, c.Low, close, _o.EmaPeriod, ready ? ema.ToString("N2") : "warming up", _pending.Count, _watches.Count);

            if (_lv is null) { if (first) Say("LEVELS", "No previous trading day in the history yet -- no pivots today."); return default; }
            if (!ready || prevEma is null) return default;

            var lv = _lv;
            var range = lv.Range;
            var d = (decimal)ema;
            var dPrev = (decimal)prevEma.Value;

            // ---- 1. expire / cancel pending setups and re-arm used breakouts
            foreach (var key in _used.ToList())
            {
                var parts = key.Split('|');
                var v = lv.Get(parts[0]);
                if (parts[1] == "U" ? close < v : close > v) { _used.Remove(key); Say("REARM", $"{parts[0]} {(parts[1] == "U" ? "upside" : "downside")} breakout re-armed: price closed back across {v:N2} ({close:N2})."); }
            }
            foreach (var p in _pending.ToList())
            {
                p.Age++;
                if (p.Bull ? close < p.Value : close > p.Value)
                {
                    Say("CANCEL", $"{Dir(p.Bull)} setup on {p.Name} {p.Value:N2} cancelled: price closed back {(p.Bull ? "below" : "above")} it ({close:N2}) before EMA confirmation.", true);
                    _pending.Remove(p);
                }
                else if (p.Age > _o.SetupMaxCandles)
                {
                    Say("EXPIRE", $"{Dir(p.Bull)} setup on {p.Name} {p.Value:N2} dropped: EMA {_o.EmaPeriod} did not confirm within {_o.SetupMaxCandles} candles.", true);
                    _pending.Remove(p);
                    _used.Add(Key(p.Name, p.Bull));
                }
            }

            // ---- 2. opening gap (first candle of the day) or normal price break
            var gapHandled = false;
            if (first) gapHandled = HandleGap(c, prevClose, prevEma.Value, ema);
            if (!gapHandled) FindNewBreaks(prevClose, close, d, hhmm);

            // ---- 3. EMA confirmation of the pending normal setups
            ShatkonSignal? entry = ConfirmPending(c, d, dPrev, hhmm);

            // ---- 4. R3 / S3 consolidation breakouts
            var r3 = HandleWatches(c, d, hhmm);
            if (entry is null) entry = r3;
            else if (r3 is not null) Say("SKIP", $"R3/S3 signal ({r3.Summary}) dropped: a normal pivot signal fired on the same candle.");

            if (entry is null) return default;
            if (IsSeeding) { Say("SIGNAL", $"{entry.Summary} -- replay only, no trade."); return default; }
            Say("SIGNAL", entry.Summary, true);
            return new ShatkonCandleResult(entry);
        }
    }

    // ------------------------------------------------------------------ day roll / pivots
    private void RollDay(DateOnly day)
    {
        if (_haveDay)
        {
            _lv = PivotLevels.Build(day, _day, _dayHigh, _dayLow, _dayClose);
            Say("LEVELS", $"{day:ddd dd-MMM-yyyy}: {_lv}");
        }
        _day = day; _haveDay = true; _firstOfDay = true;
        _pending.Clear(); _used.Clear(); _watches.Clear(); _blocked.Clear();
    }

    private double UpdateEma(double x)
    {
        var n = Math.Max(1, _o.EmaPeriod); var k = 2.0 / (n + 1);
        _emaCount++;
        if (_emaCount < n) { _emaSum += x; _ema = x; }
        else if (_emaCount == n) { _emaSum += x; _ema = _emaSum / n; }
        else _ema = x * k + _ema * (1 - k);
        return _ema;
    }

    private static string Key(string name, bool bull) => $"{name}|{(bull ? "U" : "D")}";
    private static string Dir(bool bull) => bull ? "Bullish" : "Bearish";

    // ------------------------------------------------------------------ opening gap
    private bool HandleGap(Candle c, decimal prevDayClose, double prevEma, double ema)
    {
        var lv = _lv!;
        var open = c.Open;
        var up = lv.Ascending.Where(l => l.Value > prevDayClose && l.Value <= open).ToList();
        var down = lv.Ascending.Where(l => l.Value > open && l.Value <= prevDayClose).ToList();
        if (up.Count == 0 && down.Count == 0)
        {
            Say("GAP", $"No pivot level between yesterday's close {prevDayClose:N2} and today's open {open:N2} -- normal opening.");
            return false;
        }
        var bull = up.Count > 0;
        var crossed = bull ? up : down;
        var (name, value) = bull ? crossed.Last() : crossed.First();   // highest crossed level on a gap-up, lowest on a gap-down
        Say("GAP", $"Gap-{(bull ? "up" : "down")}: open {open:N2} vs yesterday's close {prevDayClose:N2}; crossed {string.Join(", ", crossed.Select(l => $"{l.Name} {l.Value:N2}"))} -> reference level {name} {value:N2}.", true);

        if (name is "R3" or "S3")
        {
            StartWatch(name, value, "opening gap");
            return true;
        }
        if (bull ? c.Close <= value : c.Close >= value)
        {
            Say("GAP", $"First candle closed {c.Close:N2}, back {(bull ? "below" : "above")} {name} {value:N2} -- gap setup not valid.", true);
            return true;
        }
        var emaBeyond = bull ? prevEma > (double)value : prevEma < (double)value;
        _pending.Add(new Pending { Name = name, Value = value, Bull = bull, StartedAt = c.OpenTime, EmaBeyondAtStart = emaBeyond, Origin = "gap" });
        Say("SETUP", $"{Dir(bull)} gap setup on {name} {value:N2}: first candle closed {c.Close:N2} beyond it; EMA {_o.EmaPeriod} {(emaBeyond ? "already beyond (Scenario A)" : "still on the other side (Scenario B) -- waiting for the EMA cross")} ({prevEma:N2}).", true);
        return true;
    }

    // ------------------------------------------------------------------ price breaks a normal level
    private void FindNewBreaks(decimal prevClose, decimal close, decimal ema, string hhmm)
    {
        foreach (var (name, value) in _lv!.Ascending)
        {
            if (name is "R3" or "S3") continue;
            foreach (var bull in new[] { true, false })
            {
                var broke = bull ? prevClose <= value && close > value : prevClose >= value && close < value;
                if (!broke) continue;
                if (_pending.Any(p => p.Name == name && p.Bull == bull)) continue;
                if (_used.Contains(Key(name, bull))) { Say("BREAK", $"{hhmm}: {Dir(bull)} break of {name} {value:N2} ignored -- this breakout was already used (price has not closed back across the level since)."); continue; }
                var emaBeyond = bull ? ema > value : ema < value;
                if (emaBeyond && !_o.AllowEmaAlreadyBeyond)
                {
                    Say("BREAK", $"{hhmm}: price closed {close:N2} {(bull ? "above" : "below")} {name} {value:N2} but EMA {_o.EmaPeriod} ({ema:N2}) was already beyond it -- no fresh EMA cross, ignored.");
                    continue;
                }
                _pending.Add(new Pending { Name = name, Value = value, Bull = bull, StartedAt = default, EmaBeyondAtStart = emaBeyond, Origin = "break" });
                Say("SETUP", $"{hhmm}: {Dir(bull)} setup on {name} {value:N2}: candle closed {close:N2} beyond it; EMA {_o.EmaPeriod} {ema:N2} still on the other side -- waiting for the EMA cross (max {_o.SetupMaxCandles} candles).", true);
            }
        }
    }

    // ------------------------------------------------------------------ EMA confirms the level
    private ShatkonSignal? ConfirmPending(Candle c, decimal ema, decimal prevEma, string hhmm)
    {
        var lv = _lv!;
        var close = c.Close;
        var confirmed = new List<Pending>();
        foreach (var p in _pending.ToList())
        {
            var emaBeyond = p.Bull ? ema > p.Value : ema < p.Value;
            var crossed = p.Bull ? prevEma <= p.Value : prevEma >= p.Value;
            if (!emaBeyond) continue;
            if (!crossed && !p.EmaBeyondAtStart) continue;
            confirmed.Add(p);
            Say("CONFIRM", $"{hhmm}: EMA {_o.EmaPeriod} {ema:N2} closed {(p.Bull ? "above" : "below")} {p.Name} {p.Value:N2} after {p.Age} candle(s); price {close:N2} never closed back.");
        }
        if (confirmed.Count == 0) return null;

        foreach (var p in confirmed) { _pending.Remove(p); _used.Add(Key(p.Name, p.Bull)); }

        var ok = new List<(Pending P, decimal Target)>();
        foreach (var p in confirmed)
        {
            var dist = Math.Abs(close - p.Value);
            var limit = (decimal)_o.MaxExtensionRangeFraction * lv.Range;
            if (dist > limit)
            {
                Say("SKIP", $"{p.Name} {Dir(p.Bull).ToLower()} setup skipped: price {close:N2} is {dist:N2} pts beyond the level, more than the {limit:N2} allowed ({_o.MaxExtensionRangeFraction:0.##} x range {lv.Range:N2}) -- extended.", true);
                continue;
            }
            var target = NextLevel(p.Name, p.Bull);
            if (_o.SkipIfTargetPassed && (p.Bull ? close >= target : close <= target))
            {
                Say("SKIP", $"{p.Name} {Dir(p.Bull).ToLower()} setup skipped: price {close:N2} already reached the target level {target:N2}.", true);
                continue;
            }
            ok.Add((p, target));
        }
        if (ok.Count == 0) return null;
        if (ok.Any(x => x.P.Bull) && ok.Any(x => !x.P.Bull))
        {
            Say("SKIP", "Bullish and bearish setups confirmed on the same candle -- conflicting, no trade.", true);
            return null;
        }
        var bull = ok[0].P.Bull;
        var best = bull ? ok.OrderByDescending(x => x.P.Value).First() : ok.OrderBy(x => x.P.Value).First();
        if (ok.Count > 1)
            Say("PICK", $"{ok.Count} levels confirmed together ({string.Join(", ", ok.Select(x => x.P.Name))}); using the {(bull ? "highest" : "lowest")}: {best.P.Name}.");

        var summary = $"{Dir(bull)} {best.P.Name} {best.P.Value:N2} breakout confirmed by EMA {_o.EmaPeriod} {ema:N2} ({best.P.Origin}); spot {close:N2}, reference target {best.Target:N2}";
        return new ShatkonSignal(bull, $"{best.P.Name} {(bull ? "up" : "down")} breakout", best.P.Name, best.P.Value, c.OpenTime, close, (double)ema, best.Target, summary);
    }

    /// <summary>The next pivot in the trade direction (the underlying reference target).</summary>
    private decimal NextLevel(string name, bool bull)
    {
        var list = _lv!.Ascending;
        var i = list.ToList().FindIndex(l => l.Name == name);
        if (bull) return i + 1 < list.Count ? list[i + 1].Value : _lv.R3 + 2 * (_lv.R3 - _lv.R2);
        return i - 1 >= 0 ? list[i - 1].Value : _lv.S3 - 2 * (_lv.S2 - _lv.S3);
    }

    // ------------------------------------------------------------------ R3 / S3
    private void StartWatch(string name, decimal value, string why)
    {
        if (_watches.ContainsKey(name)) return;
        _watches[name] = new Watch { Name = name, Value = value };
        Say("R3S3", $"{name} {value:N2} watch started ({why}); waiting for {_o.RollingRangeCandles}+ candles of consolidation (max {_o.R3WatchMaxCandles}).", true);
    }

    private ShatkonSignal? HandleWatches(Candle c, decimal ema, string hhmm)
    {
        var lv = _lv!;
        var close = c.Close;
        var band = (decimal)_o.R3ApproachRangeFraction * lv.Range;

        foreach (var name in new[] { "R3", "S3" })
        {
            var value = lv.Get(name);
            if (_blocked.Contains(name) && Math.Abs(close - value) > 2 * band)
            {
                _blocked.Remove(name);
                Say("R3S3", $"{name} re-armed: price {close:N2} left the {name} band.");
            }
            var reached = (name == "R3" ? c.High >= value - band : c.Low <= value + band) && Math.Abs(close - value) <= 2 * band;   // approached AND still inside the zone (else it would end at once and restart every candle)
            if (!_watches.ContainsKey(name) && !_blocked.Contains(name) && reached)
                StartWatch(name, value, $"price {(name == "R3" ? "high" : "low")} {(name == "R3" ? c.High : c.Low):N2} reached the {band:N2}-pt approach zone");
        }

        ShatkonSignal? signal = null;
        foreach (var w in _watches.Values.ToList())
        {
            var n = Math.Max(2, _o.RollingRangeCandles);
            w.Age++;
            if (w.Candles.Count >= n && signal is null)
            {
                var last = w.Candles.TakeLast(n).ToList();
                var hi = last.Max(x => x.High); var lo = last.Min(x => x.Low); var size = hi - lo;
                var up = close > hi; var dn = close < lo;
                Say("R3S3", $"{hhmm}: {w.Name} rolling {n}-candle range {lo:N2} - {hi:N2} ({size:N2} pts); close {close:N2}, EMA {ema:N2}.");
                if (up || dn)
                {
                    var bull = up;
                    if (size > (decimal)_o.MaxConsolidationPoints)
                        Say("SKIP", $"{w.Name} {(bull ? "up" : "down")} breakout skipped: range {size:N2} pts is wider than {_o.MaxConsolidationPoints:0.#} -- consolidation unclear.", true);
                    else if (bull ? close <= ema : close >= ema)
                        Say("SKIP", $"{w.Name} {(bull ? "up" : "down")} breakout skipped: candle closed {close:N2} but on the wrong side of EMA {_o.EmaPeriod} ({ema:N2}) -- no trade.", true);
                    else
                    {
                        var target = RangeTarget(w.Name, bull);
                        var outward = (w.Name == "R3" && bull) || (w.Name == "S3" && !bull);
                        var summary = $"{Dir(bull)} {w.Name} {(outward ? "outward" : "inward")} range breakout: close {close:N2} beyond {(bull ? hi : lo):N2} and EMA {_o.EmaPeriod} {ema:N2}; reference target {target:N2}";
                        signal = new ShatkonSignal(bull, $"{w.Name} range breakout {(bull ? "up" : "down")}", w.Name, w.Value, c.OpenTime, close, (double)ema, target, summary);
                        _watches.Remove(w.Name);
                        _blocked.Add(w.Name);
                        continue;
                    }
                }
            }
            w.Candles.Add(c);
            if (w.Age > _o.R3WatchMaxCandles)
            {
                Say("R3S3", $"{w.Name} watch ended: no breakout within {_o.R3WatchMaxCandles} candles.", true);
                _watches.Remove(w.Name);
            }
            else if (Math.Abs(close - w.Value) > 2 * band)
            {
                Say("R3S3", $"{w.Name} watch ended: price {close:N2} left the {w.Name} zone without a valid breakout.", true);
                _watches.Remove(w.Name);
            }
        }
        return signal;
    }

    private decimal RangeTarget(string name, bool bull)
    {
        var lv = _lv!;
        if (name == "R3") return bull ? lv.R3 + 2 * (lv.R3 - lv.R2) : lv.R2;
        return bull ? lv.S2 : lv.S3 - 2 * (lv.S2 - lv.S3);
    }
}

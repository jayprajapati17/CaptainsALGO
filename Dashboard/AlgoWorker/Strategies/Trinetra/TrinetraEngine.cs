using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// The TRINETRA state machine. Feed it every CLOSED 5-minute Nifty candle in time order (history first, then live); it builds the 15M and
/// 1H candles itself and walks one setup at a time through
///   1H sweep -> 15M secondary sweep + displacement + MSS + FVG -> 5M OB/FVG overlap -> retest + rejection candle -> trigger.
/// Everything is evaluated on completed candles only. A bearish setup is the bullish logic run on mirrored candles, so both sides share one code path.
/// While <see cref="IsSeeding"/> is true the state is rebuilt but no trade is ever raised; a trigger that fires in the replay still consumes its setup,
/// so a restart never trades the same setup twice. Every decision is logged (logs/trinetra-*.log).
/// </summary>
public sealed class TrinetraEngine
{
    private const int Max5 = 2600, Max15 = 900, Max1h = 300;

    private readonly object _lock = new();
    private readonly TrinetraOptions _o;
    private readonly ILogger<TrinetraEngine> _log;

    private readonly List<TfBar> _b5 = new();
    private readonly List<TfBar> _b15 = new();
    private readonly List<TfBar> _b1h = new();
    private readonly BarAggregator _a15 = new(15);
    private readonly BarAggregator _a1h = new(60);
    private readonly Dictionary<DateOnly, DayRange> _days = new();

    private DateOnly _curDay;
    private int _session;
    private DateTime _last5Start = DateTime.MinValue;

    private HtfSetup? _setup;
    private Pending15m? _pending;
    private Confirmation15m? _conf;
    private Zone? _zone;
    private ArmedTrigger? _armed;
    private int _setupSeq;

    private sealed class DayRange { public decimal High; public decimal Low; public int Index; }

    public bool IsSeeding { get; set; }

    /// <summary>A stage change worth telling the person about (not raised during the history replay).</summary>
    public event Action<string>? Notify;

    public TrinetraEngine(IOptions<TrinetraOptions> options, ILogger<TrinetraEngine> logger)
    {
        _o = options.Value;
        _log = logger;
    }

    public int CurrentSession { get { lock (_lock) return _session; } }

    /// <summary>The engine's own session number of a trading date, or null when that date is not in the replayed history.</summary>
    public int? SessionIndexOf(DateOnly day)
    {
        lock (_lock) return _days.TryGetValue(day, out var d) ? d.Index : null;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _b5.Clear(); _b15.Clear(); _b1h.Clear(); _a15.Reset(); _a1h.Reset(); _days.Clear();
            _curDay = default; _session = 0; _last5Start = DateTime.MinValue;
            _setup = null; _pending = null; _conf = null; _zone = null; _armed = null;
            _log.LogInformation("[ENGINE] Reset: all candles and setup state cleared.");
        }
    }

    public void EndSeeding()
    {
        lock (_lock)
        {
            IsSeeding = false;
            if (_armed is not null)
            {
                Say("ENGINE", $"Replay finished with an armed trigger (level {_armed.Level:N2}); it is discarded -- a restart never trades on something that already happened.", false);
                _armed = null;
            }
            Say("ENGINE", $"Replay finished: {_b5.Count} x 5M, {_b15.Count} x 15M, {_b1h.Count} x 1H candles over {_days.Count} sessions. State -> {Describe()}", false);
        }
    }

    public string DescribeState()
    {
        lock (_lock) return Describe();
    }

    // ================================================================== entry point: one closed 5M candle
    public TrinetraCandleResult OnCandleClosed(Candle candle)
    {
        lock (_lock)
        {
            var five = TfBar.From5Min(candle);
            if (five.Start <= _last5Start)
            {
                if (!IsSeeding) _log.LogDebug("[5M] candle {Start:dd-MMM HH:mm} ignored: already processed (last {Last:dd-MMM HH:mm}).", five.Start, _last5Start);
                return default;
            }
            _last5Start = five.Start;

            var newSession = false;
            if (five.Day != _curDay) { StartSession(five); newSession = true; }

            _b5.Add(five);
            if (_b5.Count > Max5) _b5.RemoveAt(0);
            var day = _days[five.Day];
            day.High = Math.Max(day.High, five.High);
            day.Low = Math.Min(day.Low, five.Low);

            if (Verbose) _log.LogInformation("[5M] closed {TfBar}", five);

            // 15M first, then 1H: a 15M candle that ends in the sweep hour must not confirm the setup that hour creates.
            foreach (var b in _a15.Add(five)) On15mClosed(b);
            foreach (var b in _a1h.Add(five)) On1hClosed(b);

            var trade = On5mClosed();
            return new TrinetraCandleResult(newSession, _session, trade);
        }
    }

    // ================================================================== entry point: live index tick (trigger)
    public TrinetraTrade? OnSpotTick(decimal price, DateTimeOffset time)
    {
        lock (_lock)
        {
            if (IsSeeding || _armed is null || _setup is null || _zone is null || _conf is null) return null;
            var bull = _setup.Bullish;
            var broke = bull ? price > _armed.Level : price < _armed.Level;
            if (!broke) return null;
            var at = AlgoData.Models.MarketTime.ToIst(time).DateTime;
            Say("TRIGGER", $"Tick {price:N2} broke the confirmation candle's {(bull ? "high" : "low")} {_armed.Level:N2}.", false);
            return Fire(price, at);
        }
    }

    private bool Verbose => _o.VerboseCandleLog && !IsSeeding;

    private void Say(string stage, string msg, bool notify)
    {
        _log.LogInformation("{Replay}[{Stage}] {Message}", IsSeeding ? "(replay) " : "", stage, msg);
        if (notify && !IsSeeding && _o.NotifyStages) Notify?.Invoke($"TRINETRA {stage}: {msg}");
    }

    // ================================================================== sessions
    private void StartSession(TfBar first)
    {
        var firstEver = _curDay == default;
        _curDay = first.Day;
        _session++;
        _days[first.Day] = new DayRange { High = first.High, Low = first.Low, Index = _session };
        if (firstEver) return;

        Say("SESSION", $"Session #{_session} {first.Day:ddd dd-MMM-yyyy} opened at {first.Open:N2}. Active state: {Describe()}", false);

        if (_armed is not null)
        {
            Say("SESSION", $"Armed trigger (level {_armed.Level:N2}) cancelled: entry triggers are never kept overnight.", false);
            _armed = null;
        }

        if (_setup is null) return;
        var bull = _setup.Bullish;
        var open = first.Open;

        if (_conf is null)
        {
            var age = _session - _setup.CreatedSession;
            if (age >= _o.SetupLifetimeSessions) { ClearAll($"1H setup #{_setup.Id} expired: it is {age} sessions old (limit {_o.SetupLifetimeSessions}) without a 15M confirmation"); return; }
            if (bull ? open < _setup.Extreme : open > _setup.Extreme)
            { ClearAll($"gap: the session opened at {open:N2}, beyond the 1H sweep extreme {_setup.Extreme:N2}"); return; }
            return;
        }

        var zoneAge = _session - _conf.Session;
        if (zoneAge >= _o.ZoneLifetimeSessions) { ClearAll($"zone window expired: confirmation is {zoneAge} sessions old (limit {_o.ZoneLifetimeSessions})"); return; }
        if (bull ? open < _conf.SweepExtreme : open > _conf.SweepExtreme)
        { ClearAll($"gap: open {open:N2} is beyond the 15M sweep extreme {_conf.SweepExtreme:N2} -- structure invalid"); return; }
        if (_zone is not null && (bull ? open < _zone.Low : open > _zone.High))
        { ClearAll($"gap: open {open:N2} is beyond the far edge of the zone {_zone.Low:N2}-{_zone.High:N2} -- cancelled"); return; }
        if (_conf.TargetContext is { } t && (bull ? open >= t : open <= t))
        { ClearAll($"gap: open {open:N2} is already beyond the target context {t:N2} -- the move is done, not chasing"); return; }
        Say("SESSION", "Setup revalidated for the new session: still alive.", false);
    }

    // ================================================================== 1H: major liquidity sweep
    private void On1hClosed(TfBar bar)
    {
        _b1h.Add(bar);
        if (_b1h.Count > Max1h) _b1h.RemoveAt(0);
        if (Verbose) _log.LogInformation("[1H] closed {TfBar}", bar);

        if (_setup is not null && _conf is null)
        {
            var bull = _setup.Bullish;
            if (bull ? bar.Close < _setup.Extreme : bar.Close > _setup.Extreme)
            {
                ClearAll($"1H candle closed at {bar.Close:N2}, beyond the sweep extreme {_setup.Extreme:N2} of setup #{_setup.Id}");
            }
        }

        var bullSweep = Detect1hSweep(true);
        var bearSweep = Detect1hSweep(false);
        if (bullSweep is not null && bearSweep is not null)
        {
            Say("1H", $"Candle {bar} swept liquidity on BOTH sides ({bullSweep.Kind} {bullSweep.Price:N2} and {bearSweep.Kind} {bearSweep.Price:N2}); ambiguous, ignored.", false);
            return;
        }
        var found = bullSweep ?? bearSweep;
        if (found is null) return;
        var isBull = bullSweep is not null;

        if (_conf is not null)
        {
            Say("1H", $"{(isBull ? "Bullish" : "Bearish")} sweep of {found.Kind} {found.Price:N2} seen, but a confirmed setup is already active -- ignored.", false);
            return;
        }
        if (_setup is not null)
        {
            if (_setup.Bullish == isBull)
            {
                Say("1H", $"Another {(isBull ? "bullish" : "bearish")} sweep ({found.Kind} {found.Price:N2}) while setup #{_setup.Id} is being followed -- ignored.", false);
                return;
            }
            ClearAll($"replaced by an opposite 1H sweep ({found.Kind} {found.Price:N2})");
        }

        _setup = new HtfSetup { Id = ++_setupSeq, Bullish = isBull, Level = found, Sweep = bar, CreatedSession = _session };
        Say("1H", $"SETUP #{_setup.Id} {(isBull ? "BULLISH" : "BEARISH")}: {found.Detail}. Sweep candle {bar}. Invalidation: a 1H close beyond {_setup.Extreme:N2}. Valid for {_o.SetupLifetimeSessions} sessions (this one is #1).", true);
    }

    /// <summary>Tests the just-closed 1H candle against every liquidity level on one side. Returns the level it swept, or null.</summary>
    private LiquidityLevel? Detect1hSweep(bool bull)
    {
        var o = Orient(_b1h, bull);
        var n = o.Count;
        if (n < 2) return null;
        var bar = o[n - 1];
        var day = _b1h[n - 1].Day;
        var cands = new List<(int Rank, decimal P, LiquidityLevel L)>();

        // previous day high / low
        var prev = PreviousDay(day);
        if (prev is not null)
        {
            var p = bull ? prev.Low : -prev.High;
            var kind = bull ? "PDL" : "PDH";
            cands.Add((0, p, new LiquidityLevel(kind, bull ? p : -p, $"{kind} {(bull ? p : -p):N2} (previous day)")));
        }

        // confirmed 1H swings + equal highs / lows
        int left = Math.Max(1, _o.Swing1hLeft), right = Math.Max(1, _o.Swing1hRight);
        var swings = new List<decimal>();
        for (var i = Math.Max(left, n - 1 - _o.LevelLookback1h); i <= n - 2 - right; i++)
            if (IsSwingLow(o, i, left, right)) swings.Add(o[i].Low);
        foreach (var s in swings.Distinct())
        {
            var real = bull ? s : -s;
            cands.Add((2, s, new LiquidityLevel(bull ? "SWING-LOW" : "SWING-HIGH", real, $"1H {(bull ? "swing low" : "swing high")} {real:N2}")));
        }
        var tol = (decimal)_o.EqualTolerancePercent / 100m;
        foreach (var s in swings.Distinct())
        {
            var peers = swings.Where(x => x != s && Math.Abs(x - s) <= Math.Abs(s) * tol).ToList();
            if (peers.Count == 0) continue;
            var lvl = Math.Min(s, peers.Min());
            var real = bull ? lvl : -lvl;
            var kind = bull ? "EQL" : "EQH";
            cands.Add((1, lvl, new LiquidityLevel(kind, real, $"{kind} {real:N2} ({peers.Count + 1} equal {(bull ? "lows" : "highs")})")));
        }

        var depth = (decimal)_o.MinSweepDepthPoints;
        var swept = cands.Where(c => bar.Low < c.P - depth && bar.Close > c.P).ToList();
        if (swept.Count == 0) return null;
        var pick = swept.OrderBy(c => c.Rank).ThenByDescending(c => c.P).First();
        if (swept.Count > 1)
            Say("1H", $"{(bull ? "Bullish" : "Bearish")}: candle swept {swept.Count} levels ({string.Join(", ", swept.Select(s => s.L.Detail))}); using {pick.L.Kind} by priority PD > EQ > swing.", false);
        return pick.L;
    }

    // ================================================================== 15M: secondary sweep, displacement, MSS, FVG
    private void On15mClosed(TfBar bar)
    {
        _b15.Add(bar);
        if (_b15.Count > Max15) _b15.RemoveAt(0);
        if (Verbose) _log.LogInformation("[15M] closed {TfBar}", bar);
        if (_setup is null || _conf is not null) return;
        if (bar.Start < _setup.Sweep.End) return;     // inside the sweep hour itself

        var bull = _setup.Bullish;
        var o = Orient(_b15, bull);
        var n = o.Count;
        var cur = o[n - 1];
        int left = Math.Max(1, _o.Swing15mLeft), right = Math.Max(1, _o.Swing15mRight);
        var atr = Atr(o, n - 1);

        if (_pending is null)
        {
            var depth = (decimal)_o.MinSweep15mDepthPoints;
            var levels = new List<decimal>();
            for (var i = Math.Max(left, n - 1 - _o.SweepLookback15m); i <= n - 2 - right; i++)
                if (IsSwingLow(o, i, left, right)) levels.Add(o[i].Low);
            var tol = (decimal)_o.EqualTolerancePercent / 100m;
            foreach (var s in levels.ToList())
            {
                var peers = levels.Where(x => x != s && Math.Abs(x - s) <= Math.Abs(s) * tol).ToList();
                if (peers.Count > 0) levels.Add(Math.Min(s, peers.Min()));
            }

            decimal? best = null; var bestDist = decimal.MaxValue;
            foreach (var l in levels.Distinct())
            {
                if (!(cur.Low < l - depth && cur.Close > l)) continue;
                var real = bull ? l : -l;
                var dist = Math.Abs(real - _setup.Level.Price);
                var inSweepRange = real >= _setup.Sweep.Low && real <= _setup.Sweep.High;
                var nearby = dist <= (decimal)_o.Nearby15mAtrMult * atr || inSweepRange;
                if (!nearby)
                {
                    Say("15M", $"Candle {bar} swept a 15M level {real:N2} but it is {dist:N2} pts from the 1H level {_setup.Level.Price:N2} (limit {(decimal)_o.Nearby15mAtrMult * atr:N2}) -- not nearby, ignored.", false);
                    continue;
                }
                if (dist < bestDist) { best = l; bestDist = dist; }
            }
            if (best is null)
            {
                if (Verbose) _log.LogInformation("[15M] setup #{Id}: no secondary sweep on this candle.", _setup.Id);
                return;
            }

            // market-structure reference: the most recent confirmed swing high before the sweep candle
            decimal? mss = null;
            for (var i = Math.Min(n - 2, n - 1 - right); i >= Math.Max(left, n - 1 - _o.SweepLookback15m); i--)
                if (IsSwingHigh(o, i, left, right)) { mss = o[i].High; break; }
            if (mss is null)
            {
                Say("15M", $"Secondary sweep of {(bull ? best.Value : -best.Value):N2} found but there is no confirmed 15M swing {(bull ? "high" : "low")} to break (MSS reference) -- ignored.", false);
                return;
            }

            _pending = new Pending15m
            {
                Level = bull ? best.Value : -best.Value,
                SweepBar = _b15[n - 1],
                SweepIndex = n - 1,
                MssLevel = bull ? mss.Value : -mss.Value
            };
            Say("15M", $"Setup #{_setup.Id}: SECONDARY SWEEP of 15M level {_pending.Level:N2} by {_b15[n - 1]} (closed back {(bull ? "above" : "below")}). Waiting up to {_o.Confirm15mMaxCandles} candles for displacement, a close {(bull ? "above" : "below")} MSS {_pending.MssLevel:N2} and an FVG.", false);
            return;
        }

        // ---- a secondary sweep is pending: look for displacement + MSS + FVG
        var p = _pending;
        if (n - 1 <= p.SweepIndex) return;
        p.Waited++;
        var sweepLowO = bull ? p.SweepBar.Low : -p.SweepBar.High;
        if (cur.Close < sweepLowO)
        {
            Say("15M", $"Pending sweep cancelled: 15M close {(bull ? cur.Close : -cur.Close):N2} is beyond the sweep extreme {(bull ? sweepLowO : -sweepLowO):N2}.", false);
            _pending = null;
            return;
        }
        if (p.Waited > _o.Confirm15mMaxCandles)
        {
            Say("15M", $"Pending sweep expired: no confirmation within {_o.Confirm15mMaxCandles} candles.", false);
            _pending = null;
            return;
        }

        var mssO = bull ? p.MssLevel : -p.MssLevel;
        if (!(cur.Close > mssO))
        {
            if (Verbose) _log.LogInformation("[15M] setup #{Id}: waiting for MSS -- close {Close:N2} vs MSS level {Mss:N2} (candle {W}/{Max}).", _setup.Id, bull ? cur.Close : -cur.Close, p.MssLevel, p.Waited, _o.Confirm15mMaxCandles);
            return;
        }

        var dispIdx = -1;
        for (var k = p.SweepIndex + 1; k <= n - 1; k++)
        {
            var d = o[k];
            if (d.Close <= d.Open || d.Range <= 0) continue;
            if (d.Body < (decimal)_o.DisplacementAtrMult * Atr(o, k)) continue;
            if ((d.Close - d.Low) / d.Range < 1m - (decimal)_o.DisplacementCloseZone) continue;
            dispIdx = k; break;
        }
        var fvgIdx = -1; decimal fvgLo = 0, fvgHi = 0;
        for (var i = p.SweepIndex; i <= n - 3; i++)
        {
            var gap = o[i + 2].Low - o[i].High;
            if (gap > 0 && gap >= (decimal)_o.FvgMinAtrMult * Atr(o, i + 2)) { fvgIdx = i; fvgLo = o[i].High; fvgHi = o[i + 2].Low; break; }
        }
        if (dispIdx < 0 || fvgIdx < 0)
        {
            Say("15M", $"Setup #{_setup.Id}: MSS broke ({(bull ? cur.Close : -cur.Close):N2} vs {p.MssLevel:N2}) but {(dispIdx < 0 ? "no displacement candle" : "displacement ok")} / {(fvgIdx < 0 ? "no valid FVG" : "FVG ok")} yet (candle {p.Waited}/{_o.Confirm15mMaxCandles}).", false);
            return;
        }

        decimal? target = TargetContext(bull, cur.Close);   // cur is already in the oriented space
        _conf = new Confirmation15m
        {
            ConfirmedAt = bar.End,
            Session = _session,
            WindowStart = p.SweepBar.Start,
            SweepLevel = p.Level,
            SweepExtreme = bull ? p.SweepBar.Low : p.SweepBar.High,
            MssLevel = p.MssLevel,
            TargetContext = target
        };
        _pending = null;
        Say("15M", $"SETUP #{_setup.Id} CONFIRMED {(bull ? "BULLISH" : "BEARISH")} at {bar.End:dd-MMM HH:mm}: secondary sweep {p.Level:N2} (extreme {_conf.SweepExtreme:N2}), displacement candle {_b15[dispIdx].Start:HH:mm}, MSS close {(bull ? cur.Close : -cur.Close):N2} beyond {p.MssLevel:N2}, FVG {(bull ? fvgLo : -fvgHi):N2}-{(bull ? fvgHi : -fvgLo):N2}. 1H target context: {(target is null ? "none found" : target.Value.ToString("N2"))}. Zone window: {_o.ZoneLifetimeSessions} sessions (this one is #1).", true);
    }

    /// <summary>Nearest buy-side liquidity (bullish) / sell-side (bearish) above the current price: a 1H swing or the previous day's extreme. Real prices.</summary>
    private decimal? TargetContext(bool bull, decimal orientedPrice)
    {
        var o = Orient(_b1h, bull);
        var n = o.Count;
        int left = Math.Max(1, _o.Swing1hLeft), right = Math.Max(1, _o.Swing1hRight);
        decimal? best = null;
        for (var i = Math.Max(left, n - 1 - _o.LevelLookback1h); i <= n - 1 - right; i++)
            if (IsSwingHigh(o, i, left, right) && o[i].High > orientedPrice && (best is null || o[i].High < best)) best = o[i].High;
        var day = _b1h.Count > 0 ? _b1h[^1].Day : _curDay;
        var prev = PreviousDay(day);
        if (prev is not null)
        {
            var pd = bull ? prev.High : -prev.Low;
            if (pd > orientedPrice && (best is null || pd < best)) best = pd;
        }
        return best is null ? null : (bull ? best : -best);
    }

    // ================================================================== 5M: zone, retest, trigger
    private TrinetraTrade? On5mClosed()
    {
        if (_setup is null || _conf is null) return null;
        var bull = _setup.Bullish;
        var o = Orient(_b5, bull);
        var n = o.Count;
        var cur = o[n - 1];
        var real = _b5[n - 1];

        // ---- structural invalidation first
        var extremeO = bull ? _conf.SweepExtreme : -_conf.SweepExtreme;
        if (cur.Close < extremeO)
        { ClearAll($"5M close {real.Close:N2} is beyond the 15M sweep extreme {_conf.SweepExtreme:N2} -- structure invalid"); return null; }
        if (_conf.TargetContext is { } t && (bull ? real.High >= t : real.Low <= t))
        { ClearAll($"price reached the 1H target context {t:N2} before an entry -- the move is done"); return null; }
        if (_zone is not null && (bull ? real.Close < _zone.Low : real.Close > _zone.High))
        { ClearAll($"5M close {real.Close:N2} is beyond the far edge of the zone {_zone.Low:N2}-{_zone.High:N2} -- zone invalidated"); return null; }

        // ---- armed trigger from an earlier candle
        if (_armed is not null)
        {
            var levelO = bull ? _armed.Level : -_armed.Level;
            if (cur.High > levelO)
            {
                Say("TRIGGER", $"Candle {real} broke the confirmation candle's {(bull ? "high" : "low")} {_armed.Level:N2} (seen at candle close; no tick caught it).", false);
                return Fire(_armed.Level, real.End);
            }
            _armed.CandlesSeen++;
            if (_armed.CandlesSeen >= _o.TriggerCandles)
            {
                Say("TRIGGER", $"Trigger {_armed.Level:N2} not broken within {_o.TriggerCandles} candles -- cancelled. The zone stays valid: waiting for a fresh retest and rejection candle.", false);
                _armed = null;
            }
            else if (Verbose) _log.LogInformation("[TRIGGER] waiting: {Seen}/{Max} candles, level {Level:N2}, candle high/low {H:N2}/{L:N2}.", _armed.CandlesSeen, _o.TriggerCandles, real.High, real.Low);
            return null;
        }

        // ---- no zone yet: look for OB + FVG overlap
        if (_zone is null)
        {
            _zone = FindZone(o, bull);
            if (_zone is not null)
                Say("ZONE", $"Setup #{_setup.Id}: ENTRY ZONE {_zone.Low:N2}-{_zone.High:N2} = overlap of the order block {_zone.ObLow:N2}-{_zone.ObHigh:N2} (candle {_zone.ObTime:dd-MMM HH:mm}) and the FVG {_zone.FvgLow:N2}-{_zone.FvgHigh:N2}. Formed {_zone.FormedAt:HH:mm}; waiting for a retest + rejection candle.", true);
            else if (Verbose) _log.LogInformation("[ZONE] setup #{Id}: no qualifying OB + FVG overlap yet.", _setup.Id);
            return null;
        }

        // ---- zone known: retest + rejection / engulfing candle
        if (real.Start < _zone.FormedAt) return null;
        var zl = bull ? _zone.Low : -_zone.High;
        var zh = bull ? _zone.High : -_zone.Low;
        var touches = cur.Low <= zh && cur.High >= zl;
        if (!touches)
        {
            if (Verbose) _log.LogInformation("[RETEST] price not in the zone {Zl:N2}-{Zh:N2}: candle {L:N2}-{H:N2}.", _zone.Low, _zone.High, real.Low, real.High);
            return null;
        }

        string? pattern = null;
        if (cur.Range > 0 && cur.Close > cur.Open && Math.Min(cur.Open, cur.Close) - cur.Low >= (decimal)_o.RejectionWickFraction * cur.Range)
            pattern = $"rejection (wick {(Math.Min(cur.Open, cur.Close) - cur.Low) / cur.Range:P0} of the range)";
        if (pattern is null && n >= 2)
        {
            var prev = o[n - 2];
            if (prev.Close < prev.Open && cur.Close > cur.Open && cur.Close > prev.Open && cur.Open <= prev.Close) pattern = "engulfing";
        }
        if (pattern is null)
        {
            Say("RETEST", $"Candle {real} is inside the zone {_zone.Low:N2}-{_zone.High:N2} but is not a {(bull ? "bullish" : "bearish")} rejection / engulfing candle.", false);
            return null;
        }

        _armed = new ArmedTrigger { Level = bull ? cur.High : -cur.High, ConfirmBar = real, Pattern = pattern };
        Say("RETEST", $"Candle {real} retested the zone {_zone.Low:N2}-{_zone.High:N2} with a {pattern}. TRIGGER ARMED: {(bull ? "buy" : "sell")} on a break {(bull ? "above" : "below")} {_armed.Level:N2} within {_o.TriggerCandles} candles.", true);
        return null;
    }

    private Zone? FindZone(List<TfBar> o, bool bull)
    {
        var n = o.Count;
        var w = o.FindIndex(b => b.Start >= _conf!.WindowStart);
        if (w < 0) return null;
        int left = Math.Max(1, _o.Swing5mLeft), right = Math.Max(1, _o.Swing5mRight);
        Zone? best = null;

        for (var k = Math.Max(w, left + right + 1); k < n; k++)
        {
            var d = o[k];
            if (d.Close <= d.Open) continue;
            if (d.Body < (decimal)_o.Displacement5mAtrMult * Atr(o, k)) continue;

            var sh = -1;
            for (var j = k - 1 - right; j >= Math.Max(left, k - 30); j--)
                if (IsSwingHigh(o, j, left, right)) { sh = j; break; }
            if (sh < 0 || d.Close <= o[sh].High) continue;   // does not break a confirmed 5M swing

            var key = d.Start.ToString("O");
            var first = _conf!.SeenCandidates.Add(key);

            var ob = -1;
            for (var j = k - 1; j >= Math.Max(0, k - _o.ObLookback5m); j--)
                if (o[j].Close < o[j].Open) { ob = j; break; }
            if (ob < 0)
            {
                if (first) Say("ZONE", $"Displacement candle {_b5[k].Start:HH:mm} broke a 5M swing but no opposite candle for an order block within {_o.ObLookback5m} candles.", false);
                continue;
            }

            var bestW = -1m; var fl = 0m; var fh = 0m; var lo = 0m; var hi = 0m; var fi = -1;
            for (var i = Math.Max(0, k - 2); i <= k; i++)
            {
                if (i + 2 >= n) continue;
                var gap = o[i + 2].Low - o[i].High;
                if (gap <= 0) continue;
                var l = Math.Max(o[ob].Low, o[i].High);
                var h = Math.Min(o[ob].High, o[i + 2].Low);
                if (h - l > bestW) { bestW = h - l; fl = o[i].High; fh = o[i + 2].Low; lo = l; hi = h; fi = i; }
            }
            if (fi < 0)
            {
                if (first) Say("ZONE", $"Displacement {_b5[k].Start:HH:mm}: order block {_b5[ob].Start:HH:mm} found but no FVG around the displacement.", false);
                continue;
            }
            if (bestW < (decimal)_o.MinZoneWidthPoints)
            {
                if (first) Say("ZONE", $"Displacement {_b5[k].Start:HH:mm}: OB {Real(o[ob].Low, bull):N2}-{Real(o[ob].High, bull):N2} and FVG {Real(fl, bull):N2}-{Real(fh, bull):N2} do not overlap enough (width {Math.Max(0, bestW):N2} < {_o.MinZoneWidthPoints:N2}) -- rejected.", false);
                continue;
            }
            var consumed = false;
            for (var m = fi + 3; m < n; m++) if (o[m].Close < lo) { consumed = true; break; }
            if (consumed)
            {
                if (first) Say("ZONE", $"Displacement {_b5[k].Start:HH:mm}: zone {Real(lo, bull):N2}-{Real(hi, bull):N2} was already closed through -- rejected.", false);
                continue;
            }

            best = new Zone
            {
                Low = bull ? lo : -hi,
                High = bull ? hi : -lo,
                ObLow = bull ? o[ob].Low : -o[ob].High,
                ObHigh = bull ? o[ob].High : -o[ob].Low,
                FvgLow = bull ? fl : -fh,
                FvgHigh = bull ? fh : -fl,
                FormedAt = _b5[fi + 2].End,
                ObTime = _b5[ob].Start
            };
        }
        return best;
    }

    // ================================================================== trigger -> trade
    private TrinetraTrade? Fire(decimal entry, DateTime at)
    {
        var setup = _setup!; var conf = _conf!; var zone = _zone!; var armed = _armed!;
        var bull = setup.Bullish;

        var o5 = Orient(_b5, bull);
        var atr = Atr(o5, o5.Count - 1);
        var buffer = Math.Max((decimal)_o.SlBufferAtrMult * atr, (decimal)_o.SlBufferMinPoints);
        var reference = bull ? zone.ObLow : zone.ObHigh;
        if (_o.UseSweepExtremeForStop) reference = bull ? Math.Min(reference, conf.SweepExtreme) : Math.Max(reference, conf.SweepExtreme);
        var sl = bull ? reference - buffer : reference + buffer;
        var risk = bull ? entry - sl : sl - entry;

        if (risk <= 0)
        {
            Say("TRIGGER", $"Rejected: stop {sl:N2} is not on the far side of the entry {entry:N2}. Trigger cancelled, zone stays.", false);
            _armed = null;
            return null;
        }
        if (_o.MinRr > 0 && conf.TargetContext is { } tc)
        {
            var room = bull ? tc - entry : entry - tc;
            if (room < (decimal)_o.MinRr * risk)
            {
                Say("TRIGGER", $"Rejected: the nearest 1H liquidity {tc:N2} is only {room:N2} pts away = {room / risk:N2}R (< {_o.MinRr:N1}R). Trigger cancelled, zone stays.", false);
                _armed = null;
                return null;
            }
        }

        var t1 = bull ? entry + (decimal)_o.Target1R * risk : entry - (decimal)_o.Target1R * risk;
        var t2 = bull ? entry + (decimal)_o.Target2R * risk : entry - (decimal)_o.Target2R * risk;
        var summary = $"{(bull ? "BULLISH" : "BEARISH")} setup #{setup.Id}: entry {entry:N2}, stop {sl:N2} (OB edge {reference:N2} {(bull ? "-" : "+")} buffer {buffer:N2}), risk {risk:N2} pts, T1 {t1:N2} ({_o.Target1R:N1}R), T2 {t2:N2} ({_o.Target2R:N1}R), 1H target context {(conf.TargetContext is null ? "none" : conf.TargetContext.Value.ToString("N2"))}.";

        var trade = new TrinetraTrade(setup.Id, bull, at, entry, sl, risk, t1, t2, zone, armed.Level, conf.TargetContext, summary);
        Say("TRIGGER", $"TRIGGERED -- {summary} Setup consumed.", true);
        _setup = null; _pending = null; _conf = null; _zone = null; _armed = null;
        return IsSeeding ? null : trade;
    }

    // ================================================================== helpers
    private void ClearAll(string reason)
    {
        Say("CANCEL", $"Setup {(_setup is null ? "" : "#" + _setup.Id + " ")}cancelled: {reason}.", true);
        _setup = null; _pending = null; _conf = null; _zone = null; _armed = null;
    }

    private string Describe()
    {
        if (_setup is null) return "waiting for a 1H sweep";
        var side = _setup.Bullish ? "BULLISH" : "BEARISH";
        var s = $"setup #{_setup.Id} {side} ({_setup.Level.Kind} {_setup.Level.Price:N2}, session age {_session - _setup.CreatedSession})";
        if (_armed is not null) return s + $" | TRIGGER ARMED at {_armed.Level:N2} ({_armed.Pattern})";
        if (_zone is not null) return s + $" | confirmed, zone {_zone.Low:N2}-{_zone.High:N2}, waiting for retest";
        if (_conf is not null) return s + " | 15M confirmed, waiting for the OB+FVG zone";
        if (_pending is not null) return s + $" | 15M sweep of {_pending.Level:N2} pending ({_pending.Waited} candles)";
        return s + " | waiting for the 15M confirmation";
    }

    private DayRange? PreviousDay(DateOnly day)
    {
        DayRange? best = null; var bestDay = DateOnly.MinValue;
        foreach (var kv in _days)
            if (kv.Key < day && kv.Key > bestDay) { best = kv.Value; bestDay = kv.Key; }
        return best;
    }

    private static List<TfBar> Orient(List<TfBar> src, bool bull) => bull ? src : src.Select(b => b.Mirror()).ToList();
    private static decimal Real(decimal oriented, bool bull) => bull ? oriented : -oriented;

    private decimal Atr(List<TfBar> bars, int end)
    {
        var period = Math.Max(2, _o.AtrPeriod);
        var from = Math.Max(1, end - period + 1);
        decimal sum = 0; var cnt = 0;
        for (var i = from; i <= end; i++)
        {
            var b = bars[i]; var pc = bars[i - 1].Close;
            sum += Math.Max(b.High - b.Low, Math.Max(Math.Abs(b.High - pc), Math.Abs(b.Low - pc)));
            cnt++;
        }
        return cnt == 0 ? bars[end].Range : sum / cnt;
    }

    private static bool IsSwingLow(List<TfBar> b, int i, int left, int right)
    {
        if (i - left < 0 || i + right >= b.Count) return false;
        for (var j = 1; j <= left; j++) if (b[i - j].Low <= b[i].Low) return false;
        for (var j = 1; j <= right; j++) if (b[i + j].Low <= b[i].Low) return false;
        return true;
    }

    private static bool IsSwingHigh(List<TfBar> b, int i, int left, int right)
    {
        if (i - left < 0 || i + right >= b.Count) return false;
        for (var j = 1; j <= left; j++) if (b[i - j].High >= b[i].High) return false;
        for (var j = 1; j <= right; j++) if (b[i + j].High >= b[i].High) return false;
        return true;
    }
}
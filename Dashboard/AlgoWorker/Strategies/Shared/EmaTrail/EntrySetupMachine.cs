namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>One closed candle of the Nifty chart at the strategy's interval.</summary>
public sealed record SetupCandle(DateTimeOffset Time, decimal Open, decimal High, decimal Low, decimal Close);

/// <summary>The rules of the entry setup. FastName / SlowName are the EMA names used in messages ("EMA 9" / "EMA 21").</summary>
public sealed record SetupRules(bool PullbackEnabled, bool RequireDirectionalConfirmation, string FastName, string SlowName);

public enum SetupEventKind
{
    /// <summary>An EMA crossover candle was recorded as the signal candle.</summary>
    CrossoverRecorded,
    /// <summary>The next candle did not confirm and the fallback (previous-candle break) is off: the signal is skipped.</summary>
    NotConfirmed,
    /// <summary>The next candle closed beyond the signal candle's High / Low: enter now, initial stop-loss = the signal candle's low / high.</summary>
    Confirmed,
    /// <summary>The next candle did not confirm: no entry yet, wait for the previous candle's High / Low to break.</summary>
    PullbackStarted,
    /// <summary>Price broke the previous completed candle's High / Low: enter now, initial stop-loss = that previous candle's low / high.</summary>
    PullbackEntry,
    /// <summary>The setup was abandoned (crossover invalidated, replaced by a new crossover, or the session ended).</summary>
    PullbackCancelled
}

public sealed record SetupEvent(SetupEventKind Kind, SignalCandle Signal, SetupCandle? Pullback = null, string? Level = null, string? Detail = null);

/// <summary>
/// The common entry rule of the EMA strategies (EMA 21/50 and EMA 9/21), as a state machine. Candles are fed when they CLOSE
/// (<see cref="OnCandleClosed"/>); the fallback entry is triggered by live index ticks (<see cref="OnTick"/>).
///
///   1. crossover candle  -> SIGNAL candle (high / low / close recorded)
///   2. the NEXT candle:  bullish: closes above the signal candle's HIGH -> CONFIRMED, enter, stop-loss = signal candle low.
///                        Otherwise (a wick above it is not enough) -> FALLBACK mode. Bearish is the mirror image (below the LOW).
///   3. fallback mode:    the reference is the immediately previous COMPLETED candle (it moves forward with every new candle).
///                        As soon as price breaks that candle's High (bearish: Low) -> enter, stop-loss = that candle's low (high).
///                        There is no wait for an EMA pullback and no time limit.
///   cancel:              the crossover is invalidated (a candle closes beyond the SLOW EMA against the trade), an opposite crossover
///                        happens, a new crossover replaces it, or the session ends while the fallback is still waiting.
///
/// Nothing here depends on the broker, the option or the clock. Bullish = buy CE, bearish = buy PE.
/// </summary>
public sealed class EntrySetupMachine
{
    private static readonly TimeSpan IstOffset = TimeSpan.FromHours(5.5);

    private enum Phase { Idle, AwaitConfirm, AwaitBreak }

    private readonly object _lock = new();
    private Phase _phase = Phase.Idle;
    private SignalCandle? _signal;
    private SetupCandle? _reference;   // fallback: the immediately previous completed candle

    public bool IsActive { get { lock (_lock) return _phase != Phase.Idle; } }
    public bool InPullbackMode { get { lock (_lock) return _phase == Phase.AwaitBreak; } }

    public void Reset()
    {
        lock (_lock) ResetUnlocked();
    }

    private void ResetUnlocked()
    {
        _phase = Phase.Idle;
        _signal = null;
        _reference = null;
    }

    /// <summary>
    /// Feed every CLOSED candle, in time order. <paramref name="fastLevel"/> / <paramref name="slowLevel"/> are the EMAs of THIS
    /// candle (Nifty chart). <paramref name="crossedUp"/>: true = bullish crossover on this candle, false = bearish, null = none
    /// (pass null too when an entry filter rejected the crossover). <paramref name="breakOnCandleData"/>: true only while
    /// replaying history (no live ticks exist then), so a break of the reference candle is detected from the candle's own high / low.
    /// </summary>
    public List<SetupEvent> OnCandleClosed(SetupCandle c, decimal fastLevel, decimal slowLevel, bool? crossedUp, SetupRules rules, bool breakOnCandleData = false)
    {
        lock (_lock)
        {
            var events = new List<SetupEvent>();

            // The fallback never survives the end of the session.
            if (_phase == Phase.AwaitBreak && _signal is { } stale && _reference is { } lastSeen && SessionDate(c.Time) != SessionDate(lastSeen.Time))
            {
                events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, stale, Detail: "the session ended before the previous candle's level broke"));
                ResetUnlocked();
            }

            // 1) what this candle means for the setup that is already running
            if (_phase == Phase.AwaitConfirm && _signal is { } sig)
            {
                var bull = sig.Bullish;
                var beyond = bull ? c.Close > sig.High : c.Close < sig.Low;
                var rightColour = !rules.RequireDirectionalConfirmation || (bull ? c.Close > c.Open : c.Close < c.Open);

                if (beyond && rightColour)
                {
                    events.Add(new SetupEvent(SetupEventKind.Confirmed, sig));
                    ResetUnlocked();
                }
                else if (Invalidated(bull, c, slowLevel))
                {
                    events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, sig, Detail: InvalidationText(bull, rules)));
                    ResetUnlocked();
                }
                else if (rules.PullbackEnabled)
                {
                    _phase = Phase.AwaitBreak;
                    _reference = c;
                    events.Add(new SetupEvent(SetupEventKind.PullbackStarted, sig, c, Detail: !beyond
                        ? $"the next candle did not close {(bull ? "above the signal candle's high" : "below the signal candle's low")}"
                        : "the next candle was not a clean confirmation candle"));
                }
                else
                {
                    events.Add(new SetupEvent(SetupEventKind.NotConfirmed, sig));
                    ResetUnlocked();
                }
            }
            else if (_phase == Phase.AwaitBreak && _signal is { } s2)
            {
                var bull = s2.Bullish;
                string? cancel = null;
                if (crossedUp is bool x && x != bull) cancel = "an opposite crossover happened";
                else if (Invalidated(bull, c, slowLevel)) cancel = InvalidationText(bull, rules);

                if (cancel is not null)
                {
                    events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, s2, Detail: cancel));
                    ResetUnlocked();
                }
                else if (breakOnCandleData && _reference is { } r && (bull ? c.High > r.High : c.Low < r.Low))
                {
                    events.Add(new SetupEvent(SetupEventKind.PullbackEntry, s2, r));   // history replay only: the break happened inside this candle
                    ResetUnlocked();
                }
                else
                {
                    _reference = c;   // the reference always is the immediately previous completed candle
                }
            }

            // 2) a crossover on this candle starts a new setup (and replaces one still waiting for its break)
            if (crossedUp is bool up)
            {
                if (_phase == Phase.AwaitBreak && _signal is { } old)
                {
                    events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, old, Detail: "a new crossover replaced it"));
                    ResetUnlocked();
                }

                _signal = new SignalCandle(c.Time, c.High, c.Low, c.Close, up);
                _phase = Phase.AwaitConfirm;
                events.Add(new SetupEvent(SetupEventKind.CrossoverRecorded, _signal));
            }

            return events;
        }
    }

    /// <summary>
    /// Feed every live index tick. In fallback mode, the first tick beyond the previous completed candle's High (bearish: Low) is the
    /// entry. Returns null when nothing happens. Safe to call from another thread than <see cref="OnCandleClosed"/>.
    /// </summary>
    public SetupEvent? OnTick(decimal price)
    {
        lock (_lock)
        {
            if (_phase != Phase.AwaitBreak || _signal is not { } sig || _reference is not { } r) return null;

            var broke = sig.Bullish ? price > r.High : price < r.Low;
            if (!broke) return null;

            var ev = new SetupEvent(SetupEventKind.PullbackEntry, sig, r);
            ResetUnlocked();
            return ev;
        }
    }

    /// <summary>The crossover is invalid once a candle closes beyond the slow EMA against the trade (bullish: below it).</summary>
    private static bool Invalidated(bool bullish, SetupCandle c, decimal slowLevel) => bullish ? c.Close < slowLevel : c.Close > slowLevel;

    private static string InvalidationText(bool bullish, SetupRules rules) => $"a candle closed {(bullish ? "below" : "above")} {rules.SlowName}";

    private static DateOnly SessionDate(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(IstOffset).DateTime);
}

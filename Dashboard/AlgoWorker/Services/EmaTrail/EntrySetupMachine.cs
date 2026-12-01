namespace AlgoWorker.Services.EmaTrail;

/// <summary>One closed candle of the Nifty chart at the strategy's interval.</summary>
public sealed record SetupCandle(DateTimeOffset Time, decimal Open, decimal High, decimal Low, decimal Close);

/// <summary>The rules of the entry setup. FastName / SlowName are the EMA names used in messages ("EMA 9" / "EMA 21").</summary>
public sealed record SetupRules(bool PullbackEnabled, bool RequireDirectionalConfirmation, int MaxWaitCandles, string FastName, string SlowName);

public enum SetupEventKind
{
    /// <summary>An EMA crossover candle was recorded as the signal candle.</summary>
    CrossoverRecorded,
    /// <summary>The next candle did not confirm and the pullback logic is off: the signal is skipped.</summary>
    NotConfirmed,
    /// <summary>The next candle confirmed the crossover: enter now, initial stop-loss = the signal candle's low / high.</summary>
    Confirmed,
    /// <summary>The next candle did not confirm: wait for a pullback to the EMA instead of entering.</summary>
    PullbackStarted,
    /// <summary>The first candle that pulled back to the EMA and closed on the right side of it: its high / low are the reference.</summary>
    PullbackCandleRecorded,
    /// <summary>A candle closed beyond the pullback candle: enter now, initial stop-loss = the pullback candle's low / high.</summary>
    PullbackEntry,
    /// <summary>The pullback setup was abandoned.</summary>
    PullbackCancelled
}

public sealed record SetupEvent(SetupEventKind Kind, SignalCandle Signal, SetupCandle? Pullback = null, string? Level = null, string? Detail = null);

/// <summary>
/// The common entry rule of the EMA strategies (EMA 21/50 and EMA 9/21), as a pure state machine fed one CLOSED candle at a time:
///
///   1. crossover candle  -> SIGNAL candle (high / low / close recorded)
///   2. the NEXT candle:  bullish: closes above the signal close (and, if required, is itself a bullish candle) -> CONFIRMED, enter.
///                        Otherwise -> PULLBACK mode (no entry yet). Bearish is the mirror image.
///   3. pullback mode:    the first later candle that touches (wick or body) the fast EMA, else the slow EMA, and closes on the
///                        right side of it (bullish: above) is the PULLBACK candle; its high / low are recorded and kept.
///   4. entry:            a later candle that closes above the pullback candle's high (bearish: below its low). Candle close only.
///   cancel:              an opposite crossover, a close beyond the slow EMA, or no pullback / breakout within MaxWaitCandles.
///
/// Nothing here depends on the broker, the option or the clock. Bullish = buy CE, bearish = buy PE.
/// </summary>
public sealed class EntrySetupMachine
{
    private enum Phase { Idle, AwaitConfirm, AwaitPullback, AwaitBreakout }

    private Phase _phase = Phase.Idle;
    private SignalCandle? _signal;
    private SetupCandle? _pullback;
    private int _waited;

    public bool IsActive => _phase != Phase.Idle;
    public bool InPullbackMode => _phase is Phase.AwaitPullback or Phase.AwaitBreakout;

    public void Reset()
    {
        _phase = Phase.Idle;
        _signal = null;
        _pullback = null;
        _waited = 0;
    }

    /// <summary>
    /// Feed every CLOSED candle, in time order. <paramref name="fastLevel"/> / <paramref name="slowLevel"/> are the EMAs of THIS
    /// candle (Nifty chart). <paramref name="crossedUp"/>: true = bullish crossover on this candle, false = bearish, null = none
    /// (pass null too when an entry filter rejected the crossover).
    /// </summary>
    public List<SetupEvent> OnCandleClosed(SetupCandle c, decimal fastLevel, decimal slowLevel, bool? crossedUp, SetupRules rules)
    {
        var events = new List<SetupEvent>();

        // 1) what this candle means for the setup that is already running
        if (_phase == Phase.AwaitConfirm && _signal is { } sig)
        {
            var bull = sig.Bullish;
            var beyond = bull ? c.Close > sig.Close : c.Close < sig.Close;
            var rightColour = !rules.RequireDirectionalConfirmation || (bull ? c.Close > c.Open : c.Close < c.Open);

            if (beyond && rightColour)
            {
                events.Add(new SetupEvent(SetupEventKind.Confirmed, sig));
                Reset();
            }
            else if (rules.PullbackEnabled)
            {
                _phase = Phase.AwaitPullback;
                _waited = 0;
                events.Add(new SetupEvent(SetupEventKind.PullbackStarted, sig, Detail: !beyond
                    ? $"the next candle closed {(bull ? "below" : "above")} the signal candle's close"
                    : "the next candle was not a clean confirmation candle"));
            }
            else
            {
                events.Add(new SetupEvent(SetupEventKind.NotConfirmed, sig));
                Reset();
            }
        }
        else if (InPullbackMode && _signal is { } s2)
        {
            _waited++;
            var bull = s2.Bullish;
            string? cancel = null;
            if (crossedUp is bool x && x != bull) cancel = "an opposite crossover happened";
            else if (bull ? c.Close < slowLevel : c.Close > slowLevel) cancel = $"a candle closed {(bull ? "below" : "above")} {rules.SlowName}";
            else if (_waited > rules.MaxWaitCandles)
                cancel = $"no {(_phase == Phase.AwaitPullback ? "pullback" : "breakout")} within {rules.MaxWaitCandles} candles";

            if (cancel is not null)
            {
                events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, s2, Detail: cancel));
                Reset();
            }
            else if (_phase == Phase.AwaitPullback)
            {
                string? level = null;
                if (Touches(bull, c, fastLevel)) level = rules.FastName;          // first preference
                else if (Touches(bull, c, slowLevel)) level = rules.SlowName;     // then the slower EMA

                if (level is not null)
                {
                    _pullback = c;
                    _phase = Phase.AwaitBreakout;
                    events.Add(new SetupEvent(SetupEventKind.PullbackCandleRecorded, s2, c, level));
                }
            }
            else if (_pullback is { } pb && (bull ? c.Close > pb.High : c.Close < pb.Low))
            {
                events.Add(new SetupEvent(SetupEventKind.PullbackEntry, s2, pb));
                Reset();
            }
        }

        // 2) a crossover on this candle starts a new setup (and replaces one still waiting for its pullback)
        if (crossedUp is bool up)
        {
            if (InPullbackMode && _signal is { } old)
            {
                events.Add(new SetupEvent(SetupEventKind.PullbackCancelled, old, Detail: "a new crossover replaced it"));
                Reset();
            }

            _signal = new SignalCandle(c.Time, c.High, c.Low, c.Close, up);
            _phase = Phase.AwaitConfirm;
            events.Add(new SetupEvent(SetupEventKind.CrossoverRecorded, _signal));
        }

        return events;
    }

    /// <summary>Wick or body touch: the candle reached the EMA (bullish: low at / below it) and closed on the right side of it.</summary>
    private static bool Touches(bool bullish, SetupCandle c, decimal level) =>
        bullish ? c.Low <= level && c.Close > level : c.High >= level && c.Close < level;
}

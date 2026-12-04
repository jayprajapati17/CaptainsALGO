namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>The candle on which an EMA crossover happened (Nifty chart): its high / low / close are the reference levels.</summary>
public sealed record SignalCandle(DateTimeOffset Time, decimal High, decimal Low, decimal Close, bool Bullish);

/// <summary>
/// Steps 2-3 of the common entry rule: remember the crossover candle, then look at the IMMEDIATE next candle only.
/// Bullish: that candle must close ABOVE the signal candle's close. Bearish: BELOW it. Otherwise the signal is skipped
/// (no waiting for further candles). Each crossover is evaluated exactly once. Pure logic, no dependencies.
/// </summary>
public sealed class CrossoverConfirmer
{
    private SignalCandle? _pending;

    public SignalCandle? Pending => _pending;

    public void Reset() => _pending = null;

    /// <summary>
    /// Call once per CLOSED candle, in time order. <paramref name="crossedUp"/>: true = a bullish crossover happened on this candle,
    /// false = bearish, null = none (pass null as well when an entry filter rejected the crossover).
    /// Returns the signal candle that THIS candle confirmed, and the one it rejected (at most one of the two is non-null).
    /// </summary>
    public (SignalCandle? Confirmed, SignalCandle? Rejected) OnCandleClosed(
        DateTimeOffset time, decimal high, decimal low, decimal close, bool? crossedUp)
    {
        SignalCandle? confirmed = null, rejected = null;

        if (_pending is { } sig)
        {
            var ok = sig.Bullish ? close > sig.Close : close < sig.Close;
            if (ok) confirmed = sig; else rejected = sig;
            _pending = null;   // the immediate next candle is the only chance
        }

        if (crossedUp is bool up)
            _pending = new SignalCandle(time, high, low, close, up);

        return (confirmed, rejected);
    }
}

namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>
/// The trailing exit on the OPTION premium chart (BUY CE and BUY PE alike -- both are bought options):
/// when a completed option candle CLOSES below its EMA (EMA 9 for the 9/21 strategies, EMA 21 for 21/50), the position is closed.
/// No arming and no ratchet: the level is simply the latest EMA (shown on the dashboard; it can move down as well as up).
/// Before the first completed option candle only the initial Nifty stop-loss protects the trade.
/// </summary>
public sealed class EmaTrailState
{
    /// <summary>The latest option EMA in premium rupees; 0 = no option candle has completed yet.</summary>
    public decimal Level { get; private set; }

    public bool Active => Level > 0m;

    public EmaTrailState(decimal restoredLevel = 0m) => Level = restoredLevel > 0m ? restoredLevel : 0m;

    /// <returns>True when the position must be closed because the option candle closed below its EMA.</returns>
    public bool OnPremiumCandleClosed(decimal close, decimal ema, out string reason)
    {
        reason = string.Empty;
        Level = Math.Round(ema, 2);

        if (close < ema)
        {
            reason = $"EMA exit: option candle closed at ₹{close:N2}, below its EMA ₹{Level:N2}";
            return true;
        }
        return false;
    }
}

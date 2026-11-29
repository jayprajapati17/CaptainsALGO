namespace AlgoWorker.Services.EmaTrail;

/// <summary>
/// The trailing stop-loss on the OPTION premium chart (for BUY CE and BUY PE alike -- both are bought options, so a rising
/// premium is always the good direction). Updated once per completed option candle:
///   New SL = MAX(previous SL, current EMA)  -- it only ever moves up.
/// It becomes active at the first completed candle that closes ABOVE its EMA; before that only the initial Nifty stop-loss
/// protects the trade (otherwise a premium that starts below its EMA would be stopped out on the very first candle).
/// The exit is evaluated on the candle close: the stop that was in force during the candle is compared with the close.
/// </summary>
public sealed class EmaTrailState
{
    /// <summary>Current trailing stop-loss in premium rupees; 0 = not active yet.</summary>
    public decimal Level { get; private set; }

    public bool Active => Level > 0m;

    public EmaTrailState(decimal restoredLevel = 0m) => Level = restoredLevel > 0m ? restoredLevel : 0m;

    /// <returns>True when the position must be closed because the premium candle closed at / below the stop that was in force.</returns>
    public bool OnPremiumCandleClosed(decimal close, decimal ema, out string reason)
    {
        reason = string.Empty;

        if (Active && close <= Level)
        {
            reason = $"EMA trailing stop-loss hit: option closed at ₹{close:N2}, at/below the stop ₹{Level:N2}";
            return true;
        }

        if (!Active)
        {
            if (close > ema) Level = Math.Round(ema, 2);      // arm: first close above the EMA
        }
        else if (ema > Level)
        {
            Level = Math.Round(ema, 2);                       // ratchet up, never down
        }

        return false;
    }
}

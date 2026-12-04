namespace AlgoWorker.Strategies.Vajra;

public enum BreakoutDirection
{
    /// <summary>5-min candle closed ABOVE the opening-range high -- buy CE.</summary>
    Up,

    /// <summary>5-min candle closed BELOW the opening-range low -- buy PE.</summary>
    Down
}

/// <summary>A confirmed Opening Range Breakout (ORB) on the 5-min timeframe.</summary>
public sealed record VajraSignal(
    BreakoutDirection Direction,
    DateTimeOffset ConfirmedAtCandleTime,
    decimal NiftySpotAtConfirmation,
    decimal BrokenLevel,
    // "Direct" = the next candle confirmed the breakout; "Pullback" = a close beyond the previous candle's High / Low.
    string EntryType = "Direct");
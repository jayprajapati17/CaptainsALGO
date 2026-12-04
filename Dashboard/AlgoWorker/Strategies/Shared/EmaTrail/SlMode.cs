namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>
/// Which stop-loss rules a strategy uses. "EmaTrail" (default) = the common rules: confirm on the immediate next candle,
/// initial stop-loss at the signal candle's low / high (Nifty chart), trailing stop-loss on the slower EMA of the option
/// premium chart. "Legacy" = the previous fixed-point rules (kept so the two can be compared in paper trading).
/// </summary>
public static class SlMode
{
    public const string EmaTrail = "EmaTrail";
    public const string Legacy = "Legacy";

    public const string Tick = "Tick";
    public const string CandleClose = "CandleClose";

    /// <summary>"CandleClose" = the Nifty stop-loss is checked only when a strategy candle closes; anything else = on every tick.</summary>
    public static bool IsCandleClose(string? value) => string.Equals(value?.Trim(), CandleClose, StringComparison.OrdinalIgnoreCase);

    /// <summary>Anything that is not "Legacy" means EmaTrail.</summary>
    public static bool IsEmaTrail(string? value) => !string.Equals(value?.Trim(), Legacy, StringComparison.OrdinalIgnoreCase);
}

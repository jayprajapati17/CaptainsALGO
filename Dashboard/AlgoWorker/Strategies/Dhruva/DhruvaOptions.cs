namespace AlgoWorker.Strategies.Dhruva;

/// <summary>DHRUVA = EMA 21/50 crossover on Nifty 15-min candles, bought CE/PE (current-week ITM + next-week ATM), carried overnight.</summary>
public sealed class DhruvaOptions
{
    public const string SectionName = "Dhruva";
    private const string G = "Dhruva (EMA 21/50)";

    [Setting(G, "Turn DHRUVA on/off. Changes apply to new signals; an open trade keeps running.")]
    public bool Enabled { get; set; } = true;
    [Setting(G, "Fast EMA period -- the line that crosses the slow EMA (restart needed).", RestartRequired = true)]
    public int FastPeriod { get; set; } = 21;
    [Setting(G, "Slow EMA period (restart needed).", RestartRequired = true)]
    public int SlowPeriod { get; set; } = 50;
    [Setting(G, "ADX period (shown as context on the alerts) (restart needed).", RestartRequired = true)]
    public int AdxPeriod { get; set; } = 14;
    [Setting(G, "Candle timeframe in minutes (restart needed).", RestartRequired = true)]
    public int CandleMinutes { get; set; } = 15;
    [Setting(G, "Trading days of candle history replayed at startup to warm up the EMAs (restart needed).", RestartRequired = true)]
    public int SeedLookbackTradingDays { get; set; } = 20;
    [Setting(G, "If off, Death Cross (PE) signals are not traded; only Golden Cross (CE).")]
    public bool AlertBothSides { get; set; } = true;
    [Setting(G, "How many strikes in-the-money the current-week leg is.")]
    public int ItmStrikeDepth { get; set; } = 1;
    [Setting(G, "Fallback entry: when the candle after the crossover does not close beyond the signal candle's high (low for PE), enter as soon as price breaks the previous completed candle's high (low for PE). Off = the signal is skipped.")]
    public bool PullbackEnabled { get; set; } = true;
    [Setting(G, "The confirmation candle must itself be bullish for CE (bearish for PE). Off = only the close beyond the signal candle counts.")]
    public bool RequireBullishConfirmation { get; set; } = false;
    [Setting(G, "No new entry at or after this time (HH:mm, IST). Open trades are not affected.")]
    public string LastEntryTime { get; set; } = "15:15";
    [Setting(G, "When the Nifty stop-loss is checked: Tick = every index tick, CandleClose = only when a candle closes (type Tick or CandleClose).")]
    public string SlTriggerMode { get; set; } = "Tick";
    [Setting(G, "EMA period of the option premium chart used as the trailing exit: the trade exits when the option candle closes below this EMA (restart needed).", RestartRequired = true)]
    public int TrailPeriod { get; set; } = 21;
    [Setting(G, "Carry open trades overnight (no end-of-day square-off). Off = close everything at market close.")]
    public bool CarryForwardEnabled { get; set; } = true;
}

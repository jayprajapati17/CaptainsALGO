namespace AlgoWorker.Strategies.Mahayog;

/// <summary>MAHAYOG = EMA 9/21 crossover on Nifty 1-hour candles, bought CE/PE chosen by premium, held until its stop-losses. Optional ADX-rising filter.</summary>
public sealed class MahayogOptions : IEma9x21Settings
{
    public const string SectionName = "Mahayog";
    private const string G = "Mahayog (EMA 9/21 · 1 hour)";

    [Setting(G, "Turn MAHAYOG on/off (restart needed).", RestartRequired = true)]
    public bool Enabled { get; set; } = true;
    [Setting(G, "Fast EMA period (restart needed).", RestartRequired = true)]
    public int FastPeriod { get; set; } = 9;
    [Setting(G, "Slow EMA period (restart needed).", RestartRequired = true)]
    public int SlowPeriod { get; set; } = 21;
    [Setting(G, "Closed candles of this strategy's timeframe replayed at startup so the EMAs match the backtest (restart needed).", RestartRequired = true)]
    public int HistoryCandles { get; set; } = 500;
    [Setting(G, "Fallback entry: when the candle after the crossover does not close beyond the signal candle's high (low for PE), enter as soon as price breaks the previous completed candle's high (low for PE). Off = the signal is skipped.")]
    public bool PullbackEnabled { get; set; } = true;
    [Setting(G, "The confirmation candle must itself be bullish for CE (bearish for PE). Off = only the close beyond the signal candle counts.")]
    public bool RequireBullishConfirmation { get; set; } = false;
    [Setting(G, "No new entry at or after this time (HH:mm, IST). Open trades are not affected.")]
    public string LastEntryTime { get; set; } = "15:15";
    [Setting(G, "When the Nifty stop-loss is checked: Tick = every index tick, CandleClose = only when a candle closes (type Tick or CandleClose).")]
    public string SlTriggerMode { get; set; } = "Tick";
    [Setting(G, "EMA period of the option premium chart used as the trailing exit: the trade exits when the option candle closes below this EMA (restart needed).", RestartRequired = true)]
    public int TrailPeriod { get; set; } = 9;
    [Setting(G, "Only enter when the signal candle's ADX is above the previous candle's (restart needed).", RestartRequired = true)]
    public bool UseAdxRisingFilter { get; set; } = false;
    [Setting(G, "ADX period for the rising filter (restart needed).", RestartRequired = true)]
    public int AdxPeriod { get; set; } = 14;
    [Setting(G, "Pick the nearest expiry with at least this many calendar days left at entry.")]
    public int MinDaysToExpiry { get; set; } = 8;

    [Setting(G, "Lowest option premium accepted at entry.")]
    public double PremiumMin { get; set; } = 130;
    [Setting(G, "Highest option premium accepted at entry.")]
    public double PremiumMax { get; set; } = 150;
    [Setting(G, "Premium to aim for: the strike closest to this inside the range is chosen.")]
    public double PremiumTargetMid { get; set; } = 140;
    [Setting(G, "Roll to the next expiry when the open option has this many calendar days (or fewer) left.")]
    public int RollWhenDaysToExpiryAtMost { get; set; } = 2;
}

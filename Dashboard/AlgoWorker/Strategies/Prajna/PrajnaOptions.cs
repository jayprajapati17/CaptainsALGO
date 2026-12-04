namespace AlgoWorker.Strategies.Prajna;

/// <summary>PRAJNA = EMA 9/21 crossover on Nifty 15-minute candles, bought CE/PE chosen by premium, held until its stop-losses. CPR entry filter.</summary>
public sealed class PrajnaOptions : IEma9x21Settings
{
    public const string SectionName = "Prajna";
    private const string G = "Prajna (EMA 9/21 · 15 min)";

    [Setting(G, "Turn PRAJNA on/off (restart needed).", RestartRequired = true)]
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
    [Setting(G, "CE only above the CPR, PE only below it (restart needed).", RestartRequired = true)]
    public bool UseCprFilter { get; set; } = false;
    [Setting(G, "Pick the nearest expiry with at least this many trading days left at entry.")]
    public int MinDaysToExpiry { get; set; } = 4;
    // ADX is only context here (the CPR filter decides), 14 as in the backtest
    public int AdxPeriod => 14;

    [Setting(G, "Lowest option premium accepted at entry.")]
    public double PremiumMin { get; set; } = 130;
    [Setting(G, "Highest option premium accepted at entry.")]
    public double PremiumMax { get; set; } = 150;
    [Setting(G, "Premium to aim for: the strike closest to this inside the range is chosen.")]
    public double PremiumTargetMid { get; set; } = 140;
    [Setting(G, "Roll to the next expiry when the open option has this many calendar days (or fewer) left.")]
    public int RollWhenDaysToExpiryAtMost { get; set; } = 2;
}

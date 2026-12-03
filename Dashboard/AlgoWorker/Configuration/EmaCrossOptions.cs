namespace AlgoWorker.Configuration;

/// <summary>
/// Settings of the EMA 9/21 options strategies (config section "EmaCross", editable from the Dashboard's Settings page).
/// Strategy A trades 15-minute candles (80-point index stop, CPR filter); Strategy B trades 1-hour candles (150-point stop,
/// breakeven at 1R, trailing from 2R, optional ADX-rising filter). The signal comes from the Nifty INDEX; the trade is a
/// bought CE/PE chosen by premium. Paper trading only -- no orders are ever sent.
/// Everything that shapes the strategy engine itself is read once at startup (RestartRequired).
/// </summary>
public sealed class EmaCrossOptions
{
    public const string SectionName = "EmaCross";

    // ---- General ----
    [Setting("General", "Master switch for the EMA 9/21 strategies (restart needed).", RestartRequired = true)]
    public bool Enabled { get; set; } = true;
    [Setting("General", "Run Strategy A (15-min candles, CPR filter) (restart needed).", RestartRequired = true)]
    public bool StrategyAEnabled { get; set; } = true;
    [Setting("General", "Run Strategy B (1-hour candles, breakeven + trailing) (restart needed).", RestartRequired = true)]
    public bool StrategyBEnabled { get; set; } = true;
    [Setting("General", "Nifty lot size used for P&L (the guide says to read it from the instrument master -- keep this in step with the exchange).")]
    public int LotSize { get; set; } = 65;
    [Setting("General", "Fast EMA period (restart needed).", RestartRequired = true)]
    public int FastPeriod { get; set; } = 9;
    [Setting("General", "Slow EMA period (restart needed).", RestartRequired = true)]
    public int SlowPeriod { get; set; } = 21;
    [Setting("General", "Closed candles replayed at startup so the EMAs match the backtest (restart needed).", RestartRequired = true)]
    public int HistoryCandles { get; set; } = 500;
    [Setting("General", "Candle polling starts at this time (HH:mm, IST).", RestartRequired = true)]
    public string SessionStartTime { get; set; } = "09:15";
    [Setting("General", "Candle polling stops after this time (HH:mm, IST). The last candle (15:15-15:30) needs 15:30.", RestartRequired = true)]
    public string SessionEndTime { get; set; } = "15:30";

    [Setting("General", "Stop-loss rules for both strategies. EmaTrail = confirm on the next candle, initial stop-loss at the signal candle's low/high (Nifty), trailing stop-loss on the option premium's EMA. Legacy = the old fixed-point stop-loss. Type EmaTrail or Legacy (restart needed; change it only while no trade is open).", RestartRequired = true)]
    public string SlMode { get; set; } = "EmaTrail";
    [Setting("General", "Fallback entry: when the candle after the crossover does not close beyond the signal candle's high (low for PE), enter as soon as price breaks the previous completed candle's high (low for PE); the stop-loss is that candle's low (high). Off = the signal is simply skipped.")]
    public bool PullbackEnabled { get; set; } = true;
    [Setting("General", "The confirmation candle must itself be a bullish candle for CE (bearish for PE), not just close beyond the signal candle's high / low. Off = only the close counts.")]
    public bool RequireBullishConfirmation { get; set; } = false;
    [Setting("General", "No new EMA 9/21 entry at or after this time (HH:mm, IST). Open trades are not affected.")]
    public string LastEntryTime { get; set; } = "15:15";
    [Setting("General", "When the Nifty stop-loss is checked: Tick = on every index tick, CandleClose = only when a strategy candle closes (type Tick or CandleClose). The option's trailing EMA stop-loss is always checked at candle close.")]
    public string SlTriggerMode { get; set; } = "Tick";
    [Setting("General", "EMA period of the option premium chart used as the trailing exit (9 for EMA 9/21): the trade exits when the option candle closes below this EMA, for CE and PE alike (restart needed).", RestartRequired = true)]
    public int EmaTrailPeriod { get; set; } = 9;

    // ---- Option selection (not backtested -- tune freely) ----
    [Setting("Option selection", "Lowest option premium accepted at entry.")]
    public double PremiumMin { get; set; } = 130;
    [Setting("Option selection", "Highest option premium accepted at entry.")]
    public double PremiumMax { get; set; } = 150;
    [Setting("Option selection", "Premium to aim for: the strike closest to this inside the range is chosen.")]
    public double PremiumTargetMid { get; set; } = 140;
    [Setting("Option selection", "Roll to the next expiry when the open option has this many calendar days (or fewer) left.")]
    public int RollWhenDaysToExpiryAtMost { get; set; } = 2;

    // ---- Strategy A (15-minute) ----
    [Setting("Strategy A (15-min)", "Index stop-loss in points. Legacy rules only (restart needed).", RestartRequired = true)]
    public double StrategyAStopPoints { get; set; } = 80;
    [Setting("Strategy A (15-min)", "CE only above the CPR, PE only below it (restart needed).", RestartRequired = true)]
    public bool StrategyAUseCprFilter { get; set; } = true;
    [Setting("Strategy A (15-min)", "Pick the nearest expiry with at least this many trading days left at entry.")]
    public int StrategyAMinTradingDaysToExpiry { get; set; } = 3;
    [Setting("Strategy A (15-min)", "Safety cap: exit if the option premium falls this % below entry (not backtested). Legacy rules only.")]
    public double StrategyAPremiumStopPercent { get; set; } = 35;

    // ---- Strategy B (1-hour) ----
    [Setting("Strategy B (1-hour)", "Index stop-loss in points. Legacy rules only (restart needed).", RestartRequired = true)]
    public double StrategyBStopPoints { get; set; } = 150;
    [Setting("Strategy B (1-hour)", "Move the stop to entry once the profit reaches this many R (0 = off). Legacy rules only (restart needed).", RestartRequired = true)]
    public double StrategyBBreakevenAtR { get; set; } = 1.0;
    [Setting("Strategy B (1-hour)", "Start trailing once the profit reaches this many R (0 = off). Legacy rules only (restart needed).", RestartRequired = true)]
    public double StrategyBTrailStartR { get; set; } = 2.0;
    [Setting("Strategy B (1-hour)", "Trailing distance behind the best price, in R. Legacy rules only (restart needed).", RestartRequired = true)]
    public double StrategyBTrailDistanceR { get; set; } = 1.0;
    [Setting("Strategy B (1-hour)", "Only enter when the signal candle's ADX is above the previous candle's (restart needed).", RestartRequired = true)]
    public bool StrategyBUseAdxRisingFilter { get; set; } = false;
    [Setting("Strategy B (1-hour)", "ADX period. The backtest file does not say which one it used -- compare with the file's ADX column (restart needed).", RestartRequired = true)]
    public int StrategyBAdxPeriod { get; set; } = 14;
    [Setting("Strategy B (1-hour)", "Pick the nearest expiry with at least this many calendar days left at entry.")]
    public int StrategyBMinCalendarDaysToExpiry { get; set; } = 8;
    [Setting("Strategy B (1-hour)", "Safety cap: exit if the option premium falls this % below entry (not backtested). Legacy rules only.")]
    public double StrategyBPremiumStopPercent { get; set; } = 45;
}
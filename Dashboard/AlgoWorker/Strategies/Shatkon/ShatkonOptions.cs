namespace AlgoWorker.Strategies.Shatkon;

/// <summary>
/// SHATKON = EMA 9 + Fibonacci daily pivots on the Nifty 5-min chart (intraday, ATM / 1-ITM CE or PE).
///   Setup 1 (normal): price closes beyond P / R1 / R2 / S1 / S2, then EMA 9 crosses and closes beyond the SAME level -> entry.
///   Setup 2 (R3 / S3): price reaches R3 / S3, consolidates; the rolling 3-candle range breaks with the candle also beyond EMA 9 -> entry.
/// Signals come from the index; the option premium is only used for execution, the 12-point stop, the trailing stop and the option EMA 9 exit.
/// Every decision is written to logs/shatkon-*.log.
/// </summary>
public class ShatkonOptions
{
    public const string SectionName = "Shatkon";
    private const string G = "Shatkon (EMA 9 + Fibonacci pivots)";
    private const string GS = "Shatkon · setups and filters";
    private const string GR = "Shatkon · option, stop-loss and exits";

    // ------------------------------------------------------------------ switches
    [Setting(G, "Turn the strategy on/off (when off the engine keeps watching and logging; only new signals are ignored).")]
    public bool Enabled { get; set; } = true;

    [Setting(G, "OFF = signal-log mode: every stage is logged and each signal is written to the Signals page, but NO paper trade is opened. ON = open paper trades.")]
    public bool TradingEnabled { get; set; } = false;

    [Setting(G, "Write one log line for every closed 5-min candle (price, EMA 9, open setups), not only for decisions.")]
    public bool VerboseCandleLog { get; set; } = true;

    [Setting(G, "Send a status message to the Dashboard for every stage change (setup, confirmation, cancel, signal).")]
    public bool NotifyStages { get; set; } = true;

    [Setting(G, "Trading days of 5-min history replayed at startup (EMA 9 warm-up + yesterday's High / Low / Close for the pivots). Minimum 2. Restart needed.", RestartRequired = true)]
    public int SeedLookbackTradingDays { get; set; } = 4;

    [Setting(G, "Maximum trades opened per day.")]
    public int MaxTradesPerDay { get; set; } = 3;

    [Setting(G, "No more trades for the day after this many losing trades in a row.")]
    public int MaxConsecutiveLosses { get; set; } = 2;

    // ------------------------------------------------------------------ setups
    [Setting(GS, "EMA period on the Nifty 5-min chart (restart needed).", RestartRequired = true)]
    public int EmaPeriod { get; set; } = 9;

    [Setting(GS, "Normal pivot setup: how many 5-min candles a pending setup may wait for the EMA 9 confirmation before it is dropped.")]
    public int SetupMaxCandles { get; set; } = 12;

    [Setting(GS, "Normal pivot setup: skip the entry when price is already further than this fraction of yesterday's range beyond the broken level ('excessively extended').")]
    public double MaxExtensionRangeFraction { get; set; } = 0.25;

    [Setting(GS, "Normal pivot setup: skip the entry when price has already reached the next pivot (the target) by the time EMA 9 confirms.")]
    public bool SkipIfTargetPassed { get; set; } = true;

    [Setting(GS, "Normal pivot setup: allow a setup where EMA 9 was ALREADY beyond the level when price broke it (no fresh EMA cross). Off = such a break is ignored.")]
    public bool AllowEmaAlreadyBeyond { get; set; } = false;

    [Setting(GS, "R3 / S3 setup: 'approaches' = within this fraction of yesterday's range of the level (0.1 = 10%).")]
    public double R3ApproachRangeFraction { get; set; } = 0.10;

    [Setting(GS, "R3 / S3 setup: minimum completed candles in the watch before a breakout is allowed (also the size of the rolling range).")]
    public int RollingRangeCandles { get; set; } = 3;

    [Setting(GS, "R3 / S3 setup: the rolling range may be at most this many index points wide; a wider range is 'unclear consolidation' and is skipped.")]
    public double MaxConsolidationPoints { get; set; } = 40;

    [Setting(GS, "R3 / S3 setup: the watch ends after this many candles without a breakout.")]
    public int R3WatchMaxCandles { get; set; } = 12;

    // ------------------------------------------------------------------ option / risk
    [Setting(GR, "Strikes in-the-money: 0 = ATM, 1 = one strike ITM (CE below spot, PE above spot).")]
    public int ItmStrikes { get; set; } = 0;

    [Setting(GR, "Initial stop-loss = entry premium minus this many points.")]
    public double InitialSlPoints { get; set; } = 12;

    [Setting(GR, "Trailing: every time the highest premium rises by this many points ...")]
    public double TrailTriggerPoints { get; set; } = 5;

    [Setting(GR, "... the stop-loss rises by this many points (it never moves down).")]
    public double TrailIncrementPoints { get; set; } = 3;

    [Setting(GR, "EMA period on the OPTION's 5-min chart; a completed option candle closing below it exits the trade.")]
    public int OptionEmaPeriod { get; set; } = 9;

    [Setting(GR, "The option EMA exit is only used once the option has at least this many completed candles today (early in the morning it has too few for a real EMA 9).")]
    public int OptionEmaMinCandles { get; set; } = 5;

    [Setting(GR, "Also exit when the index reaches the underlying reference target (next pivot). Off = only the stop-loss and the option EMA exit.")]
    public bool UseTargetExit { get; set; } = false;
}

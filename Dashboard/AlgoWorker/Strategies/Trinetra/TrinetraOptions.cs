namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// TRINETRA = 3-timeframe liquidity sweep (Nifty only): 1H major sweep -> 15M secondary sweep + displacement + MSS + FVG -> 5M Order Block / FVG overlap,
/// retest, rejection candle, break of its extreme. Buys the next-week ATM CE (bullish) / PE (bearish). The setup, the zone and an open position
/// are carried over the night (nothing is force-closed at 15:15). Every decision is written to logs/trinetra-*.log.
/// </summary>
public class TrinetraOptions
{
    public const string SectionName = "Trinetra";
    private const string G = "Trinetra (3-timeframe liquidity sweep)";
    private const string GL = "Trinetra · levels and 15M";
    private const string GZ = "Trinetra · 5M zone and entry";
    private const string GR = "Trinetra · risk and exits";

    // ------------------------------------------------------------------ switches
    [Setting(G, "Turn the strategy on/off (the engine keeps watching the market and logging either way when off only new signals are ignored).")]
    public bool Enabled { get; set; } = true;

    [Setting(G, "OFF = signal-log mode: every stage is logged and each trigger is written to the Signals page, but NO paper trade is opened. ON = open paper trades.")]
    public bool TradingEnabled { get; set; } = false;

    [Setting(G, "Trading days of 5-min history replayed at startup to rebuild the 1H / 15M / 5M state (restart needed).", RestartRequired = true)]
    public int SeedLookbackTradingDays { get; set; } = 20;

    [Setting(G, "Write one log line for every closed 5M / 15M / 1H candle (not only for decisions).")]
    public bool VerboseCandleLog { get; set; } = true;

    [Setting(G, "Send a status message to the Dashboard for every stage change (setup, confirmation, zone, trigger, trade).")]
    public bool NotifyStages { get; set; } = true;

    // ------------------------------------------------------------------ 1H levels
    [Setting(GL, "1H swing high/low: candles needed on the LEFT side.")]
    public int Swing1hLeft { get; set; } = 3;
    [Setting(GL, "1H swing high/low: candles needed on the RIGHT side (a swing is confirmed only after these have closed).")]
    public int Swing1hRight { get; set; } = 3;
    [Setting(GL, "How many 1H candles back the swing levels are taken from.")]
    public int LevelLookback1h { get; set; } = 40;
    [Setting(GL, "Equal highs / lows: two swings count as 'equal' when they are within this % of price.")]
    public double EqualTolerancePercent { get; set; } = 0.05;
    [Setting(GL, "Minimum depth (index points) by which the 1H wick must cross the level.")]
    public double MinSweepDepthPoints { get; set; } = 3.0;
    [Setting(GL, "A 1H setup stays alive for this many trading sessions; the sweep's own session counts as session 1.")]
    public int SetupLifetimeSessions { get; set; } = 3;

    // ------------------------------------------------------------------ 15M confirmation
    [Setting(GL, "15M swing: candles on the LEFT side.")]
    public int Swing15mLeft { get; set; } = 2;
    [Setting(GL, "15M swing: candles on the RIGHT side.")]
    public int Swing15mRight { get; set; } = 2;
    [Setting(GL, "How many 15M candles back the secondary-sweep levels are taken from.")]
    public int SweepLookback15m { get; set; } = 30;
    [Setting(GL, "ATR period (candles) used on the 15M and 5M charts.")]
    public int AtrPeriod { get; set; } = 14;
    [Setting(GL, "'Nearby' 15M level: within this many 15M ATRs of the swept 1H level (or inside the 1H sweep candle's range).")]
    public double Nearby15mAtrMult { get; set; } = 3.0;
    [Setting(GL, "Minimum depth (points) of the 15M secondary sweep.")]
    public double MinSweep15mDepthPoints { get; set; } = 1.0;
    [Setting(GL, "Displacement candle: body must be at least this many ATRs.")]
    public double DisplacementAtrMult { get; set; } = 1.2;
    [Setting(GL, "Displacement candle must close in the top (bullish) / bottom (bearish) this fraction of its range (0.30 = 30%).")]
    public double DisplacementCloseZone { get; set; } = 0.30;
    [Setting(GL, "15M FVG must be at least this many ATRs tall.")]
    public double FvgMinAtrMult { get; set; } = 0.5;
    [Setting(GL, "Maximum 15M candles after the secondary sweep to complete displacement + MSS + FVG.")]
    public int Confirm15mMaxCandles { get; set; } = 6;

    // ------------------------------------------------------------------ 5M zone and entry
    [Setting(GZ, "5M swing: candles on the LEFT side.")]
    public int Swing5mLeft { get; set; } = 2;
    [Setting(GZ, "5M swing: candles on the RIGHT side.")]
    public int Swing5mRight { get; set; } = 2;
    [Setting(GZ, "How many 5M candles back from the displacement the Order Block is searched.")]
    public int ObLookback5m { get; set; } = 10;
    [Setting(GZ, "5M displacement candle (the one that breaks a 5M swing): body at least this many 5M ATRs.")]
    public double Displacement5mAtrMult { get; set; } = 1.0;
    [Setting(GZ, "The OB and FVG must overlap by at least this many points, otherwise the candidate is rejected.")]
    public double MinZoneWidthPoints { get; set; } = 2.0;
    [Setting(GZ, "Zone stays valid for this many sessions after the 15M confirmation; the confirmation's own session counts as session 1.")]
    public int ZoneLifetimeSessions { get; set; } = 2;
    [Setting(GZ, "Rejection candle: the wick into the zone must be at least this fraction of the candle's range.")]
    public double RejectionWickFraction { get; set; } = 0.5;
    [Setting(GZ, "The entry trigger (break of the confirmation candle's high / low) is valid for this many completed 5M candles.")]
    public int TriggerCandles { get; set; } = 2;

    // ------------------------------------------------------------------ risk and exits
    [Setting(GR, "Stop-loss buffer beyond the order block = this many 5M ATRs (at least the minimum below).")]
    public double SlBufferAtrMult { get; set; } = 0.1;
    [Setting(GR, "Minimum stop-loss buffer in index points.")]
    public double SlBufferMinPoints { get; set; } = 3.0;
    [Setting(GR, "Stop-loss reference: OFF = the far edge of the order block, ON = the 15M sweep extreme if that is further away.")]
    public bool UseSweepExtremeForStop { get; set; } = false;
    [Setting(GR, "First target = this many R (R = entry to stop distance on the index).")]
    public double Target1R { get; set; } = 2.0;
    [Setting(GR, "Second target = this many R.")]
    public double Target2R { get; set; } = 3.0;
    [Setting(GR, "Reject the trade when the nearest 1H liquidity level in the trade direction is closer than this many R.")]
    public double MinRr { get; set; } = 2.0;
    [Setting(GR, "Percent of the lots closed at target 1 (needs at least 2 lots; with 1 lot the whole position exits at target 1).")]
    public double PartialExitPercent { get; set; } = 50.0;
    [Setting(GR, "After target 1 the stop of the remaining lots moves to entry plus/minus this many index points (cost cover).")]
    public double BreakevenCostPoints { get; set; } = 2.0;
    [Setting(GR, "Maximum planned loss per trade in rupees. Lots = this / (stop points x delta x lot size), rounded down. The trade is rejected when even 1 lot is above it.")]
    public double MaxRiskRupees { get; set; } = 1000.0;
    [Setting(GR, "Delta assumed to turn index stop points into option premium loss (ATM ~ 0.5).")]
    public double AssumedDelta { get; set; } = 0.5;
    [Setting(GR, "No more trades for the day once the realised loss of the day reaches this many rupees.")]
    public double DailyLossLimitRupees { get; set; } = 2000.0;
    [Setting(GR, "Maximum trades opened per day.")]
    public int MaxTradesPerDay { get; set; } = 3;
    [Setting(GR, "A carried position is closed at the start of the session when it has been held this many sessions (entry day = 1).")]
    public int MaxHoldingSessions { get; set; } = 3;
    [Setting(GR, "A carried position is closed at the force-exit time of the day that is this many days before the option's expiry (and at once if that day has passed).")]
    public int ExitDaysBeforeExpiry { get; set; } = 1;
}
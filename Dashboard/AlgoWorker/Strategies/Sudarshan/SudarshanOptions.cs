namespace AlgoWorker.Strategies.Sudarshan;

/// <summary>SUDARSHAN = Liquidity Sweep (CE) on the Nifty 5-min chart: bullish only, buys CE, intraday only.</summary>
public sealed class SudarshanOptions : ITrailingSettings
{
    public const string SectionName = "Sudarshan";
    private const string G = "Sudarshan (Liquidity sweep CE)";

    // =====================================================================
    // Nifty 50 LIQUIDITY SWEEP (CE) strategy (5-min, bullish only, buys CE).
    // Sweep: previous candle red; the current candle trades below its low and closes back above it; a confirmation
    // candle then closes above the sweep candle's high. Stop-loss = the previous (red) candle's low.
    // EMA short >= EMA long: hold with the app's existing trailing stop-loss. EMA short < EMA long: hold until Nifty
    // reaches the long EMA; a candle close above it turns the trade into the long hold with the trailing stop-loss.
    // Volume / VWAP / VPVR filters are NOT used (the index feed has no volume).
    // =====================================================================
    [Setting(G, "Turn the Liquidity Sweep (CE) strategy on/off. Changes apply to new signals; an open trade keeps running.")]
    public bool Enabled { get; set; } = true;

    /// <summary>No entries before this time (HH:mm) -- avoids the first 15 min of opening volatility.</summary>
    [Setting(G, "No new entries before this time (HH:mm, IST).")]
    public string EarliestEntryTime { get; set; } = "09:30";
    /// <summary>No new entries after this time (HH:mm).</summary>
    [Setting(G, "No new entries after this time (HH:mm, IST).")]
    public string LastEntryTime { get; set; } = "15:00";
    /// <summary>Open positions are force-closed at this time (HH:mm, IST).</summary>
    [Setting(G, "Open trades are closed at this time (HH:mm, IST). They are never carried overnight.")]
    public string ForceExitTime { get; set; } = "15:15";

    [Setting(G, "Short EMA period on the 5-min chart. EMA short above EMA long means: hold with the trailing stop-loss (restart needed).", RestartRequired = true)]
    public int EmaShortPeriod { get; set; } = 9;
    [Setting(G, "Long EMA period on the 5-min chart. When EMA short is below it, the trade is held until Nifty reaches this EMA (restart needed).", RestartRequired = true)]
    public int EmaLongPeriod { get; set; } = 21;
    [Setting(G, "Trend EMA period, used only by the strong-down-trend-day filter (restart needed).", RestartRequired = true)]
    public int EmaTrendPeriod { get; set; } = 50;
    [Setting(G, "'Touch / near' distance: Nifty counts as reaching the long EMA when it is within this many points below it.")]
    public double EmaTouchTolerancePoints { get; set; } = 3.0;
    [Setting(G, "On reaching the long EMA, wait for the 5-min candle close: closes above it = keep holding with the trailing stop-loss, otherwise exit. Off = exit immediately on touch.")]
    public bool WaitForCandleCloseAtEma { get; set; } = true;
    [Setting(G, "Previous trading days of 5-min candles replayed at startup.", RestartRequired = true)]
    public int SeedLookbackTradingDays { get; set; } = 2;

    /// <summary>Max candles to wait for the confirmation candle after the sweep candle.</summary>
    [Setting(G, "Maximum candles to wait for confirmation after the sweep candle (3-4 suggested).")]
    public int ConfirmCandles { get; set; } = 4;
    /// <summary>Minimum candles in the window with a low above the sweep low (higher lows).</summary>
    [Setting(G, "Minimum candles in the confirmation window with a low above the sweep candle's low.")]
    public int MinHigherLows { get; set; } = 1;
    /// <summary>Stop-loss buffer (points) below the previous (red) candle's low. 0 = exactly at the low.</summary>
    [Setting(G, "Stop-loss buffer in Nifty points below the previous (red) candle's low. 0 = stop-loss exactly at that low.")]
    public double SlBufferPoints { get; set; } = 7.0;
    /// <summary>The sweep low must be within this many points of the previous-day low or today's low (support zone).</summary>
    [Setting(G, "Counter-trend entries only (EMA short below EMA long): the sweep low must be within this many Nifty points of the previous-day low or today's low.")]
    public double SupportTolerancePoints { get; set; } = 25.0;
    /// <summary>Skip when EMA long &lt; EMA trend AND price is this % below today's open (strong down-trend day). 0 = filter off.</summary>
    [Setting(G, "Skip when the long EMA is below the trend EMA and Nifty is this % below today's open (strong down-trend day). 0 = filter off.")]
    public double TrendDownPercent { get; set; } = 0.75;

    [Setting(G, "Maximum trades opened per day.")]
    public int MaxTradesPerDay { get; set; } = 2;
    /// <summary>No more trades for the day after this many consecutive losses.</summary>
    [Setting(G, "No more trades for the day after this many consecutive losses.")]
    public int MaxConsecutiveLosses { get; set; } = 2;

    // Premium step-trailing stop-loss (see TrailingStop.cs for the formula and a worked example).

    /// <summary>Initial stop-loss, in premium points, below entry.</summary>
    [Setting(G, "Initial stop-loss, in premium points below entry.")]
    public double TrailingInitialRiskPoints { get; set; } = 25.0;

    /// <summary>Every time the peak premium moves this many points above entry (cumulatively), the stop moves up by TrailingStepSlPoints.</summary>
    [Setting(G, "For every this-many points the price moves up from entry...")]
    public double TrailingStepPoints { get; set; } = 5.0;

    /// <summary>How many points the stop-loss moves up per TrailingStepPoints of favourable move.</summary>
    [Setting(G, "...the stop-loss moves up by this many points.")]
    public double TrailingStepSlPoints { get; set; } = 5.0;

    /// <summary>First target, in points above entry. On reaching it the stop jumps to Entry + TrailingTargetLockPoints (the position is NOT closed); also triggers the MACD "target hit" alert.</summary>
    [Setting(G, "First target (points above entry). The position is not closed here; the stop jumps instead.")]
    public double TrailingTargetPoints { get; set; } = 25.0;

    /// <summary>Stop-loss (points ABOVE entry) once the target is reached; after that it keeps stepping up by TrailingStepSlPoints per TrailingStepPoints.</summary>
    [Setting(G, "When the target is reached the stop moves to Entry + this many points, then keeps stepping.")]
    public double TrailingTargetLockPoints { get; set; } = 10.0;

    /// <summary>After the target: for every this-many extra points gained the stop steps up again. 0 = same as TrailingStepPoints (the old Nifty behaviour).</summary>
    [Setting(G, "After the target: for every this-many extra points gained... (0 = same as the step above)")]
    public double TrailingPostStepPoints { get; set; } = 10.0;

    /// <summary>After the target: how far the stop steps up per TrailingPostStepPoints. 0 = same as TrailingStepSlPoints.</summary>
    [Setting(G, "...the stop-loss moves up by this many points. (0 = same as the step above)")]
    public double TrailingPostStepSlPoints { get; set; } = 5.0;
}

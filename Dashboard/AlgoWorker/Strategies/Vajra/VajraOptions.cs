namespace AlgoWorker.Strategies.Vajra;

/// <summary>VAJRA = Opening Range Breakout on the Nifty 5-min chart (intraday only, bought CE/PE).</summary>
public sealed class VajraOptions
{
    public const string SectionName = "Vajra";
    private const string G = "Vajra (ORB)";

    // Opening Range Breakout (ORB) strategy (5-min timeframe, intraday only). 
    [Setting(G, "Turn VAJRA on/off (restart needed).", RestartRequired = true)]
    public bool Enabled { get; set; } = true;

    /// <summary>IST time-of-day at which any open breakout position is force-closed (no overnight carry).</summary>
    [Setting(G, "Open Breakout positions are force-closed at this time (HH:mm, IST).")]
    public string ForceExitTime { get; set; } = "15:15";

    /// <summary>Maximum number of ORB trades opened per day (re-entries after a stop-loss count). Signals beyond this are logged as skipped.</summary>
    [Setting(G, "Maximum ORB trades opened per day (re-entries after a stop-loss count). Extra signals are logged as skipped.")]
    public int MaxTradesPerDay { get; set; } = 2;

    [Setting(G, "No new ORB entry is taken at / after this time (HH:mm, IST). An open position keeps running until its stop-loss or the force-exit time.")]
    public string LastEntryTime { get; set; } = "15:15";

    [Setting(G, "Initial stop-loss = the option's previous 5-min candle low, but at least this many points below the entry premium.")]
    public double SlMinRiskPoints { get; set; } = 15.0;

    [Setting(G, "...and at most this many points below the entry premium (the stop is moved up to this limit when the candle low is further away).")]
    public double SlMaxRiskPoints { get; set; } = 20.0;

    [Setting(G, "Trailing: every completed step of this many premium points (measured on the highest completed option candle high since entry) raises the stop-loss.")]
    public double TrailStepPoints { get; set; } = 10.0;

    [Setting(G, "Trailing: the stop-loss rises by this many points per completed step.")]
    public double TrailStepSlPoints { get; set; } = 5.0;
}

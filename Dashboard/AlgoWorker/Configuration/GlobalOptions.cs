namespace AlgoWorker.Configuration;

/// <summary>
/// Settings shared by ALL strategies (config section "Global"): lot size, market session, update interval, strike spacing and the
/// CPR alert thresholds. A strategy reads these from here and never keeps its own copy. PCR, Upstox and Telegram are separate sections.
/// </summary>
public sealed class GlobalOptions
{
    public const string SectionName = "Global";

    [Setting("Trading", "Nifty lot size used for the P&L of every strategy (keep it in step with the exchange).")]
    public int LotSize { get; set; } = 65;

    [Setting("Trading", "Strike spacing used for ATM rounding (Nifty = 50).")]
    public int StrikeStepPoints { get; set; } = 50;

    [Setting("Trading", "How often (minutes) a running-trade update is sent to Telegram while a trade is open and the market is open.")]
    public int TradeUpdateIntervalMinutes { get; set; } = 5;

    [Setting("Market session", "Market session start (HH:mm, IST).")]
    public string SessionStartTime { get; set; } = "09:15";

    [Setting("Market session", "Market session end (HH:mm, IST).")]
    public string SessionEndTime { get; set; } = "15:15";

    [Setting("CPR", "CPR width below this % of the close reads as Narrow (trending-day read).")]
    public double CprNarrowThresholdPercent { get; set; } = 0.15;

    [Setting("CPR", "CPR width above this % of the close reads as Wide (range-bound read).")]
    public double CprWideThresholdPercent { get; set; } = 0.40;
}

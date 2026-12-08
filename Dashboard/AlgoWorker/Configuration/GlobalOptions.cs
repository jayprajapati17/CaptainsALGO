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

    [Setting("Trading", "Lots bought per trade, the SAME for Nifty and Bank Nifty (1 to 10). Quantity = lots x lot size, so 3 lots = 3 x 65 on Nifty and 3 x 30 on Bank Nifty. Applies to NEW trades; open trades keep their quantity.")]
    public int Lots { get; set; } = 1;

    [Setting("Trading hours", "No new entry before this time (HH:mm, IST). One window for EVERY strategy on Nifty and Bank Nifty. Open trades are not affected.")]
    public string EntryStartTime { get; set; } = "09:20";

    [Setting("Trading hours", "No new entry at or after this time (HH:mm, IST). One window for EVERY strategy on Nifty and Bank Nifty. Open trades are not affected.")]
    public string EntryEndTime { get; set; } = "15:15";

    [Setting("Trading hours", "Intraday trades (ORB, Liquidity sweep, EMA + MACD + RSI) are force-closed at this time (HH:mm, IST). The carry-forward EMA strategies are not affected.")]
    public string ForceExitTime { get; set; } = "15:15";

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

    [Setting("Option chain", "Show the live Nifty option chain on the Live page (LTP, OI, Delta, Volume of the strikes around ATM, updated every second).")]
    public bool OptionChainEnabled { get; set; } = true;

    [Setting("Option chain", "Strikes shown on each side of the ATM strike (5 = 11 rows). The Worker keeps 2 x (2N+1) option contracts subscribed on the Upstox feed.")]
    public int OptionChainStrikesEachSide { get; set; } = 5;
}
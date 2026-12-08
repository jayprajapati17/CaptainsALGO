namespace AlgoWorker.Strategies.Trishul;

/// <summary>TRISHUL = EMA 9 + MACD (12/26/9) + RSI (14) on the Nifty 5-min chart. Buys ATM CE / PE, intraday only.</summary>
public class TrishulOptions
{
    public const string SectionName = "Trishul";
    private const string G = "Trishul (EMA 9 + MACD + RSI)";

    [Setting(G, "Turn TRISHUL on/off. Changes apply to new signals; an open trade keeps running.")]
    public bool Enabled { get; set; } = true;

    [Setting(G, "Maximum trades opened per day.")]
    public int MaxTradesPerDay { get; set; } = 3;

    [Setting(G, "No more trades for the day after this many losing trades in a row.")]
    public int MaxConsecutiveLosses { get; set; } = 2;

    [Setting(G, "After an opposite MACD crossover closes a trade, also allow a fresh entry on that same candle (off = wait for the next valid setup).")]
    public bool ReverseOnOppositeSignal { get; set; } = false;

    [Setting(G, "EMA period on the index 5-min chart (entry filter: close above / below it).", RestartRequired = true)]
    public int EmaPeriod { get; set; } = 9;

    [Setting(G, "MACD fast EMA period.", RestartRequired = true)]
    public int MacdFastPeriod { get; set; } = 12;

    [Setting(G, "MACD slow EMA period.", RestartRequired = true)]
    public int MacdSlowPeriod { get; set; } = 26;

    [Setting(G, "MACD signal line period.", RestartRequired = true)]
    public int MacdSignalPeriod { get; set; } = 9;

    [Setting(G, "RSI period.", RestartRequired = true)]
    public int RsiPeriod { get; set; } = 14;

    [Setting(G, "RSI reference level: above it for CE entries, below it for PE entries.")]
    public double RsiLevel { get; set; } = 50.0;

    [Setting(G, "Trailing: EMA period on the OPTION's 5-min candles. A completed option candle closing above it lets its low become the new stop-loss.")]
    public int OptionEmaPeriod { get; set; } = 9;
}
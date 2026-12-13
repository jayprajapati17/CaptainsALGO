using System.Globalization;
using AlgoData.Models;

namespace Dashboard.Models;

/// <summary>Small formatting helpers shared by the History and Signals Log views.</summary>
public static class Display
{
    private static readonly CultureInfo In = CultureInfo.GetCultureInfo("en-IN");

    /// <summary>Strategy names shown on the Dashboard. The enum values stay as stored in the DB; only the label changed.</summary>
    public static string Strategy(StrategyType s) => s switch
    {
        StrategyType.Ema => "DHRUVA · EMA 21/50",
        StrategyType.EmaCrossA => "PRAJNA · EMA 9/21 15m",
        StrategyType.EmaCrossB => "MAHAYOG · EMA 9/21 1h",
        StrategyType.Breakout => "VAJRA · ORB",
        StrategyType.Reversal => "SUDARSHAN · Liquidity sweep",
        StrategyType.MacdRsi => "TRISHUL · EMA9 + MACD + RSI",
        StrategyType.Sweep3Tf => "TRINETRA · 3-TF liquidity sweep",
        StrategyType.FibPivot => "SHATKON · EMA9 + Fib pivots",
        StrategyType.Macd => "MACD (retired)",   // removed strategy; its old trades stay visible in History
        _ => s.ToString()
    };

    /// <summary>Bank Nifty runs the same five strategies under their own names.</summary>
    public static string BankNiftyStrategy(StrategyType s) => s switch
    {
        StrategyType.Ema => "ACHALA · EMA 21/50",
        StrategyType.EmaCrossA => "GARUDA · EMA 9/21 15m",
        StrategyType.EmaCrossB => "KALKI · EMA 9/21 1h",
        StrategyType.Breakout => "GANDIVA · ORB",
        StrategyType.Reversal => "BRAHMASTRA · Liquidity sweep",
        StrategyType.MacdRsi => "PINAKA · EMA9 + MACD + RSI",
        _ => Strategy(s)
    };

    /// <summary>The label of a trade / signal row: its strategy name depends on the index it traded.</summary>
    public static string Strategy(StrategyType s, string? underlying) =>
        underlying == Underlyings.BankNifty ? BankNiftyStrategy(s) : Strategy(s);

    /// <summary>Label of a strategy filter chip for the chosen index filter (all | nifty | banknifty).</summary>
    public static string ChipLabel(StrategyType s, string indexFilter)
    {
        if (indexFilter == "banknifty") return BankNiftyStrategy(s);
        if (indexFilter == "nifty" || s == StrategyType.Macd || s == StrategyType.Sweep3Tf || s == StrategyType.FibPivot) return Strategy(s);
        var n = Strategy(s); var b = BankNiftyStrategy(s);
        var cut = n.IndexOf(" · ", StringComparison.Ordinal);
        return cut < 0 ? n : $"{n[..cut]} / {b[..b.IndexOf(" · ", StringComparison.Ordinal)]}{n[cut..]}";
    }

    public static string IndexName(string? underlying) => underlying == Underlyings.BankNifty ? "BANKNIFTY" : "NIFTY";

    public static string DirectionLabel(string direction) => direction switch
    {
        "GoldenCross" => "Golden Cross",
        "DeathCross" => "Death Cross",
        _ => direction // Up / Down / Bullish / Bearish read fine as-is
    };

    public static bool IsBullish(string direction) => direction is "GoldenCross" or "Up" or "Bullish";

    public static string Leg(PositionLeg? leg) => leg switch
    {
        PositionLeg.CurrentWeekItm => "Curr-wk ITM",
        PositionLeg.NextWeekAtm => "Next-wk ATM",
        PositionLeg.Single => "Single",
        _ => string.Empty
    };

    public static string Number(decimal v) => v.ToString("N2", In);

    public static string Money(decimal? v)
    {
        if (v is null) return "\u2014";
        var sign = v > 0 ? "+" : v < 0 ? "-" : "";
        return $"{sign}\u20B9{Math.Abs(v.Value).ToString("N2", In)}";
    }

    public static string Pct(double? v)
    {
        if (v is null) return "";
        var sign = v > 0 ? "+" : v < 0 ? "-" : "";
        return $"{sign}{Math.Abs(v.Value):0.0}%";
    }

    public static string PnlClass(decimal? v) => v switch
    {
        > 0 => "pnl-positive",
        < 0 => "pnl-negative",
        _ => "text-secondary"
    };

    public static string Duration(TimeSpan? t)
    {
        if (t is null) return "\u2014";
        var d = t.Value;
        if (d.TotalMinutes < 1) return "<1m";
        return d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m" : $"{d.Minutes}m";
    }

    public static string ConfidenceBadge(ConfidenceLevel? c) => c switch
    {
        ConfidenceLevel.High => "text-bg-success",
        ConfidenceLevel.Medium => "text-bg-warning",
        ConfidenceLevel.Low => "text-bg-secondary",
        _ => "text-bg-dark"
    };
}
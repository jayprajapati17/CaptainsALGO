namespace AlgoWorker.Strategies.Shared.Ema9x21.Core;

/// <summary>One closed candle. Time is the candle's START time (exchange wall-clock, IST).</summary>
public sealed record Bar(DateTime Time, double Open, double High, double Low, double Close);

public enum Side { Long = 1, Short = -1 }

/// <summary>Central Pivot Range levels. Built from the PREVIOUS day's H/L/C (never today's: look-ahead).</summary>
public readonly record struct CprRange(double Pivot, double Bc, double Tc)
{
    public double Top => Math.Max(Tc, Bc);
    public double Bottom => Math.Min(Tc, Bc);

    public static CprRange FromPreviousDay(double h, double l, double c)
    {
        double pivot = (h + l + c) / 3.0;
        double bc = (h + l) / 2.0;
        double tc = 2.0 * pivot - bc;
        return new CprRange(pivot, bc, tc);
    }
}

/// <summary>What the entry filters get to see for the signal candle. Adx / PrevAdx are null (or NaN) when unknown.</summary>
public readonly record struct FilterContext(Bar Candle, double? Adx, double? PrevAdx, CprRange? Cpr);

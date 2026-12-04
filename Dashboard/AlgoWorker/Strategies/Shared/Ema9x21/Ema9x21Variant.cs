using AlgoData.Models;
using AlgoWorker.Strategies.Shared.Ema9x21.Core;
using AlgoWorker.Configuration;

namespace AlgoWorker.Strategies.Shared.Ema9x21;

/// <summary>Everything that differs between PRAJNA (15-min) and MAHAYOG (1-hour).</summary>
public sealed class Ema9x21Variant
{
    public required string Name { get; init; }               // "Prajna" | "Mahayog"
    public required IEma9x21Settings Settings { get; init; }
    public required string Label { get; init; }              // shown in Telegram messages
    public required StrategyType Strategy { get; init; }     // value stored in Positions.Strategy / SignalLog.Strategy
    public required int CandleMinutes { get; init; }
    public required int FastPeriod { get; init; }
    public required int SlowPeriod { get; init; }
    public required Func<IEntryFilter> CreateFilter { get; init; }
    public required int AdxPeriod { get; init; }

    /// <summary>PRAJNA counts trading days, MAHAYOG counts calendar days.</summary>
    public required Func<ExpiryRule> ExpiryRule { get; init; }
}

/// <summary>Minimum time left to expiry at entry: <paramref name="MinDays"/> trading days (weekdays) or calendar days.</summary>
public sealed record ExpiryRule(int MinDays, bool TradingDays)
{
    public bool Allows(DateOnly today, DateOnly expiry)
    {
        if (expiry <= today) return false;
        return TradingDays ? WeekdaysAfter(today, expiry) >= MinDays : expiry.DayNumber - today.DayNumber >= MinDays;
    }

    /// <summary>Weekdays strictly after <paramref name="from"/> up to and including <paramref name="to"/>. NSE holidays are not known here.</summary>
    public static int WeekdaysAfter(DateOnly from, DateOnly to)
    {
        int n = 0;
        for (var d = from.AddDays(1); d <= to; d = d.AddDays(1))
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) n++;
        return n;
    }
}

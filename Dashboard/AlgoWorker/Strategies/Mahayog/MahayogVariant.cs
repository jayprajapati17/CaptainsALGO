using AlgoData.Models;
using AlgoWorker.Strategies.Shared.Ema9x21.Core;

namespace AlgoWorker.Strategies.Mahayog;

/// <summary>MAHAYOG = EMA 9/21 on 1-hour candles: its candle size, entry filter (optional ADX rising) and expiry rule.</summary>
public static class MahayogVariant
{
    public static Ema9x21Variant Create(MahayogOptions o, string? label = null) => new()
    {
        Name = "Mahayog",
        Settings = o,
        Label = label ?? "MAHAYOG · EMA 9/21 1h",
        Strategy = StrategyType.EmaCrossB,
        CandleMinutes = 60,
        FastPeriod = o.FastPeriod,
        SlowPeriod = o.SlowPeriod,
        CreateFilter = () => o.UseAdxRisingFilter ? new AdxRisingFilter() : new NoFilter(),
        AdxPeriod = o.AdxPeriod,
        ExpiryRule = () => new ExpiryRule(o.MinDaysToExpiry, TradingDays: false)
    };
}

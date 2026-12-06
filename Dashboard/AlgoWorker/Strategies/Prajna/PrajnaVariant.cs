using AlgoData.Models;
using AlgoWorker.Strategies.Shared.Ema9x21.Core;

namespace AlgoWorker.Strategies.Prajna;

/// <summary>PRAJNA = EMA 9/21 on 15-minute candles: its candle size, entry filter (CPR) and expiry rule.</summary>
public static class PrajnaVariant
{
    public static Ema9x21Variant Create(PrajnaOptions o, string? label = null) => new()
    {
        Name = "Prajna",
        Settings = o,
        Label = label ?? "PRAJNA · EMA 9/21 15m",
        Strategy = StrategyType.EmaCrossA,
        CandleMinutes = 15,
        FastPeriod = o.FastPeriod,
        SlowPeriod = o.SlowPeriod,
        CreateFilter = () => o.UseCprFilter ? new CprFilter() : new NoFilter(),
        AdxPeriod = 14,
        ExpiryRule = () => new ExpiryRule(o.MinDaysToExpiry, TradingDays: true)
    };
}

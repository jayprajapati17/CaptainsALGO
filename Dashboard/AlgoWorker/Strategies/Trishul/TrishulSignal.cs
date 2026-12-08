namespace AlgoWorker.Strategies.Trishul;

/// <summary>A confirmed entry: all three conditions (close vs EMA 9, RSI vs 50, MACD crossover) true on the same completed 5-min candle.</summary>
public sealed record TrishulSignal(
    bool Bullish,
    DateTimeOffset CandleOpenTime,
    decimal Spot,
    double Ema,
    double Rsi,
    double Macd,
    double MacdSignal)
{
    public DateTimeOffset ConfirmedAtCandleTime => CandleOpenTime;
}

/// <summary>What one closed index candle produced: the MACD crossover direction (for exits) and, when all filters agree, an entry signal.</summary>
public readonly record struct TrishulCandleResult(bool CrossUp, bool CrossDown, TrishulSignal? Entry);
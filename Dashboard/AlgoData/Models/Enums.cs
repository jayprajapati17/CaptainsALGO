namespace AlgoData.Models;

public enum StrategyType
{
    Ema,
    Breakout,
    Macd,
    Reversal,
    EmaCrossA,   // EMA 9/21 options strategy, 15-minute candles (Strategy A)
    EmaCrossB,   // EMA 9/21 options strategy, 1-hour candles (Strategy B)
    MacdRsi,     // EMA 9 + MACD + RSI, 5-minute candles (TRISHUL / PINAKA)
    Sweep3Tf,    // 3-timeframe liquidity sweep (TRINETRA), multi-day carry-forward
    FibPivot     // EMA 9 + Fibonacci daily pivots, 5-minute candles (SHATKON), intraday
}

public enum ConfidenceLevel
{
    High,
    Medium,
    Low
}

public enum OptionType
{
    CE,
    PE
}

public enum PositionStatus
{
    Open,
    Closed
}

/// <summary>Matches Positions.Leg -- null for Breakout (single-leg strategy).</summary>
public enum PositionLeg
{
    CurrentWeekItm,
    NextWeekAtm,
    /// <summary>Bank Nifty: one contract chosen by premium band (no ITM/next-expiry pair).</summary>
    Single
}
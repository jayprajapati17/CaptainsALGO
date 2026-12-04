namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>An EMA crossover that has just happened: the signal candle (Nifty chart) that the next candle must confirm.</summary>
public sealed record CrossoverInfo(bool Bullish, DateTimeOffset Time, decimal High, decimal Low, decimal Close, double Adx);

/// <summary>The candle after a crossover did not close beyond the signal candle's High (bullish) / Low (bearish): the signal is skipped.</summary>
public sealed record CrossoverRejectedInfo(bool Bullish, decimal SignalLevel, decimal NextClose);

/// <summary>The next candle did not confirm: the previous-candle break logic starts (no entry yet). The reference candle's High / Low is what must break.</summary>
public sealed record PullbackInfo(bool Bullish, decimal ReferenceHigh, decimal ReferenceLow, string Reason);

/// <summary>The setup was abandoned.</summary>
public sealed record PullbackCancelledInfo(bool Bullish, string Reason);

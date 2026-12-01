namespace AlgoWorker.Services.EmaTrail;

/// <summary>An EMA crossover that has just happened: the signal candle (Nifty chart) that the next candle must confirm.</summary>
public sealed record CrossoverInfo(bool Bullish, DateTimeOffset Time, decimal High, decimal Low, decimal Close, double Adx);

/// <summary>The candle after a crossover did not close beyond the signal candle's close: the signal is skipped.</summary>
public sealed record CrossoverRejectedInfo(bool Bullish, decimal SignalClose, decimal NextClose);

/// <summary>The next candle did not confirm: the pullback logic starts (no entry yet).</summary>
public sealed record PullbackInfo(bool Bullish, string FastName, string SlowName, decimal SignalClose, decimal NextClose, int MaxWaitCandles, string Reason);

/// <summary>The pullback candle was found: a close beyond its high (bullish) / low (bearish) triggers the entry.</summary>
public sealed record PullbackCandleInfo(bool Bullish, string LevelName, decimal High, decimal Low, decimal Close, DateTimeOffset Time);

/// <summary>The pullback setup was abandoned.</summary>
public sealed record PullbackCancelledInfo(bool Bullish, string Reason);

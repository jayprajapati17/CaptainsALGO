namespace AlgoWorker.Services.EmaTrail;

/// <summary>An EMA crossover that has just happened: the signal candle (Nifty chart) that the next candle must confirm.</summary>
public sealed record CrossoverInfo(bool Bullish, DateTimeOffset Time, decimal High, decimal Low, decimal Close, double Adx);

/// <summary>The candle after a crossover did not close beyond the signal candle's close: the signal is skipped.</summary>
public sealed record CrossoverRejectedInfo(bool Bullish, decimal SignalClose, decimal NextClose);

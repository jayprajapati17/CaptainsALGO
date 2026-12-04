namespace AlgoWorker.Strategies.Shared.Ema9x21;

/// <summary>What the shared EMA 9/21 runner reads from PRAJNA's or MAHAYOG's own options section.</summary>
public interface IEma9x21Settings
{
    bool Enabled { get; }
    int FastPeriod { get; }
    int SlowPeriod { get; }
    int HistoryCandles { get; }
    bool PullbackEnabled { get; }
    bool RequireBullishConfirmation { get; }
    string LastEntryTime { get; }
    string SlTriggerMode { get; }
    int TrailPeriod { get; }
    double PremiumMin { get; }
    double PremiumMax { get; }
    double PremiumTargetMid { get; }
    int RollWhenDaysToExpiryAtMost { get; }
    /// <summary>Minimum days left to expiry at entry (trading days for PRAJNA, calendar days for MAHAYOG).</summary>
    int MinDaysToExpiry { get; }
    int AdxPeriod { get; }
}

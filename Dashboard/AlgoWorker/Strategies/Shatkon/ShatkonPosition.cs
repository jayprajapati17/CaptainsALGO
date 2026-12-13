namespace AlgoWorker.Strategies.Shatkon;

/// <summary>Virtual (paper) position of SHATKON: one option (CE for a bullish signal, PE for a bearish one).</summary>
public sealed class ShatkonPosition
{
    public int Id { get; set; }
    public DateTimeOffset LastBroadcastAt { get; set; }

    public required bool Bullish { get; init; }
    public required string Setup { get; init; }
    public required decimal SpotAtEntry { get; init; }
    public required decimal TargetSpot { get; set; }   // underlying reference target; 0 after a restart (not stored)
    public required OptionInstrument Instrument { get; init; }
    public required int Quantity { get; init; }
    public required decimal EntryPremium { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }

    public decimal LastKnownPremium { get; set; }
    public DateTimeOffset LastTickAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastFeedCheckAt { get; set; }
    public DateTimeOffset LastUpdateSentAt { get; set; }
    public bool IsOpen { get; set; } = true;

    public decimal PeakPremium { get; set; }
    public decimal InitialStopLoss { get; set; }
    public decimal CurrentStopLoss { get; set; }
    public bool TrailingActive => CurrentStopLoss > InitialStopLoss;

    /// <summary>Start (IST) of the last completed option candle already checked against the option EMA exit.</summary>
    public DateTime LastProcessedCandleStart { get; set; }
    public DateTimeOffset LastEmaCheckAt { get; set; }

    public decimal PnlRupees => (LastKnownPremium - EntryPremium) * Quantity;
    public double PnlPercent => EntryPremium == 0 ? 0 : (double)((LastKnownPremium - EntryPremium) / EntryPremium) * 100.0;
}

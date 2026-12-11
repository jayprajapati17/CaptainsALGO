using AlgoWorker.Models;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// One open paper position of TRINETRA. A trade is split into two legs when it has at least 2 lots: the first leg exits at target 1,
/// the second at target 2 (and its stop moves to cost once the first leg is out). Stops and targets are index (Nifty spot) levels.
/// </summary>
public sealed class TrinetraLeg
{
    public int Id { get; set; }
    public required bool Bullish { get; init; }
    public required OptionInstrument Instrument { get; init; }
    public required int Quantity { get; init; }
    public required decimal EntryPremium { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }
    public required decimal EntrySpot { get; init; }

    public decimal StopSpot { get; set; }
    public decimal TargetSpot { get; set; }
    /// <summary>True for the leg that exits at target 1 (its exit moves the other leg's stop to cost).</summary>
    public bool IsFirstTargetLeg { get; set; }
    public bool BreakevenMoved { get; set; }

    public decimal LastPremium { get; set; }
    public decimal PeakPremium { get; set; }
    public DateTimeOffset LastTickAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastBroadcastAt { get; set; }
    public DateTimeOffset LastUpdateSentAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastFeedCheckAt { get; set; }
    public bool IsOpen { get; set; } = true;

    public decimal PnlRupees => (LastPremium - EntryPremium) * Quantity;
    public double PnlPercent => EntryPremium == 0 ? 0 : (double)((LastPremium - EntryPremium) / EntryPremium) * 100.0;
}
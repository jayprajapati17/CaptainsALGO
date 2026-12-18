using AlgoWorker.Strategies.Shared.Ema9x21.Core;
using AlgoWorker.Models;

namespace AlgoWorker.Strategies.Shared.Ema9x21;

/// <summary>The paper option position behind one open EMA 9/21 trade (one leg per strategy).</summary>
public sealed class Ema9x21Leg
{
    public int Id { get; set; } = -1;                     // Positions.Id (-1 if the DB write failed)
    public required Side Side { get; init; }
    public required OptionInstrument Instrument { get; init; }
    public required int LotSize { get; init; }

    public required decimal IndexEntry { get; init; }     // Nifty spot when the leg was opened
    public decimal IndexStop { get; set; }                // current index stop-loss (carried over unchanged by an expiry roll)
    public decimal InitialIndexStop { get; init; }

    public required decimal EntryPremium { get; init; }
    public decimal LastPremium { get; set; }
    /// <summary>When a live tick for this option last arrived (used to detect a silent feed).</summary>
    public DateTimeOffset LastTickAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastFeedCheckAt { get; set; }
    public required DateTimeOffset OpenedAt { get; init; }
    public DateTimeOffset LastBroadcastAt { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset LastUpdateSentAt { get; set; } = DateTimeOffset.UtcNow;   // Telegram position updates

    /// <summary>The trailing stop-loss on the option premium chart (EMA of the option premium).</summary>
    public AlgoWorker.Strategies.Shared.EmaTrail.EmaTrailState? Trail { get; set; }
    public AlgoWorker.Strategies.Shared.EmaTrail.OptionPremiumSeries? Series { get; set; }
    public decimal TrailLevel => Trail?.Level ?? 0m;

    public decimal PnlRupees => (LastPremium - EntryPremium) * LotSize;
    public double PnlPercent => EntryPremium == 0 ? 0 : (double)((LastPremium - EntryPremium) / EntryPremium) * 100.0;
    public bool IsCall => Instrument.Type == OptionType.Call;
}
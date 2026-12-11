namespace AlgoWorker.Strategies.Trishul;

/// <summary>Virtual (paper) position of TRISHUL: one ATM option (CE for a bullish signal, PE for a bearish one).</summary>
public sealed class TrishulPosition
{
    public int Id { get; set; }
    public DateTimeOffset LastBroadcastAt { get; set; }

    public required TrishulSignal Signal { get; init; }
    public required OptionInstrument Instrument { get; init; }
    public required int LotSize { get; init; }
    public required decimal EntryPremium { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }

    public decimal LastKnownPremium { get; set; }
    /// <summary>When a live tick for this option last arrived (used to detect a silent feed).</summary>
    public DateTimeOffset LastTickAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastFeedCheckAt { get; set; }
    public DateTimeOffset LastUpdateSentAt { get; set; }
    public bool IsOpen { get; set; } = true;

    public decimal PeakPremium { get; set; }

    /// <summary>Previous completed option 5-min candle low at entry.</summary>
    public decimal InitialStopLoss { get; set; }

    /// <summary>The active option-premium stop-loss. It only ever moves up.</summary>
    public decimal CurrentStopLoss { get; set; }

    public bool TrailingActive => CurrentStopLoss > InitialStopLoss;

    /// <summary>Start (IST) of the last completed option candle already used for the trailing stop-loss.</summary>
    public DateTime LastProcessedCandleStart { get; set; }
    public DateTimeOffset LastTrailCheckAt { get; set; }

    public bool Bullish => Signal.Bullish;
    public decimal PnlRupees => (LastKnownPremium - EntryPremium) * LotSize;
    public double PnlPercent => EntryPremium == 0 ? 0 : (double)((LastKnownPremium - EntryPremium) / EntryPremium) * 100.0;
}
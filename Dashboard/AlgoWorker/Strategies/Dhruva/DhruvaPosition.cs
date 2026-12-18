namespace AlgoWorker.Strategies.Dhruva;

/// <summary>
/// A paper-traded position opened the moment a signal is confirmed. NO real order
/// is ever placed against Upstox for this -- it exists purely so the bot can push
/// live P&amp;L updates to Telegram, per the user's explicit choice (design doc Section 6, point 4).
/// </summary>
public sealed class DhruvaPosition
{
    // >>> CHANGED (Task 3): now the DB-assigned Id from IPositionRepository.SaveOpenedAsync,
    // set right after the position is created. -1 if that save failed (non-fatal --
    // see DhruvaTracker.OpenLegAsync). Defaults to 0 in the brief window
    // between construction and the save completing.
    public int Id { get; set; }

    /// <summary>Throttle for per-tick live SignalR broadcasts (Task 8) -- at most ~1/sec per position.</summary>
    public DateTimeOffset LastBroadcastAt { get; set; }

    public required DhruvaSignal Signal { get; init; }
    public required OptionInstrument Instrument { get; init; }
    public required int LotSize { get; init; }
    public required decimal EntryPremium { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }

    // >>> NEW: which leg this position represents (current-week ITM or
    // next-week ATM) -- every signal now opens both simultaneously.
    public required OptionLeg Leg { get; init; }

    public decimal LastKnownPremium { get; set; }
    /// <summary>When a live tick for this option last arrived (used to detect a silent feed).</summary>
    public DateTimeOffset LastTickAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastFeedCheckAt { get; set; }

    public double AdxPeakSinceEntry { get; set; }
    public DateTimeOffset LastUpdateSentAt { get; set; }
    public bool IsOpen { get; set; } = true;

    // >>> NEW: per-leg stop-loss / trailing stop-loss state (points = option premium rupees).
    /// <summary>Highest premium observed since this leg's entry -- the anchor the trailing stop is measured back from.</summary>
    public decimal PeakPremium { get; set; }

    /// <summary>Currently active stop-loss premium for this leg, per the shared 3-phase
    /// trailing rule (see TrailingStopCalculator.cs) -- never moves down.</summary>
    public decimal CurrentStopLossPremium { get; set; }

    /// <summary>True once this leg's profit has reached Phase 2 (or beyond) of the shared trailing rule.</summary>
    public bool TrailingActive { get; set; }

    // ---- EMA-trail stop-loss rules (see Services/EmaTrail) ----
    /// <summary>True when this leg uses the EMA-trail rules (initial Nifty stop-loss + option-premium EMA trailing stop).</summary>
    public bool UsesEmaTrail { get; set; }

    /// <summary>Initial stop-loss as a NIFTY level: the signal candle's low (CE) / high (PE). Checked on every index tick.</summary>
    public decimal IndexStopLoss { get; set; }

    /// <summary>The trailing stop-loss on the option premium chart (EMA 50 for EMA 21/50). Updated after each completed candle.</summary>
    public AlgoWorker.Strategies.Shared.EmaTrail.EmaTrailState? Trail { get; set; }

    /// <summary>The option's own premium candles + EMA.</summary>
    public AlgoWorker.Strategies.Shared.EmaTrail.OptionPremiumSeries? Series { get; set; }

    public decimal PnlRupees => (LastKnownPremium - EntryPremium) * LotSize;

    public double PnlPercent => EntryPremium == 0
        ? 0
        : (double)((LastKnownPremium - EntryPremium) / EntryPremium) * 100.0;
}
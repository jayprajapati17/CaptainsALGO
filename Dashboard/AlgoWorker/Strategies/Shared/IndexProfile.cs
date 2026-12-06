using AlgoWorker.Configuration;
using AlgoWorker.Models;
using AlgoWorker.Services;

namespace AlgoWorker.Strategies.Shared;

/// <summary>A chosen option contract and its last price (what a strategy needs to open a position).</summary>
public sealed record OptionPick(OptionInstrument Instrument, decimal Premium);

/// <summary>Picks the option contract to buy by a premium rule (Bank Nifty). Nifty strategies use their own strike rules instead.</summary>
public interface IPremiumPicker
{
    /// <param name="skipCurrentExpiry">A roll: take the expiry AFTER the one that would normally be chosen today.</param>
    Task<(OptionPick? Pick, string? SkipReason)> PickAsync(OptionType type, DateOnly today, CancellationToken ct, bool skipCurrentExpiry = false);
}

/// <summary>Strategy name + the texts used in Telegram titles and logs, so one strategy class can run under two names (DHRUVA / ACHALA ...).</summary>
public sealed record StrategyBrand(string Name, string Title);

/// <summary>
/// Everything that differs between the indices a strategy can trade: the index itself, lot size, strike spacing, the entry window
/// and (Bank Nifty) the premium-based option picker. Numbers are read live from the options objects, so a Settings change applies at once.
/// </summary>
public abstract class IndexProfile
{
    public abstract IndexTarget Target { get; }
    public abstract int LotSize { get; }
    public abstract int StrikeStep { get; }

    /// <summary>Premium-based option choice, or null when the strategy uses its own strike rule (Nifty).</summary>
    public virtual IPremiumPicker? Picker => null;

    /// <summary>False outside the index's own entry window (a skipped signal is logged by the caller).</summary>
    public virtual bool EntryAllowed(DateTimeOffset when) => true;

    public virtual string EntryWindowText => "";

    public string Name => Target.Name;
    public string Underlying => Target.Underlying;
    public string UnderlyingKey => Target.UnderlyingKey;
}

public sealed class NiftyProfile : IndexProfile
{
    private readonly GlobalOptions _global;
    public NiftyProfile(GlobalOptions global, UpstoxOptions upstox)
    {
        _global = global;
        Target = new IndexTarget("Nifty", AlgoData.Models.Underlyings.Nifty50, upstox.NiftyInstrumentKey);
    }
    public override IndexTarget Target { get; }
    public override int LotSize => _global.LotSize;
    public override int StrikeStep => _global.StrikeStepPoints;
}

public sealed class BankNiftyProfile : IndexProfile
{
    private readonly BankNiftyOptions _o;
    private readonly IPremiumPicker _picker;

    public BankNiftyProfile(BankNiftyOptions options, UpstoxOptions upstox, IPremiumPicker picker)
    {
        _o = options;
        _picker = picker;
        Target = new IndexTarget("BankNifty", AlgoData.Models.Underlyings.BankNifty, upstox.BankNiftyInstrumentKey);
    }

    public override IndexTarget Target { get; }
    public override int LotSize => _o.LotSize;
    public override int StrikeStep => _o.StrikeStepPoints;
    public override IPremiumPicker? Picker => _picker;

    public override string EntryWindowText => $"{_o.EntryStartTime}–{_o.EntryEndTime}";

    public override bool EntryAllowed(DateTimeOffset when)
    {
        if (!TimeOfDay.TryParse(_o.EntryStartTime, out var start) || !TimeOfDay.TryParse(_o.EntryEndTime, out var end)) return true;
        var t = TimeOnly.FromDateTime(AlgoData.Models.MarketTime.ToIst(when).DateTime);
        return t >= start && t < end;
    }
}

using AlgoWorker.Configuration;
using AlgoWorker.Models;
using AlgoWorker.Strategies.Shared;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Services;

/// <summary>Which expiry and which premium band a Bank Nifty entry uses on a given day.</summary>
public sealed record BankNiftyChoiceRule(DateOnly Expiry, bool FirstHalf);

/// <summary>
/// The Bank Nifty monthly-expiry rule as a pure function (unit-testable without Upstox):
///  - the chosen expiry is the nearest listed one on or after today; on the expiry day itself it is the NEXT month's expiry;
///  - the premium band is "first half" (e.g. 450-550) from the expiry day until the 15th of the chosen expiry's month,
///    and "second half" (e.g. 250-300) from the 16th until the day before that expiry.
/// Example, Dec expiry on the 29th: Dec 1-15 first half, Dec 16-28 second half, Dec 29 -> Jan expiry, first half until Jan 15.
/// </summary>
public static class BankNiftyExpiryRule
{
    public static BankNiftyChoiceRule? Resolve(DateOnly today, IReadOnlyList<DateOnly> expiries, int firstHalfUntilDay, bool skipCurrentExpiry = false, bool forceFirstHalf = false)
    {
        var upcoming = expiries.Where(e => e >= today).OrderBy(e => e).ToList();
        if (upcoming.Count == 0) return null;

        var index = 0;
        if (upcoming[0] == today || skipCurrentExpiry) index = 1;   // expiry day (or a roll): the next expiry
        if (index >= upcoming.Count) return null;

        var expiry = upcoming[index];
        var lastDay = Math.Clamp(firstHalfUntilDay, 1, DateTime.DaysInMonth(expiry.Year, expiry.Month));
        var firstHalf = forceFirstHalf || today <= new DateOnly(expiry.Year, expiry.Month, lastDay);   // forceFirstHalf = the manual switch in Settings
        return new BankNiftyChoiceRule(expiry, firstHalf);
    }
}

/// <summary>Picks the Bank Nifty option by the premium rule: expiry and band from <see cref="BankNiftyExpiryRule"/>, strike = the listed contract whose live price is closest to the band's target.</summary>
public sealed class BankNiftyOptionPicker : IPremiumPicker
{
    private readonly UpstoxRestClient _rest;
    private readonly ExpiryProvider _expiries;
    private readonly BankNiftyOptions _o;
    private readonly UpstoxOptions _upstox;
    private readonly ILogger<BankNiftyOptionPicker> _logger;

    public BankNiftyOptionPicker(UpstoxRestClient rest, ExpiryProvider expiries, IOptions<BankNiftyOptions> options, IOptions<UpstoxOptions> upstox, ILogger<BankNiftyOptionPicker> logger)
    {
        _rest = rest; _expiries = expiries; _o = options.Value; _upstox = upstox.Value; _logger = logger;
    }

    public async Task<(OptionPick? Pick, string? SkipReason)> PickAsync(OptionType type, DateOnly today, CancellationToken ct, bool skipCurrentExpiry = false)
    {
        var key = _upstox.BankNiftyInstrumentKey;
        var listed = await _expiries.GetExpiriesAsync(key, ct);
        var rule = BankNiftyExpiryRule.Resolve(today, listed, _o.FirstHalfUntilDay, skipCurrentExpiry, _o.ForceFirstHalf);
        if (rule is null) return (null, "No listed Bank Nifty expiry to trade");

        var (min, max, target) = rule.FirstHalf
            ? ((decimal)_o.FirstHalfPremiumMin, (decimal)_o.FirstHalfPremiumMax, (decimal)_o.FirstHalfPremiumTarget)
            : ((decimal)_o.SecondHalfPremiumMin, (decimal)_o.SecondHalfPremiumMax, (decimal)_o.SecondHalfPremiumTarget);
        var label = type == OptionType.Call ? "CE" : "PE";

        var contracts = (await _rest.GetOptionContractsAsync(key, ct)).Where(c => c.Type == type && c.Expiry == rule.Expiry).ToList();
        if (contracts.Count == 0) return (null, $"No Bank Nifty {label} contracts listed for {rule.Expiry:dd-MMM-yyyy}");

        var prices = await _rest.GetLastTradedPricesAsync(contracts.Select(c => c.InstrumentKey).ToList(), ct);
        var quoted = contracts
            .Where(c => prices.TryGetValue(c.InstrumentKey, out var p) && p > 0)
            .Select(c => (Contract: c, Premium: prices[c.InstrumentKey]))
            .ToList();
        if (quoted.Count == 0) return (null, $"No live prices for Bank Nifty {label} {rule.Expiry:dd-MMM-yyyy}");

        var inBand = quoted.Where(x => x.Premium >= min && x.Premium <= max).OrderBy(x => Math.Abs(x.Premium - target)).ToList();
        (OptionContract Contract, decimal Premium) best;
        if (inBand.Count > 0) best = inBand[0];
        else
        {
            best = quoted.OrderBy(x => Math.Abs(x.Premium - target)).First();
            var outside = best.Premium < min ? min - best.Premium : best.Premium - max;
            if (outside > (decimal)_o.OutsideBandTolerance)
                return (null, $"No Bank Nifty {label} strike with premium {min:0}-{max:0} for {rule.Expiry:dd-MMM} (closest was {best.Contract.Strike} at {best.Premium:0.##})");
            _logger.LogWarning("Bank Nifty {Type} {Expiry}: no strike inside {Min}-{Max}; taking {Strike} at {Premium} (within the {Tol}-point tolerance).",
                label, rule.Expiry, min, max, best.Contract.Strike, best.Premium, _o.OutsideBandTolerance);
        }

        var c0 = best.Contract;
        _logger.LogInformation("Bank Nifty pick: {Symbol} @ {Premium} (expiry {Expiry}, {Band} band {Min}-{Max}).",
            c0.TradingSymbol, best.Premium, rule.Expiry, rule.FirstHalf ? "first-half" : "second-half", min, max);
        return (new OptionPick(new OptionInstrument(c0.InstrumentKey, c0.TradingSymbol, c0.Strike, c0.Type, c0.Expiry), best.Premium), null);
    }
}
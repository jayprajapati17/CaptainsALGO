using AlgoData.Models;
using AlgoWorker.Strategies.Shared.Ema9x21.Core;
using AlgoWorker.Models;

namespace AlgoWorker.Strategies.Shared.EmaTrail;

/// <summary>One completed candle of the option premium chart (strategy interval) and the trailing EMA after it.</summary>
public sealed record PremiumCandle(DateTime StartIst, decimal Open, decimal High, decimal Low, decimal Close, double Ema);

/// <summary>
/// The premium chart of ONE option contract, at the strategy's candle interval, with its trailing EMA (EMA 21 for EMA 9/21,
/// EMA 50 for EMA 21/50) calculated on the candle CLOSES (EMA seeded with the first close, alpha = 2 / (period + 1)).
/// Built from Upstox's own 15-minute candles of the contract (history for the warm-up, then the day's candles); an interval of
/// 60 minutes is assembled from them on the 09:15 grid (09:15, 10:15 ... 15:15 -- the last one being 15 minutes long), exactly
/// like the index candles. A 15-minute slot in which the option did not trade has no candle and is simply skipped.
/// </summary>
public sealed class OptionPremiumSeries
{
    private static readonly TimeSpan SessionOpen = new(9, 15, 0);
    private static readonly TimeSpan LastSlot = new(15, 15, 0);

    private readonly UpstoxRestClient _rest;
    private readonly string _instrumentKey;
    private readonly int _minutes;
    private readonly Ema _ema;
    private readonly ILogger _logger;
    private readonly List<Candle> _bucket = new();
    private DateTime _lastFedSlot = DateTime.MinValue;

    public OptionPremiumSeries(UpstoxRestClient rest, string instrumentKey, int candleMinutes, int emaPeriod, ILogger logger)
    {
        _rest = rest;
        _instrumentKey = instrumentKey;
        _minutes = Math.Max(15, candleMinutes / 15 * 15);   // multiples of 15 only
        _ema = new Ema(Math.Max(2, emaPeriod));
        _logger = logger;
    }

    /// <summary>The EMA after the last completed candle (null until the first candle).</summary>
    public double? Ema => _ema.Value;

    public int CandleCount { get; private set; }

    /// <summary>Warm-up: about a month of the contract's own history plus today's completed candles. Failures are logged, not fatal.</summary>
    public async Task SeedAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToIst().DateTime);
        try
        {
            var to = today.AddDays(-1);
            var history = await _rest.GetHistoricalCandlesAsync(_instrumentKey, to.AddDays(-26), to, 15, ct);
            Feed(history, collect: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
        {
            _logger.LogWarning(ex, "EMA trail: could not fetch the history of {Key} -- the EMA will warm up from today's candles only.", _instrumentKey);
        }

        await AdvanceAsync(ct);   // today's completed candles
        _logger.LogInformation("EMA trail: {Key} warmed up on {Count} {Minutes}-min candle(s), EMA {Ema}.",
            _instrumentKey, CandleCount, _minutes, _ema.Value is { } e ? e.ToString("N2") : "n/a");
    }

    /// <summary>Fetches today's candles and returns the NEW completed candles of the strategy interval, in order (usually 0 or 1).</summary>
    public async Task<List<PremiumCandle>> AdvanceAsync(CancellationToken ct)
    {
        var result = new List<PremiumCandle>();
        try
        {
            var candles = await _rest.GetIntradayCandlesAsync(_instrumentKey, 15, ct);
            Feed(candles, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
        {
            _logger.LogWarning(ex, "EMA trail: could not fetch today's candles of {Key}.", _instrumentKey);
        }
        return result;
    }

    private void Feed(IEnumerable<Candle> candles, List<PremiumCandle>? collect)
    {
        var nowIst = DateTimeOffset.UtcNow.ToIst().DateTime;
        foreach (var c in candles.OrderBy(c => c.OpenTime))
        {
            var start = c.OpenTime.ToIst().DateTime;
            if (start <= _lastFedSlot || start.AddMinutes(15) > nowIst) continue;   // already seen, or not closed yet
            _lastFedSlot = start;

            if (_minutes == 15) { Complete(new[] { c }, start, collect); continue; }

            if (_bucket.Count > 0 && (Slot(_bucket[0]) != Slot(c) || _bucket[0].OpenTime.ToIst().Date != start.Date))
            {
                _logger.LogDebug("EMA trail: dropping an incomplete {Minutes}-min bucket of {Key} (a 15-min slot had no trade).", _minutes, _instrumentKey);
                _bucket.Clear();
            }
            _bucket.Add(c);

            var fromOpen = (start.TimeOfDay - SessionOpen).TotalMinutes;
            if (fromOpen % _minutes == _minutes - 15 || start.TimeOfDay == LastSlot)
            {
                var first = _bucket[0].OpenTime.ToIst().DateTime;
                Complete(_bucket.ToList(), first, collect);
                _bucket.Clear();
            }
        }
    }

    private int Slot(Candle c) => (int)((c.OpenTime.ToIst().TimeOfDay - SessionOpen).TotalMinutes / _minutes);

    private void Complete(IReadOnlyList<Candle> parts, DateTime startIst, List<PremiumCandle>? collect)
    {
        var open = parts[0].Open;
        var high = parts.Max(p => p.High);
        var low = parts.Min(p => p.Low);
        var close = parts[^1].Close;
        var ema = _ema.Update((double)close);
        CandleCount++;
        collect?.Add(new PremiumCandle(startIst, open, high, low, close, ema));
    }
}

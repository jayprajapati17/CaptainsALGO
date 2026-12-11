using AlgoWorker.Models;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>One candle of any timeframe in exchange (IST) wall-clock time.</summary>
public sealed record TfBar(DateTime Start, DateTime End, decimal Open, decimal High, decimal Low, decimal Close)
{
    public decimal Range => High - Low;
    public decimal Body => Math.Abs(Close - Open);
    public DateOnly Day => DateOnly.FromDateTime(Start);

    public static TfBar From5Min(Candle c)
    {
        var start = AlgoData.Models.MarketTime.ToIst(c.OpenTime).DateTime;
        return new TfBar(start, start.AddMinutes(5), c.Open, c.High, c.Low, c.Close);
    }

    /// <summary>The same candle mirrored around zero. A bearish setup is evaluated as a bullish one on mirrored candles.</summary>
    public TfBar Mirror() => new(Start, End, -Open, -Low, -High, -Close);

    public override string ToString() => $"{Start:dd-MMM HH:mm} O{Open:N2} H{High:N2} L{Low:N2} C{Close:N2}";
}

/// <summary>Builds N-minute candles (aligned to the 09:15 session start) out of completed 5-minute candles.</summary>
public sealed class BarAggregator
{
    private static readonly TimeSpan SessionStart = new(9, 15, 0);
    private static readonly TimeSpan SessionEnd = new(15, 30, 0);
    private readonly int _minutes;
    private TfBar? _cur;

    public BarAggregator(int minutes) { _minutes = minutes; }

    public void Reset() => _cur = null;

    /// <summary>Feeds one completed 5-minute candle. Returns every N-minute candle that this call completed (usually none or one).</summary>
    public List<TfBar> Add(TfBar five)
    {
        var done = new List<TfBar>();
        var start = BucketStart(five.Start);
        if (_cur is not null && _cur.Start != start)
        {
            done.Add(_cur);   // the bucket ended without its last 5M candle (a gap in the data): close it with what it has
            _cur = null;
        }

        if (_cur is null)
            _cur = new TfBar(start, BucketEnd(start), five.Open, five.High, five.Low, five.Close);
        else
            _cur = _cur with { High = Math.Max(_cur.High, five.High), Low = Math.Min(_cur.Low, five.Low), Close = five.Close };

        if (five.End >= _cur.End)
        {
            done.Add(_cur);
            _cur = null;
        }
        return done;
    }

    private DateTime BucketStart(DateTime t)
    {
        var minutes = (int)(t.TimeOfDay - SessionStart).TotalMinutes;
        var idx = Math.Max(0, minutes / _minutes);
        return t.Date + SessionStart + TimeSpan.FromMinutes(idx * _minutes);
    }

    private DateTime BucketEnd(DateTime start)
    {
        var end = start.AddMinutes(_minutes);
        var close = start.Date + SessionEnd;
        return end > close ? close : end;
    }
}

/// <summary>One 1H liquidity level that can be swept.</summary>
public sealed record LiquidityLevel(string Kind, decimal Price, string Detail);

/// <summary>Stage 1: a completed 1H sweep that is being followed.</summary>
public sealed class HtfSetup
{
    public required int Id { get; init; }
    public required bool Bullish { get; init; }
    public required LiquidityLevel Level { get; init; }
    public required TfBar Sweep { get; init; }
    public required int CreatedSession { get; init; }
    /// <summary>Extreme of the sweep candle: its low (bullish) / high (bearish). A 1H close beyond it kills the setup.</summary>
    public decimal Extreme => Bullish ? Sweep.Low : Sweep.High;
}

/// <summary>Stage 2 in progress: the 15M secondary sweep has happened, displacement / MSS / FVG are awaited.</summary>
public sealed class Pending15m
{
    public required decimal Level { get; init; }
    public required TfBar SweepBar { get; init; }
    public required int SweepIndex { get; init; }
    /// <summary>Close beyond this (above for bullish) is the market-structure shift. Kept in real prices.</summary>
    public required decimal MssLevel { get; init; }
    public int Waited { get; set; }
    public bool MssLogged { get; set; }
}

/// <summary>Stage 2 done: the 15M confirmation, kept (with its context) until the zone is used or dies.</summary>
public sealed class Confirmation15m
{
    public required DateTime ConfirmedAt { get; init; }
    public required int Session { get; init; }
    public required DateTime WindowStart { get; init; }
    public required decimal SweepLevel { get; init; }
    public required decimal SweepExtreme { get; init; }
    public required decimal MssLevel { get; init; }
    public decimal? TargetContext { get; init; }
    public HashSet<string> SeenCandidates { get; } = new();
}

/// <summary>Stage 3: the exact order block, FVG and their overlap (real prices).</summary>
public sealed class Zone
{
    public required decimal Low { get; init; }
    public required decimal High { get; init; }
    public required decimal ObLow { get; init; }
    public required decimal ObHigh { get; init; }
    public required decimal FvgLow { get; init; }
    public required decimal FvgHigh { get; init; }
    public required DateTime FormedAt { get; init; }
    public required DateTime ObTime { get; init; }
}

/// <summary>Stage 4: a rejection candle closed inside the zone; its extreme must break within a few candles.</summary>
public sealed class ArmedTrigger
{
    public required decimal Level { get; init; }
    public required TfBar ConfirmBar { get; init; }
    public required string Pattern { get; init; }
    public int CandlesSeen { get; set; }
}

/// <summary>Everything the tracker needs once the trigger fired.</summary>
public sealed record TrinetraTrade(
    int SetupId, bool Bullish, DateTime TriggeredAt, decimal EntrySpot, decimal StopSpot, decimal RiskPoints,
    decimal Target1Spot, decimal Target2Spot, Zone Zone, decimal TriggerLevel, decimal? TargetContext, string Summary);

/// <summary>What one closed 5M candle caused, besides the engine's own state changes.</summary>
public readonly record struct TrinetraCandleResult(bool NewSession, int SessionIndex, TrinetraTrade? Trade);
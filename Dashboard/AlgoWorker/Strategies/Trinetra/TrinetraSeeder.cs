using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>
/// Rebuilds the TRINETRA state at startup (and once every new trading day): ~20 trading days of 5-minute candles plus today's completed
/// candles are replayed through the engine in "seeding" mode. The 15M and 1H candles, the levels, the multi-day setups and the zones are
/// all derived from that one stream, so a restart needs no extra database state. This is separate from the shared 5-min seeder (which keeps
/// only 2 days for the other strategies) and does not touch it.
/// </summary>
public sealed class TrinetraSeeder
{
    private const int ChunkDays = 14;   // calendar days per historical request, kept small to stay inside the API's range limits

    private readonly UpstoxRestClient _rest;
    private readonly TrinetraEngine _engine;
    private readonly TrinetraOptions _o;
    private readonly IndexProfile _profile;
    private readonly ILogger<TrinetraSeeder> _log;

    public TrinetraSeeder(UpstoxRestClient rest, TrinetraEngine engine, IOptions<TrinetraOptions> options, IndexProfile profile, ILogger<TrinetraSeeder> log)
    {
        _rest = rest; _engine = engine; _o = options.Value; _profile = profile; _log = log;
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        var tradingDays = Math.Max(5, _o.SeedLookbackTradingDays);
        var today = AlgoData.Models.MarketTime.Today;
        _log.LogInformation("[SEED] Starting: {Days} trading days of 5M history for {Index} + today's completed candles.", tradingDays, _profile.Name);

        _engine.Reset();
        _engine.IsSeeding = true;
        try
        {
            var history = new List<Candle>();
            var to = today.AddDays(-1);
            var from = to.AddDays(-(tradingDays * 7 / 5 + 10));
            for (var start = from; start <= to; start = start.AddDays(ChunkDays))
            {
                var end = start.AddDays(ChunkDays - 1) > to ? to : start.AddDays(ChunkDays - 1);
                try
                {
                    var part = await _rest.GetHistoricalCandles5MinAsync(_profile.UnderlyingKey, start, end, ct);
                    _log.LogInformation("[SEED] {From:dd-MMM-yyyy} .. {To:dd-MMM-yyyy}: {Count} candles.", start, end, part.Count);
                    history.AddRange(part);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
                {
                    _log.LogError(ex, "[SEED] Could not fetch {From:dd-MMM-yyyy} .. {To:dd-MMM-yyyy}; continuing with what was loaded.", start, end);
                }
            }

            var keepDays = history.Select(c => AlgoData.Models.MarketTime.DateOf(c.OpenTime)).Distinct().OrderByDescending(d => d).Take(tradingDays).ToHashSet();
            var ordered = history.Where(c => keepDays.Contains(AlgoData.Models.MarketTime.DateOf(c.OpenTime)))
                .GroupBy(c => c.OpenTime).Select(g => g.First()).OrderBy(c => c.OpenTime).ToList();
            _log.LogInformation("[SEED] History kept: {Candles} candles over {Days} trading days ({First:dd-MMM-yyyy} .. {Last:dd-MMM-yyyy}).",
                ordered.Count, keepDays.Count, keepDays.Count == 0 ? default : keepDays.Min(), keepDays.Count == 0 ? default : keepDays.Max());

            List<Candle> todays;
            try
            {
                todays = (await _rest.GetIntraday5MinCandlesAsync(_profile.UnderlyingKey, ct))
                    .Where(c => c.OpenTime.AddMinutes(5) <= DateTimeOffset.UtcNow).OrderBy(c => c.OpenTime).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
            {
                _log.LogWarning(ex, "[SEED] Could not fetch today's candles (normal right at market open); continuing with history only.");
                todays = new List<Candle>();
            }
            _log.LogInformation("[SEED] Today's completed candles: {Count}.", todays.Count);

            foreach (var c in ordered.Concat(todays)) _engine.OnCandleClosed(c);
        }
        finally
        {
            _engine.EndSeeding();
        }
    }
}
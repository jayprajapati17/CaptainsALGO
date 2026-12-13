using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Shatkon;

/// <summary>
/// Rebuilds the SHATKON state at startup (and once per new trading day): the last few trading days of 5-min candles plus today's completed
/// candles are replayed through the engine in "seeding" mode. That warms EMA 9, gives yesterday's High / Low / Close for today's pivots and
/// rebuilds today's pending setups, with no trade. Separate from the shared 2-day seeder, which is not touched.
/// </summary>
public sealed class ShatkonSeeder
{
    private readonly UpstoxRestClient _rest;
    private readonly ShatkonEngine _engine;
    private readonly ShatkonOptions _o;
    private readonly IndexProfile _profile;
    private readonly ILogger<ShatkonSeeder> _log;

    public ShatkonSeeder(UpstoxRestClient rest, ShatkonEngine engine, IOptions<ShatkonOptions> options, IndexProfile profile, ILogger<ShatkonSeeder> log)
    {
        _rest = rest; _engine = engine; _o = options.Value; _profile = profile; _log = log;
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        var tradingDays = Math.Max(2, _o.SeedLookbackTradingDays);
        var today = AlgoData.Models.MarketTime.Today;
        _log.LogInformation("[SEED] Starting: {Days} trading days of 5M history for {Index} + today's completed candles.", tradingDays, _profile.Name);

        _engine.Reset();
        _engine.IsSeeding = true;
        try
        {
            var to = today.AddDays(-1);
            var from = to.AddDays(-(tradingDays * 7 / 5 + 8));
            var history = new List<Candle>();
            try { history = await _rest.GetHistoricalCandles5MinAsync(_profile.UnderlyingKey, from, to, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedTokenException)
            {
                _log.LogError(ex, "[SEED] Could not fetch {From:dd-MMM-yyyy} .. {To:dd-MMM-yyyy}; continuing without history (pivots need yesterday's candles).", from, to);
            }

            var keepDays = history.Select(c => AlgoData.Models.MarketTime.DateOf(c.OpenTime)).Distinct().OrderByDescending(d => d).Take(tradingDays).ToHashSet();
            var ordered = history.Where(c => keepDays.Contains(AlgoData.Models.MarketTime.DateOf(c.OpenTime)))
                .GroupBy(c => c.OpenTime).Select(g => g.First()).OrderBy(c => c.OpenTime).ToList();
            _log.LogInformation("[SEED] History kept: {Candles} candles over {Days} trading days ({First:dd-MMM-yyyy} .. {Last:dd-MMM-yyyy}). Yesterday's close is the last 5M candle's close of the previous trading day.",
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

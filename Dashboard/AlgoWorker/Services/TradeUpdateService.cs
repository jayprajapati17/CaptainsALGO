using AlgoData.Models;
using AlgoWorker.Configuration;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Services;

/// <summary>
/// While a trade is open and the market is open, sends its running update to Telegram on a fixed interval
/// (Settings: TradeUpdateIntervalMinutes, default 2) -- independent of candle events, for every strategy.
/// Outside market hours nothing is sent (an option carried overnight does not produce an update every few minutes).
/// </summary>
public sealed class TradeUpdateService : BackgroundService
{
    private static readonly TimeOnly MarketOpen = new(9, 15);
    private static readonly TimeOnly MarketClose = new(15, 30);

    private readonly IReadOnlyList<IStrategy> _strategies;
    private readonly GlobalOptions _options;
    private readonly ILogger<TradeUpdateService> _logger;

    public TradeUpdateService(IEnumerable<IStrategy> strategies, IOptions<GlobalOptions> options, ILogger<TradeUpdateService> logger)
    {
        _strategies = strategies.ToList();
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }

            if (!IsMarketHours(MarketTime.Now)) continue;

            foreach (var strategy in _strategies)
            {
                var s = strategy;
                await Safe(() => s.SendDueUpdatesAsync(stoppingToken), s.Name);
            }
        }
    }

    private static bool IsMarketHours(DateTimeOffset nowIst)
    {
        if (nowIst.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var t = TimeOnly.FromDateTime(nowIst.DateTime);
        return t >= MarketOpen && t <= MarketClose;
    }

    private async Task Safe(Func<Task> action, string name)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "Trade update for {Strategy} failed.", name); }
    }
}

using AlgoData.Models;
using AlgoWorker.Configuration;
using AlgoWorker.EmaCross;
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

    private readonly VirtualPositionTracker _ema;
    private readonly BreakoutPositionTracker _breakout;
    private readonly MacdPositionTracker _macd;
    private readonly ReversalPositionTracker _sweep;
    private readonly EmaCrossService _emaCross;
    private readonly StrategyOptions _options;
    private readonly ILogger<TradeUpdateService> _logger;

    public TradeUpdateService(VirtualPositionTracker ema, BreakoutPositionTracker breakout, MacdPositionTracker macd, ReversalPositionTracker sweep,
        EmaCrossService emaCross, IOptions<StrategyOptions> options, ILogger<TradeUpdateService> logger)
    {
        _ema = ema; _breakout = breakout; _macd = macd; _sweep = sweep; _emaCross = emaCross;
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

            var interval = TimeSpan.FromMinutes(Math.Max(1, _options.TradeUpdateIntervalMinutes));
            await Safe(() => _ema.SendDueUpdatesAsync(stoppingToken), "EMA 21/50");
            await Safe(() => _breakout.SendDueUpdatesAsync(stoppingToken), "ORB");
            await Safe(() => _macd.SendDueUpdatesAsync(stoppingToken), "MACD");
            await Safe(() => _sweep.SendDueUpdatesAsync(stoppingToken), "Liquidity sweep");
            await Safe(() => _emaCross.SendDueUpdatesAsync(interval, stoppingToken), "EMA 9/21");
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

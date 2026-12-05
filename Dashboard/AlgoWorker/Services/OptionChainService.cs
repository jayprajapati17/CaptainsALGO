using System.Collections.Concurrent;
using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Services;

/// <summary>One side (CE or PE) of one strike on the live option chain page.</summary>
public sealed record OptionChainSideDto(decimal Ltp, double? Delta, double Oi, long Volume);

public sealed record OptionChainRowDto(int Strike, OptionChainSideDto Ce, OptionChainSideDto Pe);

/// <summary>The whole chain pushed to the Dashboard once a second as "OptionChainChanged". Status: LIVE, WAITING (no spot / feed yet) or CLOSED.</summary>
public sealed record OptionChainDto(
    string Status, string Underlying, decimal Spot, string? Expiry, int Atm, int Step, DateTimeOffset Time, IReadOnlyList<OptionChainRowDto> Rows);

/// <summary>
/// Live option chain for the Live page: keeps the contracts of ATM +/- N strikes (nearest expiry) subscribed on the shared Upstox
/// feed, remembers the latest LTP / OI / volume / delta of each, and pushes one snapshot per second. When spot moves to a new ATM
/// the window shifts: new contracts are subscribed, old ones released (a contract an open position still holds stays subscribed).
/// </summary>
public sealed class OptionChainService : BackgroundService
{
    private sealed record Quote(decimal Ltp, double? Delta, double Oi, long Volume);
    private sealed record Slot(int Strike, string CeKey, string PeKey);

    private readonly UpstoxWebSocketClient _feed;
    private readonly UpstoxRestClient _rest;
    private readonly ExpiryProvider _expiries;
    private readonly MarketHoursService _marketHours;
    private readonly IHubContext<PositionHub> _hub;
    private readonly IOptions<GlobalOptions> _global;
    private readonly IOptions<UpstoxOptions> _upstox;
    private readonly ILogger<OptionChainService> _logger;

    private readonly ConcurrentDictionary<string, Quote> _quotes = new();
    private volatile bool _spotSeen;
    private decimal _spot;

    private List<OptionContract> _contracts = new();
    private DateOnly _contractsDay;
    private List<Slot> _slots = new();
    private DateOnly? _expiry;
    private int _atm;
    private int _eachSide;
    private string _lastPublishedStatus = "";

    private OptionChainDto? _latest;

    public OptionChainService(
        UpstoxWebSocketClient feed, UpstoxRestClient rest, ExpiryProvider expiries, MarketHoursService marketHours,
        IHubContext<PositionHub> hub, IOptions<GlobalOptions> global, IOptions<UpstoxOptions> upstox, ILogger<OptionChainService> logger)
    {
        _feed = feed;
        _rest = rest;
        _expiries = expiries;
        _marketHours = marketHours;
        _hub = hub;
        _global = global;
        _upstox = upstox;
        _logger = logger;
        _feed.TickReceived += OnTick;
    }

    /// <summary>The latest snapshot (for GET /api/option-chain and the first paint of the page), or null before the first one.</summary>
    public OptionChainDto? Latest => _latest;

    private void OnTick(MarketTick tick)
    {
        if (tick.InstrumentKey == _upstox.Value.NiftyInstrumentKey)
        {
            _spot = tick.LastTradedPrice;
            _spotSeen = true;
            return;
        }

        // Only contracts of the current window are tracked; the feed delivers ticks for open-position contracts too.
        if (!_quotes.TryGetValue(tick.InstrumentKey, out var old)) return;
        _quotes[tick.InstrumentKey] = new Quote(
            tick.LastTradedPrice,
            tick.Delta ?? old.Delta,
            tick.OpenInterest > 0 ? tick.OpenInterest : old.Oi,
            tick.TotalVolume > 0 ? tick.TotalVolume : old.Volume);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TickOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (UnauthorizedTokenException)
            {
                // The Worker loop already warns about the token; just wait for a new one.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Option chain update failed; will retry next second.");
            }
        }
    }

    private async Task TickOnceAsync(CancellationToken ct)
    {
        var g = _global.Value;
        if (!g.OptionChainEnabled) return;

        var inSession = _marketHours.IsWithinConfiguredWindow(DateTimeOffset.UtcNow);
        var step = Math.Max(1, g.StrikeStepPoints);
        var spotKey = _upstox.Value.NiftyInstrumentKey;

        if (!inSession || !_feed.IsConnected || !_spotSeen || _spot <= 0)
        {
            var status = inSession ? "WAITING" : "CLOSED";
            if (status == _lastPublishedStatus) return;   // nothing new to say; the page keeps the last numbers
            await PublishAsync(Build(status, step), ct);
            return;
        }

        var atm = (int)(Math.Round(_spot / step, MidpointRounding.AwayFromZero) * step);
        var eachSide = Math.Clamp(g.OptionChainStrikesEachSide, 1, 10);
        if (atm != _atm || eachSide != _eachSide || _expiry is null || _contractsDay != AlgoData.Models.MarketTime.Today)
            await ShiftWindowAsync(spotKey, atm, step, eachSide, ct);

        await PublishAsync(Build("LIVE", step), ct);
    }

    private async Task ShiftWindowAsync(string spotKey, int atm, int step, int eachSide, CancellationToken ct)
    {
        var today = AlgoData.Models.MarketTime.Today;
        if (_contractsDay != today || _contracts.Count == 0)
        {
            _contracts = await _rest.GetOptionContractsAsync(spotKey, ct);
            _contractsDay = today;
        }

        var expiry = await _expiries.ResolveCurrentAsync(spotKey, today, ct);
        var ofExpiry = _contracts.Where(c => c.Expiry == expiry).ToList();

        var slots = new List<Slot>();
        for (var i = -eachSide; i <= eachSide; i++)
        {
            var strike = atm + i * step;
            var ce = ofExpiry.FirstOrDefault(c => c.Strike == strike && c.Type == OptionType.Call);
            var pe = ofExpiry.FirstOrDefault(c => c.Strike == strike && c.Type == OptionType.Put);
            if (ce is null || pe is null) continue;   // strike not listed
            slots.Add(new Slot(strike, ce.InstrumentKey, pe.InstrumentKey));
        }

        var newKeys = slots.SelectMany(s => new[] { s.CeKey, s.PeKey }).ToHashSet();
        var oldKeys = _slots.SelectMany(s => new[] { s.CeKey, s.PeKey }).ToHashSet();

        foreach (var k in newKeys) _quotes.TryAdd(k, new Quote(0, null, 0, 0));
        await _feed.PinAsync(newKeys.Except(oldKeys).ToArray(), ct);

        var dropped = oldKeys.Except(newKeys).ToArray();
        await _feed.UnpinAsync(dropped, ct);
        foreach (var k in dropped) _quotes.TryRemove(k, out _);

        _slots = slots;
        _expiry = expiry;
        _atm = atm;
        _eachSide = eachSide;
        _logger.LogInformation("Option chain window: ATM {Atm}, expiry {Expiry}, {Rows} strikes ({New} new contract(s) subscribed, {Dropped} released).",
            atm, expiry, slots.Count, newKeys.Except(oldKeys).Count(), dropped.Length);
    }

    private OptionChainDto Build(string status, int step)
    {
        var rows = _slots.Select(s => new OptionChainRowDto(s.Strike, Side(s.CeKey), Side(s.PeKey))).ToList();
        return new OptionChainDto(status, "NIFTY 50", _spot, _expiry?.ToString("yyyy-MM-dd"), _atm, step, DateTimeOffset.UtcNow, rows);
    }

    private OptionChainSideDto Side(string key)
    {
        var q = _quotes.GetValueOrDefault(key) ?? new Quote(0, null, 0, 0);
        return new OptionChainSideDto(q.Ltp, q.Delta, q.Oi, q.Volume);
    }

    private async Task PublishAsync(OptionChainDto dto, CancellationToken ct)
    {
        _latest = dto;
        _lastPublishedStatus = dto.Status;
        try
        {
            await _hub.Clients.All.SendAsync("OptionChainChanged", dto, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to broadcast OptionChainChanged.");
        }
    }

    public override void Dispose()
    {
        _feed.TickReceived -= OnTick;
        base.Dispose();
    }
}

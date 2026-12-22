using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Dashboard.Models;
using AlgoData.Data;
using AlgoData.Models;
using Dashboard.Auth;

namespace Dashboard.Controllers;

/// <summary>
/// Live Dashboard (Task 8). Initial load: server-side GET /api/positions/open from the Worker
/// + today's CPR straight from the shared DB. After that, the browser's SignalR client
/// (wwwroot/js/live.js) takes over for real-time updates. "Exit" clicks come here first
/// (same-origin, so no CORS) and are forwarded to the Worker's Command API.
/// </summary>
[Microsoft.AspNetCore.Authorization.Authorize(Policy = Dashboard.Auth.Permissions.ViewOwn)]
public sealed class LiveController : Controller
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkerEndpoints _workerEndpoints;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly NiftyBotDbContext _db;
    private readonly ILogger<LiveController> _logger;
    private readonly IConfiguration _config;
    private readonly Dashboard.Services.WorkerControl _workerControl;
    private readonly AuditService _audit;

    public LiveController(Dashboard.Services.WorkerControl workerControl, AuditService audit, IConfiguration config,
        WorkerEndpoints workerEndpoints,
        IHttpClientFactory httpClientFactory,
        NiftyBotDbContext db,
        ILogger<LiveController> logger)
    {
        _workerEndpoints = workerEndpoints;
        _httpClientFactory = httpClientFactory;
        _db = db;
        _logger = logger;
        _config = config;
        _workerControl = workerControl;
        _audit = audit;
    }

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var vm = new LiveIndexViewModel { PositionsHubUrl = _workerEndpoints.PositionsHubUrl };

        try
        {
            vm.Positions = await FetchOpenPositionsAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load open positions from the Worker Service at {Url}.", _workerEndpoints.BaseUrl);
            vm.WorkerError = $"Worker Service ({_workerEndpoints.BaseUrl}) is unreachable -- open positions could not be loaded. Is the Worker running?";
        }

        vm.NiftyCpr = await LoadCprAsync("Nifty 50", "nifty", AlgoData.Models.Underlyings.Nifty50, ct);
        vm.BankNiftyCard = await LoadCprAsync("Bank Nifty", "banknifty", AlgoData.Models.Underlyings.BankNifty, ct, noPcr: true);
        vm.TargetPoints = await LoadStrategyNumberAsync("TrailingTargetPoints", 30, ct);
        vm.InitialRiskPoints = await LoadStrategyNumberAsync("TrailingInitialRiskPoints", 15, ct);
        vm.BankNiftyTargetPoints = await LoadStrategyNumberAsync("TrailingTargetPoints", 50, ct, "Brahmastra");
        vm.BankNiftyInitialRiskPoints = await LoadStrategyNumberAsync("TrailingInitialRiskPoints", 40, ct, "Brahmastra");
        return View(vm);
    }

    /// <summary>JSON snapshot of open positions -- used by live.js to resync after a SignalR reconnect or a close.</summary>
    [HttpGet]
    public async Task<IActionResult> Open(CancellationToken ct)
    {
        try
        {
            return Json(await FetchOpenPositionsAsync(ct), JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Open-positions resync failed.");
            return StatusCode(502, new { message = "Worker Service unreachable." });
        }
    }

    /// <summary>Worker service state for the control buttons (Owner / Admin).</summary>
    [HttpGet, Microsoft.AspNetCore.Authorization.Authorize(Policy = Permissions.WorkerControl)]
    public async Task<IActionResult> WorkerStatus(CancellationToken ct) => Json(await _workerControl.GetStateAsync(ct), JsonOptions);

    /// <summary>Start, stop or restart the Worker's Windows service. Needs the X-CT-Action header, which a cross-site form cannot send.</summary>
    [HttpPost, Microsoft.AspNetCore.Authorization.Authorize(Policy = Permissions.WorkerControl)]
    public async Task<IActionResult> WorkerAction(string? op, CancellationToken ct)
    {
        // The parameter must not be called "action": that name is a reserved MVC route value (it would always bind to "WorkerAction").
        if (Request.Headers["X-CT-Action"] != "1") return BadRequest(new { ok = false, message = "Bad request." });
        var action = (op ?? "").ToLowerInvariant();
        var problem = await _workerControl.RequestAsync(action, ct);
        if (problem is not null) return Conflict(new { ok = false, message = problem });
        await _audit.WriteAsync("Worker." + char.ToUpperInvariant(action[0]) + action[1..], $"Worker service {action} requested", User.UserId(), User.Email(), ct);
        return Json(new { ok = true });
    }

    /// <summary>A short-lived signed pass for the browser's SignalR connection, so the Worker pushes only this person's trades. Empty when no service key is set.</summary>
    [HttpGet]
    public IActionResult HubTicket()
    {
        var key = _config["NiftyBot:ServiceKey"];
        if (string.IsNullOrWhiteSpace(key) || User.UserId() is not { } uid) return Content("", "text/plain");
        Response.Headers.CacheControl = "no-store";
        return Content(AlgoData.Models.HubTicket.Create(key, uid, User.RoleName() == Roles.Owner, TimeSpan.FromMinutes(10)), "text/plain");
    }

    /// <summary>Option chain tab: the Worker's latest snapshot (first paint, and after hours when nothing is pushed). 204 = none yet.</summary>
    [HttpGet]
    public async Task<IActionResult> OptionChain(CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("WorkerApi");
            using var response = await client.GetAsync("/api/option-chain", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return NoContent();
            response.EnsureSuccessStatusCode();
            return Content(await response.Content.ReadAsStringAsync(ct), "application/json");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Option chain fetch failed.");
            return StatusCode(502, new { message = "Worker Service unreachable." });
        }
    }

    /// <summary>"Exit" button: forwards to the Worker's POST /api/positions/{id}/close.</summary>
    [HttpPost, Microsoft.AspNetCore.Authorization.Authorize(Policy = Dashboard.Auth.Permissions.TradeExit)]
    public async Task<IActionResult> Close(int id, CancellationToken ct)
    {
        try
        {
            // Whose trade is it? A user may close only their own copy; the strategy's master position is the Owner's.
            var row = await _db.Positions.AsNoTracking().Where(p => p.Id == id && p.Status == PositionStatus.Open)
                .Select(p => new { p.UserId }).FirstOrDefaultAsync(ct);
            if (row is null) return NotFound(new { closed = false, message = "Position already closed." });
            var me = User.UserId();
            var isMaster = row.UserId is null;
            if (isMaster ? User.RoleName() != Roles.Owner : row.UserId != me)
                return StatusCode(403, new { closed = false, message = "This is not your position." });

            var client = _httpClientFactory.CreateClient("WorkerApi");
            var path = isMaster ? $"/api/positions/{id}/close" : $"/api/user-positions/{id}/close?userId={me}";
            using var response = await client.PostAsync(path, content: null, ct);

            if (response.IsSuccessStatusCode)
                return Json(new { closed = true });

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return NotFound(new { closed = false, message = "Position already closed (or no longer tracked by the Worker)." });

            return StatusCode(502, new { closed = false, message = $"Worker returned {(int)response.StatusCode}." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Close request for position {Id} failed to reach the Worker.", id);
            return StatusCode(502, new { closed = false, message = "Worker Service unreachable -- position NOT closed." });
        }
    }

    /// <summary>A numeric Sudarshan:* value (the premium trailing rule) from the AppSettings table (falls back to the given default).</summary>
    private async Task<double> LoadStrategyNumberAsync(string key, double fallback, CancellationToken ct, string section = "Sudarshan")
    {
        try
        {
            var raw = await _db.AppSettings.AsNoTracking()
                .Where(a => a.Section == section && a.Key == key)
                .Select(a => a.Value)
                .FirstOrDefaultAsync(ct);
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0)
                return v;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read {Key} from AppSettings; using {Fallback}.", key, fallback);
        }
        return fallback;
    }

    private async Task<List<OpenPositionDto>> FetchOpenPositionsAsync(CancellationToken ct)
    {
        // Each person sees only their own open trades (the Owner's are the strategy's master rows). The Worker keeps these rows current.
        var rows = await _db.Positions.AsNoTracking()
            .Where(p => p.Status == PositionStatus.Open)
            .Scoped(User, null)
            .OrderBy(p => p.Id)
            .ToListAsync(ct);
        return rows.Select(p => new OpenPositionDto(
            p.Id, p.Strategy.ToString(), p.Direction, p.Leg?.ToString(), p.TradingSymbol, p.Strike, p.OptionType.ToString(), p.Expiry,
            p.EntryPremium, p.EntryTime, p.LastKnownPremium == 0 ? p.EntryPremium : p.LastKnownPremium,
            p.LivePnlRupees, p.LivePnlPercent, p.Status.ToString(), p.ExitReason,
            p.StopLossPremium ?? 0m, p.StopLossSpot ?? 0m, false, p.Underlying)).ToList();
    }

    /// <summary>
    /// One index's CPR from the DailyCpr table. TODAY: the row for today (morning "TodaysCpr", else the previous evening's "NextDayCpr"),
    /// otherwise the most recent earlier one (flagged IsForToday = false). TOMORROW: the latest "NextDayCpr" for a day after today
    /// (written after the close). Either part is null when there is nothing yet or the DB is unreachable.
    /// </summary>
    private async Task<CprPair> LoadCprAsync(string name, string key, string underlying, CancellationToken ct, bool noPcr = false)
    {
        try
        {
            var today = AlgoData.Models.MarketTime.Today;
            var rows = await _db.DailyCprs.AsNoTracking()
                .Where(c => c.Underlying == underlying && c.ForTradingDay >= today.AddDays(-10))
                .ToListAsync(ct);

            // Label is stored as text in the DB, so pick in memory rather than ordering by it.
            var todayRows = rows.Where(c => c.ForTradingDay == today).ToList();
            var todayRow = todayRows.FirstOrDefault(c => c.Label == CprLabel.TodaysCpr)
                           ?? todayRows.FirstOrDefault()
                           ?? rows.Where(c => c.ForTradingDay < today).OrderByDescending(c => c.ForTradingDay).FirstOrDefault();

            var tomorrowRow = rows.Where(c => c.Label == CprLabel.NextDayCpr && c.ForTradingDay > today)
                .OrderByDescending(c => c.ForTradingDay).FirstOrDefault();

            return new CprPair { Name = name, Key = key, Today = ToStrip(todayRow, today), Tomorrow = ToStrip(tomorrowRow, today), NoPcr = noPcr, Pcr = noPcr ? null : await LoadPcrAsync(underlying, today, ct) };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load {Index} CPR for the Live page.", name);
            return new CprPair { Name = name, Key = key, NoPcr = noPcr };
        }
    }

    /// <summary>
    /// The latest PCR snapshot of the index within the last few days (so the card isn't empty before the open) and the first
    /// snapshot of that same day, which the "change since open" is measured from. Null when nothing is stored or the DB is unreachable.
    /// </summary>
    private async Task<PcrStrip?> LoadPcrAsync(string underlying, DateOnly today, CancellationToken ct)
    {
        try
        {
            var since = AlgoData.Models.MarketTime.StartOfDay(today.AddDays(-5));
            var latest = await _db.PcrSnapshots.AsNoTracking()
                .Where(p => p.Underlying == underlying && p.Time >= since)
                .OrderByDescending(p => p.Time)
                .FirstOrDefaultAsync(ct);
            if (latest is null) return null;

            var day = DateOnly.FromDateTime(latest.Time.ToIst().DateTime);
            var dayStart = AlgoData.Models.MarketTime.StartOfDay(day);
            var first = await _db.PcrSnapshots.AsNoTracking()
                .Where(p => p.Underlying == underlying && p.Time >= dayStart && p.Time < dayStart.AddDays(1))
                .OrderBy(p => p.Time)
                .FirstOrDefaultAsync(ct);

            double? change = first is not null && first.Id != latest.Id && first.WindowPcr is { } f && latest.WindowPcr is { } l ? l - f : null;
            return new PcrStrip
            {
                Time = latest.Time,
                IsToday = day == today,
                Expiry = latest.Expiry,
                WindowPcr = latest.WindowPcr,
                FullPcr = latest.FullPcr,
                Change = change,
                Label = latest.Label,
                Support = latest.SupportStrike,
                Resistance = latest.ResistanceStrike
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the {Underlying} PCR for the Live page.", underlying);
            return null;
        }
    }

    private static CprStrip? ToStrip(DailyCprEntity? row, DateOnly today) => row is null ? null : new CprStrip
    {
        ForTradingDay = row.ForTradingDay,
        IsForToday = row.ForTradingDay == today,
        SourceClose = row.SourceClose,
        Pivot = row.CPRPivot,
        Tc = row.Tc,
        Bc = row.Bc,
        R1 = row.R1,
        S1 = row.S1,
        R2 = row.R2,
        S2 = row.S2,
        WidthPercent = row.WidthPercent,
        Reading = row.Reading,
        BiasNote = row.BiasNote
    };
}
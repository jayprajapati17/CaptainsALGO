using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Dashboard.Models;
using AlgoData.Data;
using Dashboard.Auth;
using AlgoData.Models;

namespace Dashboard.Controllers;

/// <summary>
/// History (Task 10): closed positions straight from the shared DB. Filters (strategy, period),
/// sort and paging all run in SQL; the summary cards are aggregated over the WHOLE filtered
/// set (not just the visible page). Uses LINQ over Positions rather than the vw_ClosedPositions /
/// vw_HistorySummary views, because those views are all-time only and can't honour the filters.
/// </summary>
[Microsoft.AspNetCore.Authorization.Authorize(Policy = Dashboard.Auth.Permissions.ViewOwn)]
public sealed class HistoryController : Controller
{
    private const int PageSize = 10;

    private readonly NiftyBotDbContext _db;
    private readonly ILogger<HistoryController> _logger;

    public HistoryController(NiftyBotDbContext db, ILogger<HistoryController> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<IActionResult> Index(string? strategy, string? index, string? from, string? to, string? sort, string? user = null, int page = 1, string? all = null, CancellationToken ct = default)
    {
        StrategyType? strategyFilter = Enum.TryParse<StrategyType>(strategy, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

        var indexKey = (index ?? "all").ToLowerInvariant();
        if (indexKey is not ("nifty" or "banknifty")) indexKey = "all";
        string? underlyingFilter = indexKey == "nifty" ? Underlyings.Nifty50 : indexKey == "banknifty" ? Underlyings.BankNifty : null;

        DateOnly? fromDate = DateOnly.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : null;
        DateOnly? toDate = DateOnly.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : null;
        if (fromDate is { } ff && toDate is { } tt && ff > tt) (fromDate, toDate) = (toDate, fromDate);

        // Default view = the last 30 days (today included). "ALL" (all=1) = the whole history. A From/To pick = exactly that range.
        var showAll = all == "1";
        var isDefault = !showAll && fromDate is null && toDate is null;
        if (showAll) { fromDate = null; toDate = null; }
        else if (isDefault) fromDate = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToIst().DateTime).AddDays(-29);

        var sortKey = (sort ?? "time").ToLowerInvariant();
        if (sortKey is not ("time" or "pnl_desc" or "pnl_asc")) sortKey = "time";

        var vm = new HistoryViewModel
        {
            StrategyFilter = strategyFilter?.ToString().ToLowerInvariant() ?? "all",
            From = fromDate?.ToString("yyyy-MM-dd") ?? "",
            To = toDate?.ToString("yyyy-MM-dd") ?? "",
            IndexFilter = indexKey,
            Sort = sortKey,
            PageSize = PageSize,
            IsAll = showAll,
            IsDefault = isDefault
        };

        try
        {
            var who = Dashboard.Auth.PositionScope.Who(User, user);
            ViewData["Who"] = who;
            ViewData["WhoOptions"] = await Dashboard.Auth.PositionScope.OptionsAsync(_db, User, ct);
            var q = _db.Positions.AsNoTracking().Where(p => p.Status == PositionStatus.Closed).Scoped(User, who);

            if (strategyFilter is { } s)
                q = q.Where(p => p.Strategy == s);

            q = q.ForUnderlying(underlyingFilter);

            if (fromDate is { } fd)
            {
                var start = AlgoData.Models.MarketTime.StartOfDay(fd);
                q = q.Where(p => p.ExitTime >= start);
            }
            if (toDate is { } td)
            {
                var endExclusive = AlgoData.Models.MarketTime.StartOfDay(td.AddDays(1));
                q = q.Where(p => p.ExitTime < endExclusive);
            }

            // ---- paging ----
            var totalRows = await q.CountAsync(ct);
            vm.TotalRows = totalRows;
            if (totalRows > 0)
                vm.TotalPnl = await q.SumAsync(p => p.FinalPnlRupees ?? 0m, ct);
            vm.TotalPages = Math.Max(1, (int)Math.Ceiling(totalRows / (double)PageSize));
            vm.Page = Math.Clamp(page, 1, vm.TotalPages);

            var ordered = sortKey switch
            {
                "pnl_desc" => q.OrderByDescending(p => p.FinalPnlRupees).ThenByDescending(p => p.ExitTime),
                "pnl_asc" => q.OrderBy(p => p.FinalPnlRupees).ThenByDescending(p => p.ExitTime),
                _ => q.OrderByDescending(p => p.ExitTime)
            };

            vm.Rows = await ordered
                .Skip((vm.Page - 1) * PageSize)
                .Take(PageSize)
                .Select(p => new Models.HistoryRow
                {
                    Id = p.Id,
                    Strategy = p.Strategy,
                    Underlying = p.Underlying,
                    Direction = p.Direction,
                    Leg = p.Leg,
                    TradingSymbol = p.TradingSymbol,
                    OptionType = p.OptionType,
                    EntryPremium = p.EntryPremium,
                    ExitPremium = p.ExitPremium,
                    EntryTime = p.EntryTime,
                    ExitTime = p.ExitTime,
                    ExitReason = p.ExitReason,
                    StopLossPremium = p.StopLossPremium,
                    StopLossSpot = p.StopLossSpot,
                    FinalPnlRupees = p.FinalPnlRupees,
                    FinalPnlPercent = p.FinalPnlPercent
                })
                .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load closed positions for the History page.");
            vm.Error = "Could not load closed positions from the database -- check the connection string / SQL Server.";
        }

        return View(vm);
    }

}
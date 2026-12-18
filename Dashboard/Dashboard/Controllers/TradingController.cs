using AlgoData.Data;
using AlgoData.Models;
using Dashboard.Auth;
using Dashboard.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Dashboard.Controllers;

/// <summary>"My trading": each user's own strategy on/off, lots and daily loss limit for their paper copies of the strategies' trades.</summary>
[Authorize(Policy = Permissions.StrategySelf)]
public sealed class TradingController : Controller
{
    // Strategies a user can copy (the ones the bot runs today; legacy Macd is left out).
    private static readonly StrategyType[] Offered =
    {
        StrategyType.Ema, StrategyType.EmaCrossA, StrategyType.EmaCrossB, StrategyType.Breakout, StrategyType.Reversal,
        StrategyType.MacdRsi, StrategyType.Sweep3Tf, StrategyType.FibPivot
    };

    private readonly NiftyBotDbContext _db;
    private readonly AuditService _audit;
    private readonly IHttpClientFactory _http;
    public TradingController(NiftyBotDbContext db, AuditService audit, IHttpClientFactory http) { _db = db; _audit = audit; _http = http; }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var me = User.UserId() ?? -1;
        var prefs = await _db.UserStrategyPrefs.AsNoTracking().Where(p => p.UserId == me).ToDictionaryAsync(p => p.Strategy, ct);
        var setting0 = await _db.UserTradeSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == me, ct);
        var limit = setting0?.DailyLossLimit;
        var vm = new TradingViewModel
        {
            DailyLossLimit = limit,
            TelegramChatId = setting0?.TelegramChatId,
            MaxLots = TradeLimits.MaxLotsPerTrade,
            IsOwner = User.RoleName() == Roles.Owner,
            Message = TempData["TradingMessage"] as string,
            Error = TempData["TradingError"] as string,
            Rows = Offered.Select(s => new TradingRow
            {
                Strategy = s.ToString(),
                Label = Display.Strategy(s),
                Enabled = !prefs.TryGetValue(s, out var p) || p.Enabled,
                Lots = prefs.TryGetValue(s, out var q) ? q.Lots : 1
            }).ToList()
        };
        return View(vm);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(List<TradingRow> rows, decimal? dailyLossLimit, string? telegramChatId, CancellationToken ct)
    {
        var me = User.UserId();
        if (me is null || User.RoleName() == Roles.Owner) return Forbid();
        if (dailyLossLimit is < 0 or > 100_000_000) { TempData["TradingError"] = "Daily loss limit must be zero or more."; return RedirectToAction(nameof(Index)); }

        var chat = (telegramChatId ?? "").Trim();
        if (chat.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(chat, @"^-?\d{5,15}$"))
        { TempData["TradingError"] = "Telegram chat id must be a number (for example 123456789). Nothing was saved."; return RedirectToAction(nameof(Index)); }

        var existing = await _db.UserStrategyPrefs.Where(p => p.UserId == me).ToListAsync(ct);
        foreach (var r in rows ?? new())
        {
            if (!Enum.TryParse<StrategyType>(r.Strategy, out var s) || !Offered.Contains(s)) continue;
            var lots = Math.Clamp(r.Lots, 0, TradeLimits.MaxLotsPerTrade);
            var row = existing.FirstOrDefault(p => p.Strategy == s);
            if (row is null) _db.UserStrategyPrefs.Add(new UserStrategyPrefEntity { UserId = me.Value, Strategy = s, Enabled = r.Enabled, Lots = lots });
            else { row.Enabled = r.Enabled; row.Lots = lots; }
        }
        var setting = await _db.UserTradeSettings.FirstOrDefaultAsync(s => s.UserId == me, ct);
        var limit = dailyLossLimit is > 0 ? dailyLossLimit : null;
        if (setting is null) _db.UserTradeSettings.Add(new UserTradeSettingEntity { UserId = me.Value, DailyLossLimit = limit, TelegramChatId = chat.Length > 0 ? chat : null });
        else { setting.DailyLossLimit = limit; setting.TelegramChatId = chat.Length > 0 ? chat : null; }
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("Trading.Saved", "Strategy copy settings changed", me, User.Email(), ct);
        TempData["TradingMessage"] = "Saved. New settings apply to the next trade; open trades are not changed.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Sends a test message to the SAVED chat id (through the Worker, which owns the Telegram bot).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TelegramTest(CancellationToken ct)
    {
        var me = User.UserId();
        if (me is null) return Forbid();
        try
        {
            var client = _http.CreateClient("WorkerApi");
            using var res = await client.PostAsync($"api/user-telegram/test?userId={me}", null, ct);
            var body = await res.Content.ReadFromJsonAsync<TestReply>(cancellationToken: ct);
            if (body?.Ok == true) TempData["TradingMessage"] = "Test message sent. Check Telegram.";
            else TempData["TradingError"] = body?.Message ?? "The Worker could not send the message.";
        }
        catch (Exception)
        {
            TempData["TradingError"] = "Could not reach the Worker. Is it running?";
        }
        return RedirectToAction(nameof(Index));
    }

    private sealed record TestReply(bool Ok, string? Message);
}
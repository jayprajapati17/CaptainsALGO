using System.Net;
using AlgoData.Data;
using AlgoData.Models;
using AlgoWorker.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace AlgoWorker.Services.MultiUser;

/// <summary>
/// Telegram messages to individual users: the paper trades copied for them and broker-login reminders.
/// A user gets messages only when they saved a Telegram chat id on "My trading" (the Owner falls back to the main alert chat).
/// Respects the global Alerts switch. Never throws: a failed message must not disturb trading.
/// </summary>
public sealed class UserNotifier
{
    private readonly IDbContextFactory<NiftyBotDbContext> _dbf;
    private readonly ITelegramBotClient _bot;
    private readonly TelegramOptions _opt;
    private readonly ILogger<UserNotifier> _log;

    public UserNotifier(IDbContextFactory<NiftyBotDbContext> dbf, ITelegramBotClient bot, IOptions<TelegramOptions> opt, ILogger<UserNotifier> log)
    { _dbf = dbf; _bot = bot; _opt = opt.Value; _log = log; }

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Rs(decimal v) => v.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------ trade messages
    /// <summary>Copies were just created. Fire-and-forget safe.</summary>
    public async Task OpenedAsync(IReadOnlyList<PositionEntity> rows)
    {
        try
        {
            var chats = await ChatsAsync(rows.Where(r => r.UserId != null).Select(r => r.UserId!.Value).Distinct().ToList());
            foreach (var r in rows)
            {
                if (r.UserId is not { } uid || !chats.TryGetValue(uid, out var chat)) continue;
                var sl = r.StopLossPremium is > 0m ? $"\nStop-loss: ₹{Rs(r.StopLossPremium.Value)}" : "";
                await SendAsync(chat, $"🟢 <b>Paper trade opened</b> · {E(r.Strategy.ToString())}\n<code>{E(r.TradingSymbol)}</code>\nEntry ₹{Rs(r.EntryPremium)} × {r.LotSize}{sl}\n<i>Paper only: no real order placed.</i>");
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "User open alerts failed."); }
    }

    public sealed record Closed(int UserId, string Strategy, string Symbol, decimal Entry, decimal Exit, int Quantity, string Reason);

    public async Task ClosedAsync(IReadOnlyList<Closed> rows)
    {
        try
        {
            var chats = await ChatsAsync(rows.Select(r => r.UserId).Distinct().ToList());
            foreach (var r in rows)
            {
                if (!chats.TryGetValue(r.UserId, out var chat)) continue;
                var pnl = (r.Exit - r.Entry) * r.Quantity;
                await SendAsync(chat, $"{(pnl >= 0 ? "✅" : "🔴")} <b>Paper trade closed</b> · {E(r.Strategy)}\n<code>{E(r.Symbol)}</code>\nEntry ₹{Rs(r.Entry)} → Exit ₹{Rs(r.Exit)} × {r.Quantity}\nP&amp;L: <b>{(pnl >= 0 ? "+" : "−")}₹{Rs(Math.Abs(pnl))}</b>\nReason: {E(r.Reason)}");
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "User close alerts failed."); }
    }

    // ------------------------------------------------------------ generic
    public async Task<(bool Ok, string Message)> TestAsync(int userId)
    {
        var chats = await ChatsAsync(new List<int> { userId });
        if (!chats.TryGetValue(userId, out var chat)) return (false, "No Telegram chat id saved yet.");
        var (ok, err) = await TrySendAsync(chat, "✅ <b>Captain's Trail</b>: Telegram alerts are connected for your account.");
        return ok ? (true, "Test message sent.") : (false, err ?? "Could not send.");
    }

    public async Task SendToUserAsync(int userId, string html)
    {
        var chats = await ChatsAsync(new List<int> { userId });
        if (chats.TryGetValue(userId, out var chat)) await SendAsync(chat, html);
    }

    /// <summary>User id -> chat id for the given users (saved id, or the main chat for an Owner with none).</summary>
    public async Task<Dictionary<int, string>> ChatsAsync(IReadOnlyCollection<int> userIds)
    {
        var map = new Dictionary<int, string>();
        if (userIds.Count == 0) return map;
        await using var db = await _dbf.CreateDbContextAsync();
        var saved = await db.UserTradeSettings.AsNoTracking().Where(s => userIds.Contains(s.UserId) && s.TelegramChatId != null && s.TelegramChatId != "")
            .ToDictionaryAsync(s => s.UserId, s => s.TelegramChatId!);
        foreach (var (k, v) in saved) map[k] = v.Trim();
        var owners = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id) && u.Role == "Owner").Select(u => u.Id).ToListAsync();
        foreach (var o in owners)
            if (!map.ContainsKey(o) && !string.IsNullOrWhiteSpace(_opt.ChatId)) map[o] = _opt.ChatId;
        return map;
    }

    private async Task SendAsync(string chatId, string html) => await TrySendAsync(chatId, html);

    private async Task<(bool Ok, string? Error)> TrySendAsync(string chatId, string html)
    {
        if (!_opt.AlertsEnabled) return (false, "Telegram alerts are switched off in Settings.");
        try
        {
            await _bot.SendTextMessageAsync(chatId: chatId, text: html, parseMode: ParseMode.Html);
            return (true, null);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Telegram message to {Chat} failed: {Msg}", chatId, ex.Message);
            return (false, "Telegram refused the message. Send /start to the bot from that chat first, then check the chat id.");
        }
    }
}
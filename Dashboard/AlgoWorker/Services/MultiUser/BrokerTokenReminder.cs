using AlgoData.Data;
using AlgoData.Models;
using Microsoft.EntityFrameworkCore;

namespace AlgoWorker.Services.MultiUser;

/// <summary>
/// Weekdays at 08:45 and again at 09:05 IST: tells each user on Telegram when their broker login is missing or will not last through
/// the session (Upstox expires 03:30, Zerodha 06:00 every day). Needs only the stored expiry time, never the token itself.
/// Each slot is sent once per day per Worker run.
/// </summary>
public sealed class BrokerTokenReminder : BackgroundService
{
    private static readonly TimeSpan[] Slots = { new(8, 45, 0), new(9, 5, 0) };
    private static readonly TimeSpan SessionEnd = new(15, 45, 0);

    private readonly IDbContextFactory<NiftyBotDbContext> _dbf;
    private readonly UserNotifier _notifier;
    private readonly ILogger<BrokerTokenReminder> _log;
    private readonly HashSet<string> _done = new();

    public BrokerTokenReminder(IDbContextFactory<NiftyBotDbContext> dbf, UserNotifier notifier, ILogger<BrokerTokenReminder> log)
    { _dbf = dbf; _notifier = notifier; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(45), stop);
                await TickAsync();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogError(ex, "Broker token reminder failed."); }
        }
    }

    private async Task TickAsync()
    {
        var now = MarketTime.Now;
        if (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var slot = Slots.Where(s => now.TimeOfDay >= s && now.TimeOfDay < s + TimeSpan.FromMinutes(20)).Cast<TimeSpan?>().LastOrDefault();
        if (slot is null) return;
        var key = $"{now:yyyy-MM-dd}|{slot}";
        if (!_done.Add(key)) return;
        _done.RemoveWhere(k => !k.StartsWith($"{now:yyyy-MM-dd}"));

        await using var db = await _dbf.CreateDbContextAsync();
        var accounts = await (from b in db.BrokerAccounts.AsNoTracking()
                              join u in db.Users.AsNoTracking() on b.UserId equals u.Id
                              where u.IsActive
                              select new { b.UserId, b.BrokerType, b.TokenEnc, b.TokenExpiresAt }).ToListAsync();
        var needUntil = now.Date + SessionEnd;
        var sessionEnd = new DateTimeOffset(needUntil, now.Offset);
        var sent = 0;
        foreach (var a in accounts)
        {
            var missing = string.IsNullOrEmpty(a.TokenEnc);
            var short_ = a.TokenExpiresAt is { } exp && exp < sessionEnd;
            if (!missing && !short_) continue;
            var why = missing ? "is not connected yet" : "has expired or will expire before the market closes";
            await _notifier.SendToUserAsync(a.UserId,
                $"🔑 <b>{System.Net.WebUtility.HtmlEncode(a.BrokerType)} login needed</b>\nYour {System.Net.WebUtility.HtmlEncode(a.BrokerType)} login {why}. Open the Dashboard → Brokers and press Connect.");
            sent++;
        }
        _log.LogInformation("Broker token reminder ({Slot}): {Count} user(s) reminded.", slot, sent);
    }
}
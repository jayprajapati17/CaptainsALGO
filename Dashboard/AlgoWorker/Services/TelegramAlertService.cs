using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AlgoWorker.Configuration;
using AlgoWorker.Models;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace AlgoWorker.Services;

/// <summary>One carried-forward / restored option position, as shown in the overnight message.</summary>
public sealed record CarriedOption(OptionInstrument Instrument, decimal EntryPremium, decimal LtpPremium, decimal PnlRupees, double PnlPercent);

/// <summary>
/// Every Telegram alert, built in one consistent layout:
///   line 1   icon + what happened + strategy
///   numbers  one aligned monospace block (entry, ltp, stop-loss ...)
///   "Why"    one plain sentence
/// Every alert is ALSO written to the dedicated signal log (logs/signals-*.log), whether Telegram alerts are on or off.
/// The Settings page's "AlertsEnabled" switch only stops the messages going to Telegram.
/// Telegram gets TRADE messages only: entry, open-trade update, exit, note on an open trade, carried to next session.
/// Everything else (bot started / restarted, restored, market open/closed, crossover and pullback set-ups, warnings,
/// signal not traded) is written to the signal log only, so restarts never spam the chat.
/// </summary>
public sealed class TelegramAlertService
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

    private readonly ITelegramBotClient _bot;
    private readonly TelegramOptions _options;
    private readonly ILogger<TelegramAlertService> _logger;
    private readonly ILogger _signalLog;

    public TelegramAlertService(ITelegramBotClient bot, IOptions<TelegramOptions> options, ILogger<TelegramAlertService> logger, ILoggerFactory loggerFactory)
    {
        _bot = bot;
        _options = options.Value;
        _logger = logger;
        _signalLog = loggerFactory.CreateLogger("Signals");   // routed to its own file by LoggingSetup
    }

    // ------------------------------------------------------------------
    // Core sender (HTML parse mode)
    // ------------------------------------------------------------------
    private async Task SendAsync(string text, CancellationToken ct, bool toTelegram = true)
    {
        // 1) the signal log always gets the message (plain text, one line per alert block)
        _signalLog.LogInformation("{Alert}", ToLogLine(text));

        // 2) only trade messages go to Telegram (see LogOnly below); the rest stay in the log
        if (!toTelegram) return;

        // 3) the Settings switch: alerts off = nothing goes to Telegram
        if (!_options.AlertsEnabled) return;

        if (string.IsNullOrWhiteSpace(_options.ChatId))
        {
            _logger.LogWarning("Telegram ChatId not configured -- message NOT sent:\n{Text}", text);
            return;
        }

        try
        {
            // Telegram.Bot 19.x method name (see csproj comment for why we're pinned to 19.x).
            await _bot.SendTextMessageAsync(
                chatId: _options.ChatId,
                text: text,
                parseMode: ParseMode.Html,
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Telegram message.");
        }
    }

    /// <summary>Sends one test message to the configured chat and reports the real outcome (used by the Dashboard's Settings page). Sent even when alerts are switched off.</summary>
    public async Task<(bool Ok, string? Error)> SendTestAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ChatId))
            return (false, "ChatId is not configured.");
        try
        {
            await _bot.SendTextMessageAsync(
                chatId: _options.ChatId,
                text: "✅ Test message from Captain's Trail — alerts are working.",
                cancellationToken: ct);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Telegram test message failed.");
            return (false, ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Formatting helpers (InvariantCulture so output never depends on server locale)
    // ------------------------------------------------------------------
    private static string Rs(IFormattable value) => "₹" + value.ToString("N2", Inv);

    private static string Num(IFormattable value, string format) => value.ToString(format, Inv);

    /// <summary>Exchange (IST) wall-clock time.</summary>
    private static string Time(DateTimeOffset dt) => AlgoData.Models.MarketTime.ToIst(dt).ToString("hh:mm tt", Inv);

    private static string DateTimeFull(DateTimeOffset dt) => AlgoData.Models.MarketTime.ToIst(dt).ToString("dd-MMM-yyyy hh:mm tt", Inv);

    private static string Exp(OptionInstrument i) => i.Expiry.ToString("dd-MMM", Inv);

    private static string OptType(OptionInstrument i) => i.Type == OptionType.Call ? "CE" : "PE";

    /// <summary>Telegram HTML only needs &amp; &lt; &gt; escaped; everything else (₹, ·, quotes) is sent as it is.</summary>
    private static string Enc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // "+₹952 (+7.0%)" / "-₹255 (-2.3%)"
    private static string Pnl(decimal rupees, decimal percent)
    {
        var sign = rupees >= 0 ? "+" : "-";
        return $"{sign}₹{Math.Abs(rupees).ToString("N0", Inv)} ({sign}{Math.Abs(percent).ToString("0.0", Inv)}%)";
    }

    private static string PnlEmoji(decimal rupees) => rupees >= 0 ? "🟢" : "🔴";

    /// <summary>"2h 10m", "45m", "1 day 3h".</summary>
    private static string Held(DateTimeOffset openedAt)
    {
        var span = DateTimeOffset.UtcNow - openedAt;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays} day{((int)span.TotalDays == 1 ? "" : "s")} {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{Math.Max(1, (int)span.TotalMinutes)}m";
    }

    /// <summary>An aligned monospace block: label on the left, value on the right.</summary>
    private static string Block(params (string Label, string Value)[] rows)
    {
        var width = rows.Max(r => r.Label.Length) + 2;
        var sb = new StringBuilder("<pre>");
        for (var i = 0; i < rows.Length; i++)
        {
            sb.Append(Enc(rows[i].Label.PadRight(width))).Append(Enc(rows[i].Value));
            if (i < rows.Length - 1) sb.Append('\n');
        }
        return sb.Append("</pre>").ToString();
    }

    /// <summary>Alert text as one plain log line (tags removed, line breaks as " | ").</summary>
    private static string ToLogLine(string html)
    {
        var plain = WebUtility.HtmlDecode(Tags.Replace(html, string.Empty));
        var lines = plain.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0);
        return string.Join(" | ", lines);
    }

    // Short headline + icon for an exit reason (the full reason text follows as the "Why" sentence).
    private static (string Icon, string Headline) ExitHeadline(string reason)
    {
        var r = reason.ToLowerInvariant();
        if (r.Contains("trailing")) return ("📉", "Trailing stop-loss");
        if (r.Contains("stop-loss") || r.Contains("stop loss")) return ("🛑", "Stop-loss");
        if (r.Contains("target")) return ("🎯", "Target");
        if (r.Contains("expir")) return ("⏳", "Expiry");
        if (r.Contains("crossover")) return ("🔁", "Opposite crossover");
        if (r.Contains("cutoff") || r.Contains("market closed")) return ("🕒", "Market close");
        if (r.Contains("manual")) return ("✋", "Closed manually");
        if (r.Contains("roll")) return ("🔄", "Roll to next expiry");
        return ("ℹ️", "Exit");
    }

    // ------------------------------------------------------------------
    // Generic builders: the same layout for every strategy
    // ------------------------------------------------------------------
    private Task SendEntryAsync(string title, bool bullish, string indexName, decimal spot, DateTimeOffset when, OptionInstrument inst,
        decimal entryPremium, int lotSize, (string Label, string Value)[] extraRows, string why, string footer, CancellationToken ct)
    {
        var rows = new List<(string, string)>
        {
            ("Entry price", Rs(entryPremium)),
            ("Qty", $"{lotSize}  (₹{(entryPremium * lotSize).ToString("N0", Inv)})")
        };
        rows.AddRange(extraRows);

        var text =
            $"{(bullish ? "🟢" : "🔴")} <b>BUY {OptType(inst)} · {Enc(title)}</b>\n" +
            $"{indexName} {Num(spot, "N2")} · {Time(when)}\n\n" +
            $"📌 <b>{inst.Strike} {OptType(inst)}</b> · Exp {Exp(inst)}\n" +
            Block(rows.ToArray()) + "\n" +
            $"💡 <i>{Enc(why)}</i>\n\n" +
            $"{footer}";
        return SendAsync(text, ct);
    }

    /// <summary>Open-trade update (sent every few minutes while a trade is open).</summary>
    public Task SendTradeUpdateAsync(string title, OptionInstrument inst, decimal entryPremium, decimal ltp, decimal pnlRupees, decimal pnlPercent,
        DateTimeOffset openedAt, (string Label, string Value)[] extraRows, CancellationToken ct, string indexName = "Nifty")
    {
        var rows = new List<(string, string)> { ("LTP", Rs(ltp)), ("Entry", Rs(entryPremium)) };
        rows.AddRange(extraRows);

        var text =
            $"📊 <b>{inst.Strike} {OptType(inst)} · {Enc(title)}</b>\n" +
            $"{PnlEmoji(pnlRupees)} <b>{Pnl(pnlRupees, pnlPercent)}</b>\n" +
            Block(rows.ToArray()) + "\n" +
            $"<i>Open since {Time(openedAt)} · {Held(openedAt)}</i>";
        return SendAsync(text, ct);
    }

    /// <summary>Closed-trade message: result first, then the numbers, then why.</summary>
    public Task SendTradeExitAsync(string title, OptionInstrument inst, string reason, decimal entryPremium, decimal exitPremium,
        decimal pnlRupees, decimal pnlPercent, DateTimeOffset openedAt, CancellationToken ct, string indexName = "Nifty")
    {
        var win = pnlRupees >= 0;
        var (icon, _) = ExitHeadline(reason);
        var text =
            $"{(win ? "✅" : "🔴")} <b>EXIT · {(win ? "PROFIT" : "LOSS")}  {Pnl(pnlRupees, pnlPercent)}</b>\n" +
            $"<i>{inst.Strike} {OptType(inst)} · {Enc(title)}</i>\n" +
            Block(("Entry", Rs(entryPremium)), ("Exit", Rs(exitPremium)),
                  ("Held", $"{Held(openedAt)}  ({Time(openedAt)} → {Time(DateTimeOffset.UtcNow)})")) + "\n" +
            $"{icon} <b>Why:</b> {Enc(reason)}";
        return SendAsync(text, ct);
    }

    // ------------------------------------------------------------------
    // Crossover / signal-candle alerts (EMA 21/50 and EMA 9/21)
    // ------------------------------------------------------------------
    /// <summary>An EMA crossover has just happened (before the confirmation candle). <paramref name="status"/> says what happens next.</summary>
    public Task SendCrossoverAlertAsync(string title, bool bullish, string crossText, string indexName, decimal high, decimal low, decimal close,
        DateTimeOffset candleTime, string status, CancellationToken ct)
    {
        var text =
            $"{(bullish ? "🔔" : "🔔")} <b>CROSSOVER · {Enc(title)}</b>\n" +
            $"{(bullish ? "🟢 Bullish" : "🔴 Bearish")}: {Enc(crossText)}\n" +
            $"<i>Signal candle {Time(candleTime)}</i>\n" +
            Block(("High", Num(high, "N2")), ("Low", Num(low, "N2")), ("Close", Num(close, "N2"))) + "\n" +
            $"⏳ {Enc(status)}";
        return SendAsync(text, ct, toTelegram: false);
    }

    /// <summary>The next candle did not confirm the crossover: the signal is skipped.</summary>
    public Task SendCrossoverNotConfirmedAsync(string title, bool bullish, decimal nextClose, decimal signalLevel, CancellationToken ct) =>
        SendAsync(
            $"🚫 <b>NOT CONFIRMED · {Enc(title)}</b>\n" +
            $"{(bullish ? "Bullish" : "Bearish")} crossover skipped.\n" +
            Block((bullish ? "Signal high" : "Signal low", Num(signalLevel, "N2")), ("Next close", Num(nextClose, "N2"))) + "\n" +
            $"💡 <i>The next candle had to close {(bullish ? "above" : "below")} {Num(signalLevel, "N2")}. No trade.</i>", ct, toTelegram: false);

    // ------------------------------------------------------------------
    // Previous-candle break entry (EMA 21/50 and EMA 9/21) -- used when the direct confirmation fails
    // ------------------------------------------------------------------
    /// <summary>The candle after the crossover did not confirm it: no entry now, wait for the previous completed candle's high / low to break.</summary>
    public Task SendPullbackStartedAsync(string title, bool bullish, decimal referenceHigh, decimal referenceLow, string reason, CancellationToken ct) =>
        SendAsync(
            $"⏳ <b>PREVIOUS-CANDLE BREAK · {Enc(title)}</b>\n" +
            $"{(bullish ? "🟢 Bullish" : "🔴 Bearish")} crossover not confirmed directly: {Enc(reason)}.\n" +
            Block(("Candle high", Num(referenceHigh, "N2")), ("Candle low", Num(referenceLow, "N2"))) + "\n" +
            $"💡 <i>No entry yet. Entry as soon as price breaks the previous completed candle's {(bullish ? "high" : "low")} (it moves forward with every new candle). " +
            $"Initial stop-loss: that candle's {(bullish ? "low" : "high")}. Dropped if the crossover is invalidated.</i>", ct, toTelegram: false);

    public Task SendPullbackCancelledAsync(string title, bool bullish, string reason, CancellationToken ct) =>
        SendAsync(
            $"🚫 <b>SETUP CANCELLED · {Enc(title)}</b>\n" +
            $"{(bullish ? "Bullish" : "Bearish")} setup dropped: {Enc(reason)}.\n" +
            "💡 <i>No trade.</i>", ct, toTelegram: false);

    // ------------------------------------------------------------------
    // Overnight (carry-forward / restore)
    // ------------------------------------------------------------------
    /// <summary>Open options carried to the next session (or restored after a restart): entry price, LTP and current profit / loss only.</summary>
    public Task SendCarryForwardAsync(string title, IReadOnlyList<CarriedOption> options, bool restored, CancellationToken ct)
    {
        if (options.Count == 0) return Task.CompletedTask;

        var sb = new StringBuilder();
        sb.Append(restored ? "🔄 <b>RESTORED AFTER RESTART" : "🌙 <b>CARRIED TO NEXT SESSION")
          .Append(" · ").Append(Enc(title)).Append("</b>\n");
        foreach (var o in options)
        {
            sb.Append('\n').Append($"📌 <b>{o.Instrument.Strike} {OptType(o.Instrument)}</b> · Exp {Exp(o.Instrument)}\n");
            sb.Append(Block(("Entry", Rs(o.EntryPremium)), ("LTP", Rs(o.LtpPremium)))).Append('\n');
            sb.Append($"{PnlEmoji(o.PnlRupees)} <b>{Pnl(o.PnlRupees, (decimal)o.PnlPercent)}</b>\n");
        }
        // "restored after restart" is log-only; a real overnight carry-forward is a trade message and goes to Telegram
        return SendAsync(sb.ToString().TrimEnd(), ct, toTelegram: !restored);
    }

    /// <summary>A signal that could not be traded: what happened, what the problem is, whether you need to act.</summary>
    public Task SendSignalNotTradedAsync(string title, string whatHappened, string problem, CancellationToken ct) =>
        SendAsync(
            $"⚠️ <b>SIGNAL NOT TRADED · {Enc(title)}</b>\n\n" +
            $"<b>What happened:</b> {Enc(whatHappened)}\n" +
            $"<b>Problem:</b> {Enc(problem)}\n" +
            $"<b>Action:</b> none needed.", ct, toTelegram: false);

    // ------------------------------------------------------------------
    // DHRUVA (EMA 21/50) -- the entry / update alerts of the EMA strategies share SendEmaTrail*Async below
    // ------------------------------------------------------------------
    private const string EmaTitle = "DHRUVA · EMA 21/50";

    /// <summary>EMA-trail rules: entry alert showing the Nifty-level initial stop-loss and the option-EMA trailing plan.</summary>
    public Task SendEmaTrailEntryAlertAsync(string strategyTitle, bool bullish, OptionInstrument instrument, decimal spot, DateTimeOffset when, decimal entryPremium,
        int lotSize, decimal indexStop, int trailPeriod, string why, string footer, CancellationToken ct, string indexName = "Nifty") =>
        SendEntryAsync(strategyTitle, bullish, indexName, spot, when, instrument, entryPremium, lotSize,
            new[]
            {
                ("Index SL", $"{indexName} {(bullish ? "≤" : "≥")} {Num(indexStop, "N2")}"),
                ("Trailing exit", $"option closes below its EMA {trailPeriod}")
            }, why, footer, ct);

    public Task SendEmaTrailUpdateAsync(string strategyTitle, DhruvaPosition position, string indexName = "Nifty", CancellationToken ct = default) =>
        SendTradeUpdateAsync(strategyTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt,
            new[]
            {
                ("Index SL", $"{indexName} {(position.Signal.Direction == SignalDirection.GoldenCross ? "≤" : "≥")} {Num(position.IndexStopLoss, "N2")}"),
                ("Trailing exit", position.TrailingActive ? $"option closes below its EMA {Rs(position.CurrentStopLossPremium)}" : "first option candle pending")
            }, ct, indexName);

    public Task SendExitAlertAsync(DhruvaPosition position, string reason, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeExitAsync(title ?? EmaTitle, position.Instrument, reason, position.EntryPremium, position.LastKnownPremium,
            position.PnlRupees, (decimal)position.PnlPercent, position.OpenedAt, ct, indexName);

    // ------------------------------------------------------------------
    // Generic status / warning
    // ------------------------------------------------------------------
    public Task SendStatusAsync(string message, CancellationToken ct) => SendAsync($"ℹ️ {Enc(message)}", ct, toTelegram: false);

    public Task SendWarningAsync(string message, CancellationToken ct) => SendAsync($"⚠️ {Enc(message)}", ct, toTelegram: false);

    public Task SendBotStartedAsync(CancellationToken ct) =>
        SendAsync("🚀 <b>Bot started</b> · monitoring Nifty\n<i>Don't miss it, the signal is here!</i>", ct, toTelegram: false);

    // ------------------------------------------------------------------
    // Opening Range Breakout (ORB) strategy
    // ------------------------------------------------------------------
    private const string OrbTitle = "VAJRA · ORB";

    public Task SendBreakoutEntryAlertAsync(VajraSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, decimal initialStopLoss, CancellationToken ct, string indexName = "Nifty", string? title = null, string? trailText = null)
    {
        var up = signal.Direction == BreakoutDirection.Up;
        return SendEntryAsync(title ?? OrbTitle, up, indexName, signal.NiftySpotAtConfirmation, signal.ConfirmedAtCandleTime, instrument, entryPremium, lotSize,
            new[] { ("Stop-loss", Rs(initialStopLoss)), ("Trailing", trailText ?? "+3 for every 10 pts (option candle high)") },
            (up ? $"{indexName} broke above the opening range" : $"{indexName} broke below the opening range")
                + (signal.EntryType == "Pullback" ? ", then closed beyond the previous candle's " + (up ? "high." : "low.") : " and the next candle confirmed it."),
            "<i>Intraday only · 📝 Virtual trade</i>", ct);
    }

    public Task SendBreakoutPositionUpdateAsync(VajraPosition position, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeUpdateAsync(title ?? OrbTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt, new[] { ("Stop-loss", Rs(position.CurrentStopLossPremium) + (position.TrailingActive ? "  ▲ trailing" : "")) }, ct, indexName);

    public Task SendBreakoutExitAlertAsync(VajraPosition position, string reason, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeExitAsync(title ?? OrbTitle, position.Instrument, reason, position.EntryPremium, position.LastKnownPremium,
            position.PnlRupees, (decimal)position.PnlPercent, position.OpenedAt, ct, indexName);

    // ------------------------------------------------------------------
    // Liquidity Sweep (CE) strategy (levels are Nifty SPOT levels)
    // ------------------------------------------------------------------
    private const string SweepTitle = "SUDARSHAN · Liquidity sweep CE";

    public Task SendReversalEntryAlertAsync(SudarshanSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, CancellationToken ct, string indexName = "Nifty", string? title = null)
    {
        var plan = signal.HoldWithTrailing
            ? "EMA 9 is above EMA 21: hold with the trailing stop-loss, no fixed target."
            : $"EMA 9 is below EMA 21: hold until {indexName} reaches EMA 21 ({Num(signal.EmaLong, "N2")}); a candle close above it keeps the trade with the trailing stop-loss.";
        return SendEntryAsync(title ?? SweepTitle, true, indexName, signal.EntrySpot, signal.ConfirmedAtCandleTime, instrument, entryPremium, lotSize,
            new[]
            {
                ("Index SL", $"{indexName} ≤ {Num(signal.StopLossSpot, "N2")}"),
                ("EMA 9 / 21", $"{Num(signal.EmaShort, "N2")} / {Num(signal.EmaLong, "N2")}")
            }, "Price swept the previous red candle's low and closed back above it. " + plan, "<i>Intraday only · 📝 Virtual trade</i>", ct);
    }

    public Task SendReversalNoteAsync(SudarshanPosition p, string html, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendAsync($"ℹ️ <b>{Enc(title ?? SweepTitle)}</b>\n{html}", ct);

    public Task SendReversalPositionUpdateAsync(SudarshanPosition p, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeUpdateAsync(title ?? SweepTitle, p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt,
            new[]
            {
                ("Index SL", $"{indexName} ≤ {Num(p.StopLossSpot, "N2")}"),
                ("Trailing SL", p.TrailingActive ? Rs(p.TrailingStopPremium) : "not started"),
                (p.Mode == ReversalHoldMode.Ema21Target ? "Target" : "Target", p.Mode == ReversalHoldMode.Ema21Target ? $"EMA 21 {Num(p.EmaLong, "N2")}" : "none (trailing)")
            }, ct, indexName);

    public Task SendReversalExitAlertAsync(SudarshanPosition p, string reason, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeExitAsync(title ?? SweepTitle, p.Instrument, reason, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt, ct, indexName);

    // ------------------------------------------------------------------
    // EMA 9 + MACD + RSI (TRISHUL / PINAKA)
    // ------------------------------------------------------------------
    private const string MacdRsiTitle = "TRISHUL · EMA9 + MACD + RSI";

    // TRINETRA (3-timeframe liquidity sweep)
    public Task SendTrinetraEntryAlertAsync(string title, bool bullish, string indexName, decimal spot, DateTimeOffset when, OptionInstrument instrument,
        decimal entryPremium, int quantity, string stopLine, string targetLine, string why, CancellationToken ct) =>
        SendEntryAsync(title, bullish, indexName, spot, when, instrument, entryPremium, quantity,
            new[] { ("Index stop", stopLine), ("Targets", targetLine) }, why,
            "<i>Carried overnight · Virtual trade</i>", ct);

    // SHATKON (EMA 9 + Fibonacci pivots)
    public Task SendShatkonEntryAlertAsync(string title, bool bullish, string indexName, decimal spot, DateTimeOffset when, OptionInstrument instrument,
        decimal entryPremium, int quantity, decimal stopLoss, string why, CancellationToken ct) =>
        SendEntryAsync(title, bullish, indexName, spot, when, instrument, entryPremium, quantity,
            new[] { ("Stop-loss", Rs(stopLoss)), ("Trailing", "+3 for every +5 of peak premium"), ("Exit", "option candle closes below its EMA 9, or SL") }, why,
            "<i>Intraday only · 📝 Virtual trade</i>", ct);

    public Task SendMacdRsiEntryAlertAsync(TrishulSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, decimal initialStopLoss, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendEntryAsync(title ?? MacdRsiTitle, signal.Bullish, indexName, signal.Spot, signal.CandleOpenTime.AddMinutes(5), instrument, entryPremium, lotSize,
            new[]
            {
                ("Stop-loss", Rs(initialStopLoss)),
                ("Trailing", "option candle closes above its EMA 9 → its low"),
                ("Exit", signal.Bullish ? "MACD bearish crossover or SL" : "MACD bullish crossover or SL"),
                ("EMA9 / RSI", $"{Num((decimal)signal.Ema, "N2")} / {signal.Rsi:0.0}")
            },
            $"{indexName} closed {(signal.Bullish ? "above" : "below")} EMA 9, RSI {(signal.Bullish ? "above" : "below")} 50 and MACD crossed {(signal.Bullish ? "above" : "below")} its signal line on the same 5-min candle.",
            "<i>Intraday only · No fixed target · 📝 Virtual trade</i>", ct);

    public Task SendMacdRsiUpdateAsync(TrishulPosition p, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeUpdateAsync(title ?? MacdRsiTitle, p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt,
            new[] { ("Stop-loss", Rs(p.CurrentStopLoss) + (p.TrailingActive ? "  ▲ trailing" : "")) }, ct, indexName);

    public Task SendMacdRsiExitAlertAsync(TrishulPosition p, string reason, CancellationToken ct, string indexName = "Nifty", string? title = null) =>
        SendTradeExitAsync(title ?? MacdRsiTitle, p.Instrument, reason, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt, ct, indexName);
}
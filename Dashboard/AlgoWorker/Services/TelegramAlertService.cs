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
    private async Task SendAsync(string text, CancellationToken ct)
    {
        // 1) the signal log always gets the message (plain text, one line per alert block)
        _signalLog.LogInformation("{Alert}", ToLogLine(text));

        // 2) the Settings switch: alerts off = nothing goes to Telegram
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
            ("Lot", $"{lotSize}  (₹{(entryPremium * lotSize).ToString("N0", Inv)})")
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
        return SendAsync(text, ct);
    }

    /// <summary>The next candle did not confirm the crossover: the signal is skipped.</summary>
    public Task SendCrossoverNotConfirmedAsync(string title, bool bullish, decimal nextClose, decimal signalClose, CancellationToken ct) =>
        SendAsync(
            $"🚫 <b>NOT CONFIRMED · {Enc(title)}</b>\n" +
            $"{(bullish ? "Bullish" : "Bearish")} crossover skipped.\n" +
            Block(("Signal close", Num(signalClose, "N2")), ("Next close", Num(nextClose, "N2"))) + "\n" +
            $"💡 <i>The next candle had to close {(bullish ? "above" : "below")} {Num(signalClose, "N2")}. No trade.</i>", ct);

    // ------------------------------------------------------------------
    // Pullback entry (EMA 21/50 and EMA 9/21)
    // ------------------------------------------------------------------
    /// <summary>The candle after the crossover did not confirm it: no entry now, wait for a pullback to the EMA.</summary>
    public Task SendPullbackStartedAsync(string title, bool bullish, string fastName, string slowName, int maxWaitCandles, string reason, CancellationToken ct) =>
        SendAsync(
            $"⏳ <b>PULLBACK MODE · {Enc(title)}</b>\n" +
            $"{(bullish ? "🟢 Bullish" : "🔴 Bearish")} crossover not confirmed: {Enc(reason)}.\n" +
            $"💡 <i>No entry yet. Waiting for price to pull back to {Enc(fastName)} (then {Enc(slowName)}), then for a candle to close {(bullish ? "above" : "below")} the pullback candle. Gives up after {maxWaitCandles} candles.</i>", ct);

    /// <summary>The pullback candle was found: its high / low are now the reference for the entry and the initial stop-loss.</summary>
    public Task SendPullbackCandleAsync(string title, bool bullish, string levelName, decimal high, decimal low, decimal close, DateTimeOffset candleTime, CancellationToken ct) =>
        SendAsync(
            $"📍 <b>PULLBACK CANDLE · {Enc(title)}</b>\n" +
            $"{(bullish ? "🟢" : "🔴")} Pulled back to {Enc(levelName)} · candle {Time(candleTime)}\n" +
            Block(("High", Num(high, "N2")), ("Low", Num(low, "N2")), ("Close", Num(close, "N2"))) + "\n" +
            $"💡 <i>Entry when a candle closes {(bullish ? "above " + Num(high, "N2") : "below " + Num(low, "N2"))}. Initial stop-loss: {(bullish ? "low " + Num(low, "N2") : "high " + Num(high, "N2"))}.</i>", ct);

    public Task SendPullbackCancelledAsync(string title, bool bullish, string reason, CancellationToken ct) =>
        SendAsync(
            $"🚫 <b>PULLBACK CANCELLED · {Enc(title)}</b>\n" +
            $"{(bullish ? "Bullish" : "Bearish")} setup dropped: {Enc(reason)}.\n" +
            "💡 <i>No trade.</i>", ct);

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
        return SendAsync(sb.ToString().TrimEnd(), ct);
    }

    /// <summary>A signal that could not be traded: what happened, what the problem is, whether you need to act.</summary>
    public Task SendSignalNotTradedAsync(string title, string whatHappened, string problem, CancellationToken ct) =>
        SendAsync(
            $"⚠️ <b>SIGNAL NOT TRADED · {Enc(title)}</b>\n\n" +
            $"<b>What happened:</b> {Enc(whatHappened)}\n" +
            $"<b>Problem:</b> {Enc(problem)}\n" +
            $"<b>Action:</b> none needed.", ct);

    // ------------------------------------------------------------------
    // EMA 21/50 strategy
    // (Same message for Current-Week and Next-Week legs; the leg parameter is
    //  kept so existing callers don't break, only its instrument is used.)
    // ------------------------------------------------------------------
    private const string EmaTitle = "EMA 21/50";

    public Task SendEntryAlertAsync(TradeSignal signal, ResolvedLeg leg, decimal entryPremium, int lotSize, decimal initialStopLoss, CancellationToken ct, string indexName = "Nifty")
    {
        var golden = signal.Direction == SignalDirection.GoldenCross;
        var catchUp = signal.IsCatchUp ? $" (crossed earlier, at {DateTimeFull(signal.ConfirmedAtCandleTime)})" : string.Empty;
        var why = (golden ? "EMA 21 crossed above EMA 50" : "EMA 21 crossed below EMA 50") + $", {signal.Confidence} confidence{catchUp}.";
        return SendEntryAsync(EmaTitle, golden, indexName, signal.NiftySpotAtConfirmation, signal.ConfirmedAtCandleTime, leg.Instrument, entryPremium, lotSize,
            new[] { ("Stop-loss", Rs(initialStopLoss)) }, why, $"<i>📝 Virtual trade · ADX {Num(signal.AdxAtConfirmation, "N1")}</i>", ct);
    }

    /// <summary>EMA-trail rules: entry alert showing the Nifty-level initial stop-loss and the option-EMA trailing plan.</summary>
    public Task SendEmaTrailEntryAlertAsync(string strategyTitle, bool bullish, OptionInstrument instrument, decimal spot, DateTimeOffset when, decimal entryPremium,
        int lotSize, decimal indexStop, int trailPeriod, string why, string footer, CancellationToken ct, string indexName = "Nifty") =>
        SendEntryAsync(strategyTitle, bullish, indexName, spot, when, instrument, entryPremium, lotSize,
            new[]
            {
                ("Index SL", $"{indexName} {(bullish ? "≤" : "≥")} {Num(indexStop, "N2")}"),
                ("Trailing SL", $"option EMA {trailPeriod}, not started")
            }, why, footer, ct);

    public Task SendEmaTrailUpdateAsync(string strategyTitle, VirtualPosition position, string indexName = "Nifty", CancellationToken ct = default) =>
        SendTradeUpdateAsync(strategyTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt,
            new[]
            {
                ("Index SL", $"{indexName} {(position.Signal.Direction == SignalDirection.GoldenCross ? "≤" : "≥")} {Num(position.IndexStopLoss, "N2")}"),
                ("Trailing SL", position.TrailingActive ? Rs(position.CurrentStopLossPremium) : "not started")
            }, ct, indexName);

    public Task SendPositionUpdateAsync(VirtualPosition position, CancellationToken ct, string indexName = "Nifty") =>
        SendTradeUpdateAsync(EmaTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt, new[] { ("Stop-loss", Rs(position.CurrentStopLossPremium) + (position.TrailingActive ? "  ▲ trailing" : "")) }, ct, indexName);

    public Task SendExitAlertAsync(VirtualPosition position, string reason, CancellationToken ct, string indexName = "Nifty") =>
        SendTradeExitAsync(EmaTitle, position.Instrument, reason, position.EntryPremium, position.LastKnownPremium,
            position.PnlRupees, (decimal)position.PnlPercent, position.OpenedAt, ct, indexName);

    // ------------------------------------------------------------------
    // Generic status / warning
    // ------------------------------------------------------------------
    public Task SendStatusAsync(string message, CancellationToken ct) => SendAsync($"ℹ️ {Enc(message)}", ct);

    public Task SendWarningAsync(string message, CancellationToken ct) => SendAsync($"⚠️ {Enc(message)}", ct);

    public Task SendBotStartedAsync(CancellationToken ct) =>
        SendAsync("🚀 <b>Bot started</b> · monitoring Nifty\n<i>Don't miss it, the signal is here!</i>", ct);

    // ------------------------------------------------------------------
    // Opening Range Breakout (ORB) strategy
    // ------------------------------------------------------------------
    private const string OrbTitle = "ORB";

    public Task SendBreakoutEntryAlertAsync(BreakoutSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, decimal initialStopLoss, CancellationToken ct)
    {
        var up = signal.Direction == BreakoutDirection.Up;
        return SendEntryAsync(OrbTitle, up, "Nifty", signal.NiftySpotAtConfirmation, signal.ConfirmedAtCandleTime, instrument, entryPremium, lotSize,
            new[] { ("Stop-loss", Rs(initialStopLoss)) },
            up ? "Nifty broke above the opening range." : "Nifty broke below the opening range.", "<i>Intraday only · 📝 Virtual trade</i>", ct);
    }

    public Task SendBreakoutPositionUpdateAsync(BreakoutPosition position, CancellationToken ct) =>
        SendTradeUpdateAsync(OrbTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt, new[] { ("Stop-loss", Rs(position.CurrentStopLossPremium) + (position.TrailingActive ? "  ▲ trailing" : "")) }, ct);

    public Task SendBreakoutExitAlertAsync(BreakoutPosition position, string reason, CancellationToken ct) =>
        SendTradeExitAsync(OrbTitle, position.Instrument, reason, position.EntryPremium, position.LastKnownPremium,
            position.PnlRupees, (decimal)position.PnlPercent, position.OpenedAt, ct);

    // ------------------------------------------------------------------
    // Liquidity Sweep (CE) strategy (levels are Nifty SPOT levels)
    // ------------------------------------------------------------------
    private const string SweepTitle = "Liquidity sweep (CE)";

    public Task SendReversalEntryAlertAsync(ReversalSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, CancellationToken ct, string indexName = "Nifty")
    {
        var plan = signal.HoldWithTrailing
            ? "EMA 9 is above EMA 21: hold with the trailing stop-loss, no fixed target."
            : $"EMA 9 is below EMA 21: hold until {indexName} reaches EMA 21 ({Num(signal.EmaLong, "N2")}); a candle close above it keeps the trade with the trailing stop-loss.";
        return SendEntryAsync(SweepTitle, true, indexName, signal.EntrySpot, signal.ConfirmedAtCandleTime, instrument, entryPremium, lotSize,
            new[]
            {
                ("Index SL", $"{indexName} ≤ {Num(signal.StopLossSpot, "N2")}"),
                ("EMA 9 / 21", $"{Num(signal.EmaShort, "N2")} / {Num(signal.EmaLong, "N2")}")
            }, "Price swept the previous red candle's low and closed back above it. " + plan, "<i>Intraday only · 📝 Virtual trade</i>", ct);
    }

    public Task SendReversalNoteAsync(ReversalPosition p, string html, CancellationToken ct, string indexName = "Nifty") =>
        SendAsync($"ℹ️ <b>{Enc(SweepTitle)}</b>\n{html}", ct);

    public Task SendReversalPositionUpdateAsync(ReversalPosition p, CancellationToken ct, string indexName = "Nifty") =>
        SendTradeUpdateAsync(SweepTitle, p.Instrument, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt,
            new[]
            {
                ("Index SL", $"{indexName} ≤ {Num(p.StopLossSpot, "N2")}"),
                ("Trailing SL", p.TrailingActive ? Rs(p.TrailingStopPremium) : "not started"),
                (p.Mode == ReversalHoldMode.Ema21Target ? "Target" : "Target", p.Mode == ReversalHoldMode.Ema21Target ? $"EMA 21 {Num(p.EmaLong, "N2")}" : "none (trailing)")
            }, ct, indexName);

    public Task SendReversalExitAlertAsync(ReversalPosition p, string reason, CancellationToken ct, string indexName = "Nifty") =>
        SendTradeExitAsync(SweepTitle, p.Instrument, reason, p.EntryPremium, p.LastKnownPremium, p.PnlRupees, (decimal)p.PnlPercent, p.OpenedAt, ct, indexName);

    // ------------------------------------------------------------------
    // 3-Minute MACD strategy
    // ------------------------------------------------------------------
    private const string MacdTitle = "3-min MACD";

    public Task SendMacdEntryAlertAsync(MacdSignal signal, OptionInstrument instrument, decimal entryPremium, int lotSize, decimal initialStopLoss, CancellationToken ct)
    {
        var bullish = signal.Direction == MacdDirection.Bullish;
        return SendEntryAsync(MacdTitle, bullish, "Nifty", signal.NiftySpotAtConfirmation, signal.ConfirmedAtCandleTime, instrument, entryPremium, lotSize,
            new[] { ("Stop-loss", Rs(initialStopLoss)) },
            $"MACD line crossed {(bullish ? "above" : "below")} the signal line (MACD {Num(signal.MacdLine, "F2")}, signal {Num(signal.SignalLine, "F2")}).",
            "<i>Intraday only · 📝 Virtual trade</i>", ct);
    }

    public Task SendMacdPositionUpdateAsync(MacdPosition position, CancellationToken ct) =>
        SendTradeUpdateAsync(MacdTitle, position.Instrument, position.EntryPremium, position.LastKnownPremium, position.PnlRupees, (decimal)position.PnlPercent,
            position.OpenedAt, new[] { ("Stop-loss", Rs(position.CurrentStopLossPremium)) }, ct);

    public Task SendMacdTargetHitAlertAsync(MacdPosition position, CancellationToken ct) =>
        SendAsync(
            $"🎯 <b>TARGET HIT · {Enc(MacdTitle)}</b>\n" +
            $"<i>{position.Instrument.Strike} {OptType(position.Instrument)}</i>\n" +
            Block(("Peak", Rs(position.PeakPremium)), ("Stop-loss now", Rs(position.CurrentStopLossPremium) + "  🔒")) + "\n" +
            "💡 <i>The stop-loss moved up to lock in profit.</i>", ct);

    public Task SendMacdExitAlertAsync(MacdPosition position, string reason, CancellationToken ct) =>
        SendTradeExitAsync(MacdTitle, position.Instrument, reason, position.EntryPremium, position.LastKnownPremium,
            position.PnlRupees, (decimal)position.PnlPercent, position.OpenedAt, ct);
}

using System.Globalization;
using AlgoData.Models;
using Microsoft.AspNetCore.Builder;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace AlgoWorker.Startup;

public static class LoggingSetup
{
    private const string Template = "{IstTime} IST [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";
    private const string SignalTemplate = "{IstTime} IST  {Message:lj}{NewLine}";

    /// <summary>
    /// One log file per service (logs/&lt;name&gt;-yyyyMMdd.log, 30 days kept), plus a dedicated signal log:
    ///   signals        every signal and every update of it: crossovers, entries, running-trade updates, exits, warnings
    ///                  (the exact Telegram messages, written even when Telegram alerts are switched off)
    ///   worker         the Nifty Worker, startup and settings
    ///   ema-21-50 / orb / macd / liquidity-sweep / ema-9-21     one file per strategy
    ///   cpr / pcr      the CPR and PCR publishers
    ///   upstox         REST, WebSocket, login, market status, option contracts
    ///   database       repositories and EF Core
    ///   telegram / trade-updates
    ///   other          everything else (framework warnings, ...)
    /// All timestamps in the files are IST. The console only echoes the EMA 9/21 pipeline as a compact live view.
    /// </summary>
    public static void ConfigureSerilog(this WebApplicationBuilder builder)
    {
        var config = new LoggerConfiguration()
            .ReadFrom.Configuration(builder.Configuration)
            .Enrich.FromLogContext()
            .Enrich.With(new IstTimeEnricher())
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(e => Source(e).StartsWith("AlgoWorker.EmaCross"))
                .WriteTo.Console(outputTemplate: "{IstTime} [EMA9/21] [{Level:u3}] {Message:lj}{NewLine}{Exception}"));

        foreach (var file in Files)
        {
            var key = file;
            config = config.WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(e => Route(Source(e)) == key)
                .WriteTo.File(
                    path: $"logs/{key}-.log",
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 30,
                    shared: true,
                    outputTemplate: key == "signals" ? SignalTemplate : Template));
        }

        Log.Logger = config.CreateLogger();

        builder.Logging.ClearProviders();
        builder.Services.AddSerilog();
    }

    private static readonly string[] Files =
    {
        "signals", "worker", "ema-21-50", "orb", "macd", "liquidity-sweep", "ema-9-21", "cpr", "pcr",
        "upstox", "database", "telegram", "trade-updates", "other"
    };

    private static string Source(LogEvent e) =>
        e.Properties.TryGetValue("SourceContext", out var v) && v is ScalarValue { Value: string s } ? s : string.Empty;

    /// <summary>Which log file a logger (by its SourceContext) writes to.</summary>
    internal static string Route(string source)
    {
        if (source == "Signals") return "signals";
        if (source.StartsWith("AlgoWorker.EmaCross")) return "ema-9-21";
        if (source.StartsWith("AlgoWorker.Startup")) return "worker";
        if (source.StartsWith("Microsoft.EntityFrameworkCore")) return "database";

        var name = source[(source.LastIndexOf('.') + 1)..];
        return name switch
        {
            "Worker" or "Program" => "worker",
            "SignalEngine" or "IndicatorEngine" or "VirtualPositionTracker" or "HistoricalSeederService" or "CandleAggregatorService" => "ema-21-50",
            "BreakoutSignalEngine" or "BreakoutPositionTracker" or "FiveMinHistoricalSeederService" or "FiveMinCandleAggregatorService" => "orb",
            "MacdSignalEngine" or "MacdPositionTracker" or "MacdHistoricalSeederService" or "ThreeMinCandleAggregatorService" => "macd",
            "ReversalSignalEngine" or "ReversalPositionTracker" => "liquidity-sweep",
            "CprAnalysisService" or "CprPublisherService" => "cpr",
            "PcrPublisherService" => "pcr",
            "UpstoxRestClient" or "UpstoxWebSocketClient" or "UpstoxLoginService" or "ProtobufMarketDataDecoder"
                or "MarketHoursService" or "ExpiryProvider" or "OptionInstrumentResolver" or "TokenRepository" => "upstox",
            "PositionRepository" or "SignalLogRepository" or "CprRepository" or "PcrRepository" => "database",
            "TelegramAlertService" => "telegram",
            "TradeUpdateService" => "trade-updates",
            _ => "other"
        };
    }

    /// <summary>Adds the event time in IST as the "IstTime" property, so every file shows exchange time whatever timezone the machine uses.</summary>
    private sealed class IstTimeEnricher : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("IstTime",
                MarketTime.ToIst(logEvent.Timestamp).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)));
    }
}

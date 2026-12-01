using AlgoData.Data;
using AlgoWorker.Configuration;
using AlgoWorker.EmaCross;
using AlgoWorker.Services;
using AlgoWorker.Services.Decoding;
using AlgoWorker.Services.Indicators;
using AlgoWorker.Services.Persistence;
using Microsoft.Extensions.Options;
using Serilog;
using Telegram.Bot;

namespace AlgoWorker.Startup;

/// <summary>Dependency-injection registrations, grouped by what they belong to.</summary>
public static class ServiceRegistration
{
    /// <summary>The options sections (Upstox, Telegram, Strategy, Pcr, EmaCross).</summary>
    public static IServiceCollection AddWorkerOptions(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<UpstoxOptions>(config.GetSection(UpstoxOptions.SectionName));
        services.Configure<TelegramOptions>(config.GetSection(TelegramOptions.SectionName));
        services.Configure<StrategyOptions>(config.GetSection(StrategyOptions.SectionName));
        services.Configure<PcrOptions>(config.GetSection(PcrOptions.SectionName));
        services.Configure<EmaCrossOptions>(config.GetSection(EmaCrossOptions.SectionName));
        return services;
    }

    /// <summary>Everything every pipeline shares: Upstox REST + feed, Telegram, database, repositories, clock, token storage.</summary>
    public static IServiceCollection AddSharedInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient<UpstoxRestClient>();

        services.AddSingleton<ITelegramBotClient>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<TelegramOptions>>().Value;
            if (string.IsNullOrWhiteSpace(opts.BotToken))
                Log.Warning("Telegram BotToken is empty -- alerts will fail to send until configured.");
            return new TelegramBotClient(opts.BotToken);
        });

        services.AddNiftyBotDatabase(config["NiftyBot:ConnectionString"]!);

        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IMarketDataDecoder, ProtobufMarketDataDecoder>();
        services.AddSingleton<UpstoxWebSocketClient>();
        services.AddSingleton<MarketHoursService>();
        services.AddSingleton<TelegramAlertService>();

        services.AddSingleton<IPositionRepository, PositionRepository>();
        services.AddSingleton<ISignalLogRepository, SignalLogRepository>();
        services.AddSingleton<ICprRepository, CprRepository>();
        services.AddSingleton<IPcrRepository, PcrRepository>();
        services.AddSingleton<ITokenRepository, TokenRepository>();
        services.AddHttpClient();   // plain HttpClientFactory for the OAuth token exchange
        return services;
    }

    /// <summary>The Nifty pipelines: EMA 21/50 + ADX, Opening Range Breakout, Liquidity Sweep (CE), 3-min MACD, CPR -- and the Worker that drives them.</summary>
    public static IServiceCollection AddNiftyStrategies(this IServiceCollection services)
    {
        // EMA strategy (candle size comes from the configured EmaCandleMinutes, default 15).
        services.AddSingleton<CandleAggregatorService>(sp =>
            new CandleAggregatorService(TimeSpan.FromMinutes(sp.GetRequiredService<IOptions<StrategyOptions>>().Value.EmaCandleMinutes)));
        services.AddSingleton<IndicatorEngine>();
        services.AddSingleton<SignalEngine>();
        services.AddSingleton<ExpiryResolver>();   // Tuesday-rule fallback
        services.AddSingleton<ExpiryProvider>();   // real expiries from Upstox's contract list
        services.AddSingleton<OptionInstrumentResolver>();
        services.AddSingleton<VirtualPositionTracker>();
        services.AddSingleton<HistoricalSeederService>();

        // Opening Range Breakout + Liquidity Sweep share the 5-min candle stream.
        services.AddSingleton<FiveMinCandleAggregatorService>();
        services.AddSingleton<BreakoutSignalEngine>();
        services.AddSingleton<BreakoutPositionTracker>();
        services.AddSingleton<ReversalSignalEngine>();
        services.AddSingleton<ReversalPositionTracker>();
        services.AddSingleton<FiveMinHistoricalSeederService>();

        // 3-minute MACD(12,26,9) with dynamic step-trailing SL: its own candle stream.
        services.AddSingleton<ThreeMinCandleAggregatorService>();
        services.AddSingleton<MacdEngine>();
        services.AddSingleton<MacdSignalEngine>();
        services.AddSingleton<MacdPositionTracker>();
        services.AddSingleton<MacdHistoricalSeederService>();

        services.AddSingleton<CprAnalysisService>();
        services.AddHostedService<CprPublisherService>();   // today's + tomorrow's CPR for Nifty -> DailyCpr table
        services.AddHostedService<TradeUpdateService>();    // running-trade Telegram updates every TradeUpdateIntervalMinutes
        services.AddHostedService<PcrPublisherService>();   // put/call ratio of Nifty every ~90 s in market hours -> PcrSnapshot table + Live page

        services.AddHostedService<Worker>();
        return services;
    }

    /// <summary>The EMA 9/21 options strategies A (15-min) and B (1-hour), code in /EmaCross; engine in /EmaCross/Core.</summary>
    public static IServiceCollection AddEmaCross(this IServiceCollection services)
    {
        services.AddSingleton<EmaCrossOptionSelector>();
        services.AddSingleton<EmaCrossService>();
        services.AddHostedService(sp => sp.GetRequiredService<EmaCrossService>());
        services.AddSingleton<IMarketFeedConsumer>(sp => sp.GetRequiredService<EmaCrossService>());
        return services;
    }


    /// <summary>
    /// SignalR + CORS: the Dashboard's browser JS connects to the hub from another origin/port.
    /// NiftyBot:DashboardOrigin may hold several origins separated by commas. With NiftyBot:AllowLanOrigins = true
    /// (default) any http origin on localhost or a private LAN address (192.168.x.x, 10.x.x.x, 172.16-31.x.x) is also
    /// allowed, so the Dashboard works from the PC itself AND from a phone/laptop on the same WiFi.
    /// </summary>
    public static IServiceCollection AddDashboardChannel(this IServiceCollection services, IConfiguration config)
    {
        services.AddSignalR();
        services.AddCors(options =>
        {
            options.AddPolicy("DashboardCors", policy =>
            {
                // Browsers never send a trailing slash in the Origin header -- compare without it.
                var allowed = (config["NiftyBot:DashboardOrigin"] ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(o => o.TrimEnd('/'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var allowLan = config.GetValue("NiftyBot:AllowLanOrigins", true);

                if (allowed.Count == 0 && !allowLan)
                    Log.Warning("NiftyBot:DashboardOrigin is not configured and AllowLanOrigins is off -- the Dashboard's browser JS will not be able to connect to the SignalR hub.");

                policy.SetIsOriginAllowed(origin => allowed.Contains(origin.TrimEnd('/')) || (allowLan && IsLocalOrLanOrigin(origin)))
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .AllowCredentials();   // required for SignalR
            });
        });
        return services;
    }

    private static bool IsLocalOrLanOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.IsLoopback) return true;
        if (!System.Net.IPAddress.TryParse(uri.Host, out var ip)) return false;
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }
}
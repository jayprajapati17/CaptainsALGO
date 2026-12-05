using AlgoData.Data;
using AlgoWorker.Configuration;
using AlgoWorker.Strategies.Shared.Ema9x21;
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
    /// <summary>The options sections: Global, the five strategies, Upstox, Telegram, PCR (see <see cref="OptionSections"/>).</summary>
    public static IServiceCollection AddWorkerOptions(this IServiceCollection services, IConfiguration config)
    {
        OptionSections.Register(services, config);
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

    /// <summary>DHRUVA, VAJRA and SUDARSHAN, the shared services they use, CPR / PCR -- and the Worker that drives every strategy.</summary>
    public static IServiceCollection AddNiftyStrategies(this IServiceCollection services)
    {
        // EMA strategy (candle size comes from the configured EmaCandleMinutes, default 15).
        services.AddSingleton<DhruvaCandleAggregator>(sp =>
            new DhruvaCandleAggregator(TimeSpan.FromMinutes(sp.GetRequiredService<IOptions<DhruvaOptions>>().Value.CandleMinutes)));
        services.AddSingleton<DhruvaIndicatorEngine>();
        services.AddSingleton<DhruvaSignalEngine>();
        services.AddSingleton<ExpiryResolver>();   // Tuesday-rule fallback
        services.AddSingleton<ExpiryProvider>();   // real expiries from Upstox's contract list
        services.AddSingleton<OptionInstrumentResolver>();
        services.AddSingleton<DhruvaTracker>();
        services.AddSingleton<DhruvaSeeder>();
        services.AddStrategy<DhruvaStrategy>();

        // Opening Range Breakout + Liquidity Sweep share the 5-min candle stream.
        services.AddSingleton<FiveMinCandleAggregatorService>();
        services.AddSingleton<VajraSignalEngine>();
        services.AddSingleton<VajraTracker>();
        services.AddSingleton<SudarshanSignalEngine>();
        services.AddSingleton<SudarshanTracker>();
        services.AddSingleton<FiveMinHistoricalSeederService>();
        services.AddStrategy<VajraStrategy>();
        services.AddStrategy<SudarshanStrategy>();

        services.AddSingleton<CprAnalysisService>();
        services.AddHostedService<CprPublisherService>();   // today's + tomorrow's CPR for Nifty -> DailyCpr table
        services.AddHostedService<TradeUpdateService>();    // running-trade Telegram updates every TradeUpdateIntervalMinutes
        services.AddHostedService<PcrPublisherService>();   // put/call ratio of Nifty every ~90 s in market hours -> PcrSnapshot table + Live page
        services.AddSingleton<OptionChainService>();
        services.AddHostedService(sp => sp.GetRequiredService<OptionChainService>());   // live Nifty option chain (ATM +/- N strikes) -> Live page, once a second

        services.AddHostedService<Worker>();
        return services;
    }

    /// <summary>PRAJNA (EMA 9/21, 15-min) and MAHAYOG (EMA 9/21, 1-hour): one shared runner under /Strategies/Shared/Ema9x21, each with its own settings.</summary>
    public static IServiceCollection AddEmaCross(this IServiceCollection services)
    {
        services.AddSingleton<Ema9x21OptionSelector>();
        services.AddSingleton<Ema9x21Service>();
        services.AddHostedService(sp => sp.GetRequiredService<Ema9x21Service>());
        services.AddSingleton<IStrategy>(sp => sp.GetRequiredService<Ema9x21Service>());   // PRAJNA + MAHAYOG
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

    /// <summary>Registers a strategy as its own singleton AND as an <see cref="IStrategy"/>, so the Worker, the command API and the restart logic find it.</summary>
    private static IServiceCollection AddStrategy<T>(this IServiceCollection services) where T : class, IStrategy
    {
        services.AddSingleton<T>();
        services.AddSingleton<IStrategy>(sp => sp.GetRequiredService<T>());
        return services;
    }
}
using AlgoData.Data;
using AlgoWorker.Configuration;
using AlgoWorker.Strategies;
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
        services.AddSingleton<WorkerRestarter>();

        services.AddSingleton<PositionRepository>();
        services.AddSingleton<AlgoWorker.Services.MultiUser.UserNotifier>();
        services.AddSingleton<AlgoWorker.Services.MultiUser.UserTradeMirror>();
        services.AddSingleton<IPositionRepository, AlgoWorker.Services.MultiUser.MirroringPositionRepository>();
        services.AddHostedService<AlgoWorker.Services.MultiUser.UserRiskMonitor>();
        services.AddHostedService<AlgoWorker.Services.MultiUser.BrokerTokenReminder>();
        services.AddSingleton<ISignalLogRepository, SignalLogRepository>();
        services.AddSingleton<ICprRepository, CprRepository>();
        services.AddSingleton<IPcrRepository, PcrRepository>();
        services.AddSingleton<ITokenRepository, TokenRepository>();
        services.AddHttpClient();   // plain HttpClientFactory for the OAuth token exchange
        return services;
    }

    /// <summary>
    /// The strategies of both indices (Nifty: DHRUVA, PRAJNA, MAHAYOG, VAJRA, SUDARSHAN, TRISHUL; Bank Nifty: ACHALA, GARUDA, KALKI, GANDIVA, BRAHMASTRA, PINAKA)
    /// built by <see cref="Strategies.StrategyFactory"/>, the shared services they use, CPR / PCR -- and the Worker that drives them all.
    /// </summary>
    public static IServiceCollection AddStrategies(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<ExpiryResolver>();   // Tuesday-rule fallback
        services.AddSingleton<ExpiryProvider>();   // real expiries from Upstox's contract list
        services.AddSingleton<OptionInstrumentResolver>();
        services.AddSingleton<Ema9x21OptionSelector>();
        services.AddSingleton<BankNiftyOptionPicker>();

        services.AddSingleton(sp => StrategyFactory.CreateNifty(sp));
        AddSet(services, sp => sp.GetRequiredService<NiftySet>().Set);
        services.AddSingleton<IStrategy>(sp => TrinetraFactory.Create(sp, sp.GetRequiredService<NiftySet>().Set.Pipeline));   // TRINETRA: Nifty only
        services.AddSingleton<IStrategy>(sp => ShatkonFactory.Create(sp, sp.GetRequiredService<NiftySet>().Set.Pipeline));   // SHATKON: Nifty only

        // Bank Nifty is switched on/off at startup (BankNifty:Enabled, restart needed).
        if (config.GetValue("BankNifty:Enabled", true))
        {
            services.AddSingleton(sp => StrategyFactory.CreateBankNifty(sp));
            AddSet(services, sp => sp.GetRequiredService<BankNiftySet>().Set);
        }

        services.AddSingleton<CprAnalysisService>();
        services.AddHostedService<CprPublisherService>();   // today's + tomorrow's CPR for Nifty -> DailyCpr table
        services.AddHostedService<TradeUpdateService>();    // running-trade Telegram updates every TradeUpdateIntervalMinutes
        services.AddHostedService<PcrPublisherService>();   // put/call ratio of Nifty every ~90 s in market hours -> PcrSnapshot table + Live page
        services.AddSingleton<OptionChainService>();
        services.AddHostedService(sp => sp.GetRequiredService<OptionChainService>());   // live Nifty option chain (ATM +/- N strikes) -> Live page, once a second

        services.AddHostedService<Worker>();
        return services;
    }

    private static void AddSet(IServiceCollection services, Func<IServiceProvider, StrategySet> set)
    {
        services.AddSingleton<IStrategy>(sp => set(sp).Ema2150);
        services.AddSingleton<IStrategy>(sp => set(sp).Ema921);
        services.AddSingleton<IStrategy>(sp => set(sp).Orb);
        services.AddSingleton<IStrategy>(sp => set(sp).Sweep);
        services.AddSingleton<IStrategy>(sp => set(sp).MacdRsi);
        services.AddSingleton(sp => set(sp).Pipeline);
        services.AddHostedService(sp => set(sp).Ema921);   // the EMA 9/21 strategies run their own loop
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
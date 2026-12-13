using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Services;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Shatkon;

/// <summary>Builds SHATKON (Nifty only) on top of the Nifty pipeline's live 5-minute candle stream.</summary>
public static class ShatkonFactory
{
    public static ShatkonStrategy Create(IServiceProvider sp, IndexPipeline pipeline)
    {
        T Get<T>() where T : notnull => sp.GetRequiredService<T>();
        var lf = Get<ILoggerFactory>();
        var options = Get<IOptions<ShatkonOptions>>();
        var profile = pipeline.Profile;
        var brand = new StrategyBrand("SHATKON", "SHATKON · EMA9 + Fib pivots");

        var engine = new ShatkonEngine(options, lf.CreateLogger<ShatkonEngine>());
        var seeder = new ShatkonSeeder(Get<UpstoxRestClient>(), engine, options, profile, lf.CreateLogger<ShatkonSeeder>());
        var tracker = new ShatkonTracker(Get<UpstoxRestClient>(), Get<UpstoxWebSocketClient>(), Get<ExpiryProvider>(), Get<TelegramAlertService>(),
            options, Get<IOptions<GlobalOptions>>(), profile, brand, Get<IPositionRepository>(), Get<ISignalLogRepository>(),
            Get<IHubContext<PositionHub>>(), Get<IClock>(), lf.CreateLogger<ShatkonTracker>());
        return new ShatkonStrategy(engine, tracker, seeder, pipeline.FiveMin, pipeline.FiveMinSeeder, Get<TelegramAlertService>(), options, profile, brand,
            lf.CreateLogger<ShatkonStrategy>());
    }
}

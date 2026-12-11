using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Services;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trinetra;

/// <summary>Builds TRINETRA (Nifty only) on top of the Nifty pipeline's live 5-minute candle stream.</summary>
public static class TrinetraFactory
{
    public static TrinetraStrategy Create(IServiceProvider sp, IndexPipeline pipeline)
    {
        T Get<T>() where T : notnull => sp.GetRequiredService<T>();
        var lf = Get<ILoggerFactory>();
        var options = Get<IOptions<TrinetraOptions>>();
        var profile = pipeline.Profile;
        var brand = new StrategyBrand("TRINETRA", "TRINETRA · 3-TF liquidity sweep");

        var engine = new TrinetraEngine(options, lf.CreateLogger<TrinetraEngine>());
        var seeder = new TrinetraSeeder(Get<UpstoxRestClient>(), engine, options, profile, lf.CreateLogger<TrinetraSeeder>());
        var tracker = new TrinetraTracker(Get<UpstoxRestClient>(), Get<UpstoxWebSocketClient>(), Get<ExpiryProvider>(), Get<TelegramAlertService>(),
            options, Get<IOptions<GlobalOptions>>(), profile, brand, engine, Get<IPositionRepository>(), Get<ISignalLogRepository>(),
            Get<IHubContext<PositionHub>>(), Get<IClock>(), lf.CreateLogger<TrinetraTracker>());
        return new TrinetraStrategy(engine, tracker, seeder, pipeline.FiveMin, pipeline.FiveMinSeeder, Get<TelegramAlertService>(), options, profile, brand,
            lf.CreateLogger<TrinetraStrategy>());
    }
}
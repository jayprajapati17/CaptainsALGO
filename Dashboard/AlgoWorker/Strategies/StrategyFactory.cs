using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Services;
using AlgoWorker.Services.Persistence;
using AlgoWorker.Strategies.BankNifty;
using AlgoWorker.Strategies.Dhruva;
using AlgoWorker.Strategies.Mahayog;
using AlgoWorker.Strategies.Prajna;
using AlgoWorker.Strategies.Shared;
using AlgoWorker.Strategies.Shared.Ema9x21;
using AlgoWorker.Strategies.Sudarshan;
using AlgoWorker.Strategies.Trishul;
using AlgoWorker.Strategies.Vajra;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies;

/// <summary>What the Worker needs per index: its 5-minute candle stream (fed from that index's ticks) and the history seeder for it.</summary>
public sealed class IndexPipeline
{
    public required IndexProfile Profile { get; init; }
    public required FiveMinCandleAggregatorService FiveMin { get; init; }
    public required FiveMinHistoricalSeederService FiveMinSeeder { get; init; }
}

/// <summary>The six strategies of one index plus its pipeline.</summary>
public sealed class StrategySet
{
    public required IndexPipeline Pipeline { get; init; }
    public required DhruvaStrategy Ema2150 { get; init; }
    public required Ema9x21Service Ema921 { get; init; }
    public required VajraStrategy Orb { get; init; }
    public required SudarshanStrategy Sweep { get; init; }
    public required TrishulStrategy MacdRsi { get; init; }
}

public sealed class NiftySet { public required StrategySet Set { get; init; } }
public sealed class BankNiftySet { public required StrategySet Set { get; init; } }

/// <summary>Builds one index's strategies. Nifty and Bank Nifty go through the same code; only the profile, brands and options differ.</summary>
public static class StrategyFactory
{
    public static StrategySet Create(
        IServiceProvider sp, IndexProfile profile,
        IOptions<DhruvaOptions> dhruva, IOptions<PrajnaOptions> prajna, IOptions<MahayogOptions> mahayog,
        IOptions<VajraOptions> vajra, IOptions<SudarshanOptions> sudarshan, IOptions<TrishulOptions> trishul,
        StrategyBrand dhruvaBrand, StrategyBrand prajnaBrand, StrategyBrand mahayogBrand, StrategyBrand vajraBrand, StrategyBrand sudarshanBrand, StrategyBrand trishulBrand)
    {
        T Get<T>() where T : notnull => sp.GetRequiredService<T>();
        var lf = Get<ILoggerFactory>();
        var global = Get<IOptions<GlobalOptions>>();
        var rest = Get<UpstoxRestClient>();
        var ws = Get<UpstoxWebSocketClient>();
        var telegram = Get<TelegramAlertService>();
        var resolver = Get<OptionInstrumentResolver>();
        var positions = Get<IPositionRepository>();
        var signalLog = Get<ISignalLogRepository>();
        var hub = Get<IHubContext<PositionHub>>();
        var clock = Get<IClock>();

        // EMA 21/50
        var agg = new DhruvaCandleAggregator(TimeSpan.FromMinutes(dhruva.Value.CandleMinutes));
        var indicators = new DhruvaIndicatorEngine(dhruva);
        var signals = new DhruvaSignalEngine(dhruva, lf.CreateLogger<DhruvaSignalEngine>());
        var seeder = new DhruvaSeeder(rest, agg, dhruva, profile, clock, lf.CreateLogger<DhruvaSeeder>());
        var dTracker = new DhruvaTracker(resolver, rest, ws, telegram, dhruva, global, profile, dhruvaBrand, positions, signalLog, hub, clock, lf.CreateLogger<DhruvaTracker>());
        var ema2150 = new DhruvaStrategy(seeder, agg, indicators, signals, dTracker, telegram, dhruva, global, profile, dhruvaBrand, lf.CreateLogger<DhruvaStrategy>());

        // 5-minute stream shared by ORB and Liquidity sweep
        var five = new FiveMinCandleAggregatorService();
        var fiveSeeder = new FiveMinHistoricalSeederService(rest, five, sudarshan, profile, telegram, lf.CreateLogger<FiveMinHistoricalSeederService>());

        var vEngine = new VajraSignalEngine(vajra, lf.CreateLogger<VajraSignalEngine>());
        var vTracker = new VajraTracker(resolver, rest, ws, telegram, vajra, global, profile, vajraBrand, positions, signalLog, hub, clock, lf.CreateLogger<VajraTracker>());
        var orb = new VajraStrategy(vEngine, vTracker, five, fiveSeeder, vajra, profile, vajraBrand, lf.CreateLogger<VajraStrategy>());

        var sEngine = new SudarshanSignalEngine(sudarshan, lf.CreateLogger<SudarshanSignalEngine>());
        var sTracker = new SudarshanTracker(resolver, rest, ws, telegram, sudarshan, global, profile, sudarshanBrand, positions, signalLog, hub, clock, lf.CreateLogger<SudarshanTracker>());
        var sweep = new SudarshanStrategy(sEngine, sTracker, five, fiveSeeder, sudarshan, profile, sudarshanBrand, lf.CreateLogger<SudarshanStrategy>());

        var tEngine = new TrishulSignalEngine(trishul, lf.CreateLogger<TrishulSignalEngine>());
        var tTracker = new TrishulTracker(resolver, rest, ws, telegram, trishul, global, profile, trishulBrand, positions, signalLog, hub, clock, lf.CreateLogger<TrishulTracker>());
        var macdRsi = new TrishulStrategy(tEngine, tTracker, five, fiveSeeder, trishul, profile, trishulBrand, lf.CreateLogger<TrishulStrategy>());

        var ema921 = new Ema9x21Service(rest, ws, Get<MarketHoursService>(), telegram, Get<Ema9x21OptionSelector>(), positions, signalLog, hub, clock,
            prajna, mahayog, global, profile, prajnaBrand, mahayogBrand, lf, lf.CreateLogger<Ema9x21Service>());

        return new StrategySet
        {
            Pipeline = new IndexPipeline { Profile = profile, FiveMin = five, FiveMinSeeder = fiveSeeder },
            Ema2150 = ema2150,
            Ema921 = ema921,
            Orb = orb,
            Sweep = sweep,
            MacdRsi = macdRsi
        };
    }

    public static NiftySet CreateNifty(IServiceProvider sp)
    {
        var profile = new NiftyProfile(sp.GetRequiredService<IOptions<GlobalOptions>>().Value, sp.GetRequiredService<IOptions<UpstoxOptions>>().Value);
        IOptions<T> O<T>() where T : class => sp.GetRequiredService<IOptions<T>>();
        return new NiftySet
        {
            Set = Create(sp, profile, O<DhruvaOptions>(), O<PrajnaOptions>(), O<MahayogOptions>(), O<VajraOptions>(), O<SudarshanOptions>(), O<TrishulOptions>(),
                new("DHRUVA", "DHRUVA · EMA 21/50"), new("PRAJNA", "PRAJNA · EMA 9/21 15m"), new("MAHAYOG", "MAHAYOG · EMA 9/21 1h"),
                new("VAJRA", "VAJRA · ORB"), new("SUDARSHAN", "SUDARSHAN · Liquidity sweep CE"), new("TRISHUL", "TRISHUL · EMA9 + MACD + RSI"))
        };
    }

    public static BankNiftySet CreateBankNifty(IServiceProvider sp)
    {
        var picker = sp.GetRequiredService<BankNiftyOptionPicker>();
        var profile = new BankNiftyProfile(sp.GetRequiredService<IOptions<BankNiftyOptions>>().Value, sp.GetRequiredService<IOptions<GlobalOptions>>().Value, sp.GetRequiredService<IOptions<UpstoxOptions>>().Value, picker);
        IOptions<T> O<T>() where T : class => sp.GetRequiredService<IOptions<T>>();
        return new BankNiftySet
        {
            Set = Create(sp, profile, O<AchalaOptions>(), O<GarudaOptions>(), O<KalkiOptions>(), O<GandivaOptions>(), O<BrahmastraOptions>(), O<PinakaOptions>(),
                new("ACHALA", "ACHALA · EMA 21/50"), new("GARUDA", "GARUDA · EMA 9/21 15m"), new("KALKI", "KALKI · EMA 9/21 1h"),
                new("GANDIVA", "GANDIVA · ORB"), new("BRAHMASTRA", "BRAHMASTRA · Liquidity sweep CE"), new("PINAKA", "PINAKA · EMA9 + MACD + RSI"))
        };
    }
}
using AlgoData.Models;
using AlgoWorker.Configuration;
using AlgoWorker.Services;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;

namespace AlgoWorker.Startup;

/// <summary>One-off work done after the host is built and before it starts serving.</summary>
public static class StartupTasks
{
    /// <summary>
    /// Creates the AppSettings table if needed and adds a row for every setting that doesn't have one yet (first run:
    /// copies the current appsettings.json values in; later runs: only brand-new settings), then reloads the DB-backed
    /// configuration layer and rebinds the live options. A failure is logged and the Worker carries on with the
    /// appsettings.json values.
    /// </summary>
    public static async Task SeedSettingsAsync(this WebApplication app, DbConfigurationSource? dbConfigSource)
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var sp = scope.ServiceProvider;

            var sections = SettingsSeeder.Sections(
                sp.GetRequiredService<IOptions<UpstoxOptions>>().Value,
                sp.GetRequiredService<IOptions<TelegramOptions>>().Value,
                sp.GetRequiredService<IOptions<StrategyOptions>>().Value,
                sp.GetRequiredService<IOptions<PcrOptions>>().Value,
                sp.GetRequiredService<IOptions<EmaCrossOptions>>().Value);

            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("AlgoWorker.Startup.Settings");
            var factory = sp.GetRequiredService<IDbContextFactory<AlgoData.Data.NiftyBotDbContext>>();

            await SettingsSeeder.SeedAsync(factory, sections, logger, CancellationToken.None);
            await SchemaMigrator.ApplyAsync(factory, logger, CancellationToken.None);

            dbConfigSource?.Provider?.Reload();
            RebindOptions(app.Services, app.Configuration);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Settings: could not create/seed the AppSettings table -- continuing with appsettings.json values.");
        }
    }

    /// <summary>
    /// The intraday trackers keep open positions in memory only, so any of their rows still marked Open in the DB at process
    /// start is an orphan from a previous run (crash / redeploy / reboot). Close them out now so the Dashboard's Live page never
    /// shows phantom positions that nothing is tracking anymore. Carried-forward strategies are skipped (see below).
    /// </summary>
    public static async Task CloseOrphanedPositionsAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var positions = scope.ServiceProvider.GetRequiredService<IPositionRepository>();
        const string reason = "Worker restarted -- position no longer tracked";

        // Carried-forward strategies keep their rows open: EMA 9/21 (A and B) is positional by design, EMA 21/50 when its
        // carry-forward setting is on. They are restored (below / by the EMA 9/21 service) instead of closed.
        var keepOpen = new List<StrategyType> { StrategyType.EmaCrossA, StrategyType.EmaCrossB };
        if (app.Services.GetRequiredService<IOptions<StrategyOptions>>().Value.EmaCarryForwardEnabled)
            keepOpen.Add(StrategyType.Ema);

        // The intraday strategies (ORB, MACD, liquidity sweep) are restored too when the restart happens during today's session:
        // their open rows of today stay open. A row of an earlier day, or one after the force-exit time, is still closed here.
        var strategyOptions = app.Services.GetRequiredService<IOptions<StrategyOptions>>().Value;
        await positions.CloseOrphanedOpenPositionsAsync(reason, CancellationToken.None, Underlyings.Nifty50, keepOpen,
            keepWhen: row => IsRestorableIntraday(row, strategyOptions));
    }

    /// <summary>
    /// True for an open ORB / MACD / liquidity-sweep row (or an EMA 21/50 row when carry-forward is off) that was opened today (IST), whose contract has not expired and whose
    /// strategy's force-exit time has not been reached yet: such a trade is continued after a restart instead of being closed.
    /// </summary>
    public static bool IsRestorableIntraday(PositionEntity row, StrategyOptions o)
    {
        var forceExit = row.Strategy switch
        {
            StrategyType.Breakout => o.BreakoutForceExitTime,
            StrategyType.Macd => o.MacdForceExitTime,
            StrategyType.Reversal => o.ReversalForceExitTime,
            StrategyType.Ema => o.SessionEndTime,   // EMA 21/50 without carry-forward: closed at the end of the session anyway
            _ => null
        };
        if (forceExit is null || !TimeOfDay.TryParse(forceExit, out var cutoff)) return false;

        var now = MarketTime.Now;
        return MarketTime.DateOf(row.EntryTime) == DateOnly.FromDateTime(now.DateTime)
            && row.Expiry >= DateOnly.FromDateTime(now.DateTime)
            && TimeOnly.FromDateTime(now.DateTime) < cutoff;
    }

    /// <summary>Puts the carried-forward EMA 21/50 legs back into the tracker (the EMA 9/21 service restores its own).</summary>
    public static async Task RestoreCarriedPositionsAsync(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<StrategyOptions>>().Value;
        using var scope = app.Services.CreateScope();
        var positions = scope.ServiceProvider.GetRequiredService<IPositionRepository>();

        // EMA 21/50: all open legs with carry-forward on; with it off, today's legs still continue after a mid-session restart.
        var emaRows = (await positions.GetOpenPositionsAsync(new[] { StrategyType.Ema }, Underlyings.Nifty50, CancellationToken.None))
            .Where(r => options.EmaCarryForwardEnabled || IsRestorableIntraday(r, options)).ToList();
        if (emaRows.Count > 0)
            await app.Services.GetRequiredService<VirtualPositionTracker>().RestoreOpenPositionsAsync(emaRows, CancellationToken.None);

        // Intraday strategies: today's open trades continue after a mid-session restart.
        var intraday = (await positions.GetOpenPositionsAsync(new[] { StrategyType.Breakout, StrategyType.Macd, StrategyType.Reversal }, Underlyings.Nifty50, CancellationToken.None))
            .Where(r => IsRestorableIntraday(r, options)).ToList();
        foreach (var row in intraday)
        {
            try
            {
                switch (row.Strategy)
                {
                    case StrategyType.Breakout: await app.Services.GetRequiredService<BreakoutPositionTracker>().RestoreAsync(row, CancellationToken.None); break;
                    case StrategyType.Macd: await app.Services.GetRequiredService<MacdPositionTracker>().RestoreAsync(row, CancellationToken.None); break;
                    case StrategyType.Reversal: await app.Services.GetRequiredService<ReversalPositionTracker>().RestoreAsync(row, CancellationToken.None); break;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not restore the open {Strategy} position {Id} after the restart.", row.Strategy, row.Id);
            }
        }
    }

    /// <summary>
    /// Services hold on to IOptions&lt;T&gt;.Value (one shared instance), so updating that instance IN PLACE makes the new
    /// values visible everywhere immediately. IOptionsMonitor&lt;T&gt; consumers (the REST client) refresh through the
    /// configuration reload token. Anything the Worker only reads at startup is flagged RequiresRestart in the table.
    /// </summary>
    public static void RebindOptions(IServiceProvider sp, IConfiguration config)
    {
        config.GetSection(UpstoxOptions.SectionName).Bind(sp.GetRequiredService<IOptions<UpstoxOptions>>().Value);
        config.GetSection(TelegramOptions.SectionName).Bind(sp.GetRequiredService<IOptions<TelegramOptions>>().Value);
        config.GetSection(StrategyOptions.SectionName).Bind(sp.GetRequiredService<IOptions<StrategyOptions>>().Value);
        config.GetSection(PcrOptions.SectionName).Bind(sp.GetRequiredService<IOptions<PcrOptions>>().Value);
        config.GetSection(EmaCrossOptions.SectionName).Bind(sp.GetRequiredService<IOptions<EmaCrossOptions>>().Value);
    }
}
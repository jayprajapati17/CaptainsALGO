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

            var sections = OptionSections.Instances(sp);

            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("AlgoWorker.Startup.Settings");
            var factory = sp.GetRequiredService<IDbContextFactory<AlgoData.Data.NiftyBotDbContext>>();

            // The schema upgrade runs FIRST and on its own: a problem while seeding settings must never stop the Strategy CHECK constraint update.
            await SchemaMigrator.ApplyAsync(factory, logger, CancellationToken.None);
            // Per-user tables and the UserId / SourcePositionId columns (idempotent; the Dashboard runs the same script).
            await using (var userDb = await factory.CreateDbContextAsync()) await AlgoData.Data.UserSchema.EnsureAsync(userDb);
            await SettingsSeeder.SeedAsync(factory, sections, logger, CancellationToken.None);

            dbConfigSource?.Provider?.Reload();
            RebindOptions(app.Services, app.Configuration);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Settings: could not create/seed the AppSettings table -- continuing with appsettings.json values.");
        }
    }

    /// <summary>
    /// A strategy's open positions live in memory, so any row still marked Open in the DB at process start is an orphan from a previous
    /// run (crash / redeploy / reboot) -- unless its strategy says it should be restored (see <see cref="IStrategy.ShouldRestore"/>).
    /// Everything else is closed now so the Dashboard's Live page never shows phantom positions that nothing is tracking.
    /// </summary>
    public static async Task CloseOrphanedPositionsAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var positions = scope.ServiceProvider.GetRequiredService<IPositionRepository>();
        var strategies = app.Services.GetServices<IStrategy>().ToList();
        const string reason = "Worker restarted -- position no longer tracked";

        // Strategies that hold trades overnight keep all their open rows; the others keep only the rows they will restore.
        foreach (var group in strategies.GroupBy(s => s.Index.Underlying))
        {
            var ofIndex = group.ToList();
            var keepOpen = ofIndex.Where(s => s.CarriesOvernight).SelectMany(s => s.Owns).Distinct().ToList();
            await positions.CloseOrphanedOpenPositionsAsync(reason, CancellationToken.None, group.Key, keepOpen,
                keepWhen: row => ofIndex.Any(s => s.Owns.Contains(row.Strategy) && s.ShouldRestore(row)));
        }
    }

    /// <summary>Hands each strategy its still-open rows (the ones it asked to keep) so it can continue them after the restart.</summary>
    public static async Task RestoreCarriedPositionsAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var positions = scope.ServiceProvider.GetRequiredService<IPositionRepository>();

        foreach (var strategy in app.Services.GetServices<IStrategy>())
        {
            try
            {
                var rows = (await positions.GetOpenPositionsAsync(strategy.Owns.ToArray(), strategy.Index.Underlying, CancellationToken.None))
                    .Where(strategy.ShouldRestore).ToList();
                await strategy.RestoreAsync(rows, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not restore the open {Strategy} position(s) after the restart.", strategy.Name);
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
        OptionSections.Rebind(sp, config);
    }

    /// <summary>The few settings the restart logic needs, read live from Global / Dhruva / Vajra / Sudarshan.</summary>
    public sealed record RestoreRules(string VajraForceExit, string SudarshanForceExit, string SessionEnd, bool DhruvaCarryForward)
    {
        public static RestoreRules From(IServiceProvider sp) => new(
            sp.GetRequiredService<IOptions<GlobalOptions>>().Value.ForceExitTime,
            sp.GetRequiredService<IOptions<GlobalOptions>>().Value.ForceExitTime,
            sp.GetRequiredService<IOptions<GlobalOptions>>().Value.SessionEndTime,
            sp.GetRequiredService<IOptions<DhruvaOptions>>().Value.CarryForwardEnabled);
    }
}
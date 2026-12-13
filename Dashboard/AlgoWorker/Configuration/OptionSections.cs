using AlgoWorker.Strategies.BankNifty;
using AlgoWorker.Strategies.Shatkon;
using AlgoWorker.Strategies.Trinetra;
using AlgoWorker.Strategies.Trishul;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Configuration;

/// <summary>
/// The one list of configuration sections: Global (shared by every strategy), the five strategies, and the app-level
/// Upstox / Telegram / PCR sections. Registration, live re-binding and the Settings seeder all read this list, so a new
/// strategy is one line here.
/// </summary>
public static class OptionSections
{
    private static readonly (string Name, Type Type)[] All =
    {
        (UpstoxOptions.SectionName, typeof(UpstoxOptions)),
        (TelegramOptions.SectionName, typeof(TelegramOptions)),
        (GlobalOptions.SectionName, typeof(GlobalOptions)),
        (PcrOptions.SectionName, typeof(PcrOptions)),
        (BankNiftyOptions.SectionName, typeof(BankNiftyOptions)),
        (DhruvaOptions.SectionName, typeof(DhruvaOptions)),
        (PrajnaOptions.SectionName, typeof(PrajnaOptions)),
        (MahayogOptions.SectionName, typeof(MahayogOptions)),
        (VajraOptions.SectionName, typeof(VajraOptions)),
        (SudarshanOptions.SectionName, typeof(SudarshanOptions)),
        (TrishulOptions.SectionName, typeof(TrishulOptions)),
        (TrinetraOptions.SectionName, typeof(TrinetraOptions)),
        (ShatkonOptions.SectionName, typeof(ShatkonOptions)),
        (AchalaOptions.SectionName, typeof(AchalaOptions)),
        (GarudaOptions.SectionName, typeof(GarudaOptions)),
        (KalkiOptions.SectionName, typeof(KalkiOptions)),
        (GandivaOptions.SectionName, typeof(GandivaOptions)),
        (BrahmastraOptions.SectionName, typeof(BrahmastraOptions)),
        (PinakaOptions.SectionName, typeof(PinakaOptions)),
    };

    public static IServiceCollection Register(IServiceCollection services, IConfiguration config)
    {
        var configure = typeof(OptionsConfigurationServiceCollectionExtensions).GetMethods()
            .First(m => m.Name == "Configure" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(IConfiguration));
        foreach (var (name, type) in All)
            configure.MakeGenericMethod(type).Invoke(null, new object[] { services, config.GetSection(name) });
        return services;
    }

    /// <summary>The (section name, live options instance) pairs in display order, for the Settings seeder.</summary>
    public static IReadOnlyList<(string Section, object Options)> Instances(IServiceProvider sp) =>
        All.Select(a => (a.Name, Live(sp, a.Type))).ToList();

    /// <summary>Re-reads every section into the shared options instances, so edits made on the Dashboard apply immediately.</summary>
    public static void Rebind(IServiceProvider sp, IConfiguration config)
    {
        foreach (var (name, type) in All)
            config.GetSection(name).Bind(Live(sp, type));
    }

    // Reflection on the public IOptions<T> interface (not `dynamic`: the runtime type is an internal OptionsManager<T>, which the dynamic binder cannot read).
    private static object Live(IServiceProvider sp, Type type)
    {
        var optionsType = typeof(IOptions<>).MakeGenericType(type);
        return optionsType.GetProperty(nameof(IOptions<object>.Value))!.GetValue(sp.GetRequiredService(optionsType))!;
    }
}
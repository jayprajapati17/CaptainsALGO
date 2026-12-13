namespace Dashboard.Models;

public sealed class SettingItem
{
    public int Id { get; set; }
    public string Section { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    /// <summary>The value currently stored in the database (differs from Value only when a failed save is being redisplayed).</summary>
    public string Original { get; set; } = string.Empty;
    public string ValueType { get; set; } = "string";
    public bool IsSecret { get; set; }
    public bool RequiresRestart { get; set; }
    public string Description { get; set; } = string.Empty;
    public bool ReadOnly { get; set; }
    public string? Error { get; set; }
}

public sealed class SettingGroup
{
    public string Name { get; set; } = string.Empty;
    public List<SettingItem> Items { get; set; } = new();
}

public sealed class SettingSection
{
    public string Name { get; set; } = string.Empty;
    public List<SettingGroup> Groups { get; set; } = new();
    public bool ReadOnly => Name == "Upstox";
    public int ErrorCount => Groups.Sum(g => g.Items.Count(i => i.Error is not null));
}

public sealed class SettingsViewModel
{
    public string? Error { get; set; }
    public string? Message { get; set; }
    public string? Warning { get; set; }
    public string ActiveTab { get; set; } = "Strategies";
    public List<SettingSection> Sections { get; set; } = new();
}

/// <summary>One Nifty setting row, shown with its label, description and control.</summary>
public sealed record SettingPair(SettingItem Nifty)
{
    public SettingItem Any => Nifty;
    public bool RestartRequired => Nifty.RequiresRestart;
    public string Description => Nifty.Description;
}

public sealed record StrategyCardDef(string Id, string Name, string Tag, string Profile, string? ToggleKey, (string Label, string Key, string Suffix)[] Stats);

/// <summary>Helpers the Settings views use to place each AppSettings row on a tab and pick UI details.</summary>
public static class SettingsUi
{
    public const string TabStrategies = "Strategies";
    public const string TabBankNifty = "BankNifty";
    public const string TabGlobal = "Global";
    public const string TabTelegram = "Telegram";
    public const string TabUpstox = "Upstox";

    public static readonly string[] Tabs = { TabStrategies, TabBankNifty, TabGlobal, TabTelegram, TabUpstox };

    public static string TabLabel(string tab) => tab switch
    {
        TabGlobal => "Global (all strategies)",
        TabStrategies => "Nifty strategies",
        TabBankNifty => "Bank Nifty strategies",
        _ => tab
    };

    public static string NormalizeTab(string? tab) => Tabs.Contains(tab) ? tab! : TabStrategies;

    public static string Key(SettingItem i) => i.Section + ":" + i.Key;

    public static string Scope(string section) => section;

    /// <summary>The five strategies: config section, display name and what it trades.</summary>
    public static readonly (string Section, string Name, string Tag)[] StrategySections =
    {
        ("Dhruva",    "DHRUVA · EMA 21/50",             "NIFTY · 15 MIN"),
        ("Prajna",    "PRAJNA · EMA 9/21 15m",          "NIFTY · 15 MIN"),
        ("Mahayog",   "MAHAYOG · EMA 9/21 1h",          "NIFTY · 1 HOUR"),
        ("Vajra",     "VAJRA · Opening Range Breakout", "NIFTY · 5 MIN"),
        ("Sudarshan", "SUDARSHAN · Liquidity sweep CE", "NIFTY · 5 MIN"),
        ("Trishul",   "TRISHUL · EMA 9 + MACD + RSI",   "NIFTY · 5 MIN"),
        ("Trinetra",  "TRINETRA · 3-TF liquidity sweep", "NIFTY · 1H + 15M + 5M"),
        ("Shatkon",   "SHATKON · EMA9 + Fib pivots",     "NIFTY · 5 MIN"),
    };

    /// <summary>The same five strategies on Bank Nifty, each with its own settings section.</summary>
    public static readonly (string Section, string Name, string Tag)[] BankNiftySections =
    {
        ("Achala",     "ACHALA · EMA 21/50",             "BANKNIFTY · 15 MIN"),
        ("Garuda",     "GARUDA · EMA 9/21 15m",          "BANKNIFTY · 15 MIN"),
        ("Kalki",      "KALKI · EMA 9/21 1h",            "BANKNIFTY · 1 HOUR"),
        ("Gandiva",    "GANDIVA · Opening Range Breakout", "BANKNIFTY · 5 MIN"),
        ("Brahmastra", "BRAHMASTRA · Liquidity sweep CE", "BANKNIFTY · 5 MIN"),
        ("Pinaka",     "PINAKA · EMA 9 + MACD + RSI",     "BANKNIFTY · 5 MIN"),
    };

    public static bool IsStrategySection(string section) => StrategySections.Any(x => x.Section == section) || BankNiftySections.Any(x => x.Section == section);

    /// <summary>The premium step-trailing rule is SUDARSHAN's; it has its own panel with a "what if" calculator.</summary>
    public static bool IsTrailing(SettingItem i) => i.Section == "Sudarshan" && i.Key.StartsWith("Trailing", StringComparison.Ordinal);

    public static bool IsBankNiftyTrailing(SettingItem i) => i.Section == "Brahmastra" && i.Key.StartsWith("Trailing", StringComparison.Ordinal);

    public static string TabOf(SettingItem i) => i.Section switch
    {
        "Telegram" => TabTelegram,
        "Upstox" => TabUpstox,
        "Global" or "Pcr" => TabGlobal,
        "BankNifty" or "Achala" or "Garuda" or "Kalki" or "Gandiva" or "Brahmastra" or "Pinaka" => TabBankNifty,
        _ => TabStrategies
    };

    /// <summary>"TrailingInitialRiskPoints" -> "Trailing initial risk points"; acronyms (EMA, ADX, ORB) stay upper-case.</summary>
    public static string Pretty(string key)
    {
        var words = System.Text.RegularExpressions.Regex.Split(key, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])");
        for (var n = 0; n < words.Length; n++)
        {
            var w = words[n];
            var acronym = w.Length >= 2 && w.All(char.IsUpper);
            if (!acronym) w = n == 0 ? char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant() : w.ToLowerInvariant();
            words[n] = w;
        }
        return string.Join(' ', words);
    }

    /// <summary>How much one tap on the +/- buttons changes a numeric setting.</summary>
    public static double StepFor(SettingItem i)
    {
        var k = i.Key;
        if (k.StartsWith("Trailing", StringComparison.Ordinal))
            return k.EndsWith("StepSlPoints", StringComparison.Ordinal) ? 1 : 5;
        if (k.Contains("Rupees", StringComparison.Ordinal)) return 100;
        if (k == "StrikeStepPoints") return 50;
        if (k.Contains("Premium", StringComparison.Ordinal)) return 10;
        if (k.Contains("Percent", StringComparison.Ordinal)) return 0.05;
        return 1;
    }

    /// <summary>Wraps rows for the _PairRow partial.</summary>
    public static List<SettingPair> Pair(IEnumerable<SettingItem> nifty) => nifty.Select(x => new SettingPair(x)).ToList();

    /// <summary>One card per strategy: on/off switch plus three key numbers (all read live from the form).</summary>
    public static readonly StrategyCardDef[] Cards =
    {
        new("dhruva",    "DHRUVA · EMA 21/50",        "NIFTY · 15 MIN", "nifty", "Dhruva:Enabled",
            new[] { ("Fast / slow EMA", "Dhruva:FastPeriod", ""), ("Trail EMA", "Dhruva:TrailPeriod", "") }),
        new("prajna",    "PRAJNA · EMA 9/21 15m",     "NIFTY · 15 MIN", "nifty", "Prajna:Enabled",
            new[] { ("Trail EMA", "Prajna:TrailPeriod", ""), ("Premium", "Prajna:PremiumTargetMid", "") }),
        new("mahayog",   "MAHAYOG · EMA 9/21 1h",     "NIFTY · 1 HOUR", "nifty", "Mahayog:Enabled",
            new[] { ("Trail EMA", "Mahayog:TrailPeriod", ""), ("Premium", "Mahayog:PremiumTargetMid", "") }),
        new("vajra",     "VAJRA · Opening Range Breakout", "NIFTY · 5 MIN", "nifty", "Vajra:Enabled",
            new[] { ("Max trades / day", "Vajra:MaxTradesPerDay", "") }),
        new("sudarshan", "SUDARSHAN · Liquidity sweep CE", "NIFTY · 5 MIN", "nifty", "Sudarshan:Enabled",
            new[] { ("Max trades / day", "Sudarshan:MaxTradesPerDay", "") }),
        new("trishul",   "TRISHUL · EMA 9 + MACD + RSI", "NIFTY · 5 MIN", "nifty", "Trishul:Enabled",
            new[] { ("Max trades / day", "Trishul:MaxTradesPerDay", "") }),
        new("trinetra",  "TRINETRA · 3-TF liquidity sweep", "NIFTY · 1H + 15M + 5M", "nifty", "Trinetra:Enabled",
            new[] { ("Paper trades", "Trinetra:TradingEnabled", ""), ("Max risk ₹", "Trinetra:MaxRiskRupees", ""), ("Max trades / day", "Trinetra:MaxTradesPerDay", "") }),
        new("shatkon",   "SHATKON · EMA9 + Fib pivots", "NIFTY · 5 MIN", "nifty", "Shatkon:Enabled",
            new[] { ("Paper trades", "Shatkon:TradingEnabled", ""), ("Max trades / day", "Shatkon:MaxTradesPerDay", "") }),

        // ---- Bank Nifty (Profile "bn"): same five strategies under their own names ----
        new("achala",     "ACHALA · EMA 21/50",        "BANKNIFTY · 15 MIN", "bn", "Achala:Enabled",
            new[] { ("Fast / slow EMA", "Achala:FastPeriod", ""), ("Trail EMA", "Achala:TrailPeriod", "") }),
        new("garuda",     "GARUDA · EMA 9/21 15m",     "BANKNIFTY · 15 MIN", "bn", "Garuda:Enabled",
            new[] { ("Trail EMA", "Garuda:TrailPeriod", ""), ("Roll at days left", "Garuda:RollWhenDaysToExpiryAtMost", "") }),
        new("kalki",      "KALKI · EMA 9/21 1h",       "BANKNIFTY · 1 HOUR", "bn", "Kalki:Enabled",
            new[] { ("Trail EMA", "Kalki:TrailPeriod", ""), ("Roll at days left", "Kalki:RollWhenDaysToExpiryAtMost", "") }),
        new("gandiva",    "GANDIVA · Opening Range Breakout", "BANKNIFTY · 5 MIN", "bn", "Gandiva:Enabled",
            new[] { ("SL min / max pts", "Gandiva:SlMinRiskPoints", ""), ("Trail step pts", "Gandiva:TrailStepPoints", ""), ("Max trades / day", "Gandiva:MaxTradesPerDay", "") }),
        new("brahmastra", "BRAHMASTRA · Liquidity sweep CE", "BANKNIFTY · 5 MIN", "bn", "Brahmastra:Enabled",
            new[] { ("Initial trail pts", "Brahmastra:TrailingInitialRiskPoints", ""), ("Target pts", "Brahmastra:TrailingTargetPoints", ""), ("Max trades / day", "Brahmastra:MaxTradesPerDay", "") }),
        new("pinaka",     "PINAKA · EMA 9 + MACD + RSI",     "BANKNIFTY · 5 MIN", "bn", "Pinaka:Enabled",
            new[] { ("Max trades / day", "Pinaka:MaxTradesPerDay", "") })
    };
}
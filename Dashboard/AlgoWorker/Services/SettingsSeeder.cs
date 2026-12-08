using System.Globalization;
using System.Reflection;
using AlgoData.Data;
using AlgoData.Models;
using AlgoWorker.Configuration;
using Microsoft.EntityFrameworkCore;

namespace AlgoWorker.Services;

/// <summary>
/// Makes sure the `AppSettings` table exists and contains one row for every public setting of the options classes
/// (Upstox, Telegram, Global, Pcr and the five strategies). Rows that already exist are NEVER touched (so values you edited on the
/// Dashboard survive restarts); only missing ones are inserted, using whatever the Worker currently resolved for them
/// (appsettings.json value, else the class default). A new setting is just a new property: its group, description and
/// secret / restart flags come from its <see cref="SettingAttribute"/>, so it appears on the Settings page automatically.
/// </summary>
public static class SettingsSeeder
{
    private const string CreateTableSql = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AppSettings')
BEGIN
    CREATE TABLE AppSettings (
        Id               INT IDENTITY(1,1) PRIMARY KEY,
        Section          NVARCHAR(100)   NOT NULL,
        [Key]            NVARCHAR(150)   NOT NULL,
        [Value]          NVARCHAR(MAX)   NULL,
        ValueType        NVARCHAR(20)    NOT NULL CONSTRAINT DF_AppSettings_ValueType DEFAULT ('string'),
        IsSecret         BIT             NOT NULL CONSTRAINT DF_AppSettings_IsSecret DEFAULT (0),
        RequiresRestart  BIT             NOT NULL CONSTRAINT DF_AppSettings_RequiresRestart DEFAULT (0),
        GroupName        NVARCHAR(100)   NOT NULL CONSTRAINT DF_AppSettings_GroupName DEFAULT (''),
        SortOrder        INT             NOT NULL CONSTRAINT DF_AppSettings_SortOrder DEFAULT (0),
        [Description]    NVARCHAR(500)   NOT NULL CONSTRAINT DF_AppSettings_Description DEFAULT (''),
        UpdatedAt        DATETIMEOFFSET  NOT NULL CONSTRAINT DF_AppSettings_UpdatedAt DEFAULT (SYSDATETIMEOFFSET()),
        CONSTRAINT UQ_AppSettings_Section_Key UNIQUE (Section, [Key])
    );
END";

    /// <summary>
    /// The old layout had two big sections, "Strategy" and "EmaCross". Settings are now split into Global + one section per
    /// strategy. Before anything is seeded, every old row's VALUE is copied to its new key(s) (when the new key does not exist yet),
    /// so values you edited on the Dashboard survive the move. Afterwards the whole old sections are deleted (see ObsoleteSections).
    /// </summary>
    private static readonly (string Old, string[] New)[] KeyRenames = BuildKeyRenames();

    private static (string, string[])[] BuildKeyRenames()
    {
        var m = new List<(string, string[])>();
        void One(string old, string @new) => m.Add((old, new[] { @new }));

        // EMA 21/50 -> Dhruva
        One("Strategy:EmaStrategyEnabled", "Dhruva:Enabled");
        One("Strategy:EmaMidPeriod", "Dhruva:FastPeriod");
        One("Strategy:EmaSlowPeriod", "Dhruva:SlowPeriod");
        foreach (var k in new[] { "AdxPeriod", "SeedLookbackTradingDays", "AlertBothSides", "ItmStrikeDepth" }) One("Strategy:" + k, "Dhruva:" + k);
        One("Strategy:EmaCandleMinutes", "Dhruva:CandleMinutes");
        One("Strategy:EmaTrailPeriod", "Dhruva:TrailPeriod");
        foreach (var k in new[] { "PullbackEnabled", "RequireBullishConfirmation", "LastEntryTime", "SlTriggerMode", "CarryForwardEnabled" }) One("Strategy:Ema" + k, "Dhruva:" + k);

        // shared by every strategy -> Global
        foreach (var k in new[] { "LotSize", "StrikeStepPoints", "TradeUpdateIntervalMinutes", "SessionStartTime", "SessionEndTime", "CprNarrowThresholdPercent", "CprWideThresholdPercent" })
            One("Strategy:" + k, "Global:" + k);

        // ORB -> Vajra
        One("Strategy:BreakoutStrategyEnabled", "Vajra:Enabled");
        foreach (var k in new[] { "ForceExitTime", "MaxTradesPerDay", "LastEntryTime", "SlMinRiskPoints", "SlMaxRiskPoints", "TrailStepPoints", "TrailStepSlPoints" })
            One("Strategy:Breakout" + k, "Vajra:" + k);

        // Liquidity sweep -> Sudarshan (its premium trailing stop-loss moves with it)
        One("Strategy:ReversalStrategyEnabled", "Sudarshan:Enabled");
        foreach (var k in new[] { "EarliestEntryTime", "LastEntryTime", "ForceExitTime", "EmaShortPeriod", "EmaLongPeriod", "EmaTrendPeriod", "EmaTouchTolerancePoints",
                                  "WaitForCandleCloseAtEma", "SeedLookbackTradingDays", "ConfirmCandles", "MinHigherLows", "SlBufferPoints", "SupportTolerancePoints",
                                  "TrendDownPercent", "MaxTradesPerDay", "MaxConsecutiveLosses" })
            One("Strategy:Reversal" + k, "Sudarshan:" + k);
        foreach (var k in new[] { "InitialRiskPoints", "StepPoints", "StepSlPoints", "TargetPoints", "TargetLockPoints", "PostStepPoints", "PostStepSlPoints" })
            One("Strategy:Trailing" + k, "Sudarshan:Trailing" + k);

        // EMA 9/21 -> Prajna (15-min) and Mahayog (1-hour): the common settings are copied to both
        One("EmaCross:StrategyAEnabled", "Prajna:Enabled");
        One("EmaCross:StrategyBEnabled", "Mahayog:Enabled");
        foreach (var k in new[] { "FastPeriod", "SlowPeriod", "HistoryCandles", "PullbackEnabled", "RequireBullishConfirmation", "LastEntryTime", "SlTriggerMode",
                                  "PremiumMin", "PremiumMax", "PremiumTargetMid", "RollWhenDaysToExpiryAtMost" })
            m.Add(("EmaCross:" + k, new[] { "Prajna:" + k, "Mahayog:" + k }));
        m.Add(("EmaCross:EmaTrailPeriod", new[] { "Prajna:TrailPeriod", "Mahayog:TrailPeriod" }));
        One("EmaCross:StrategyAUseCprFilter", "Prajna:UseCprFilter");
        One("EmaCross:StrategyAMinTradingDaysToExpiry", "Prajna:MinDaysToExpiry");
        One("EmaCross:StrategyBUseAdxRisingFilter", "Mahayog:UseAdxRisingFilter");
        One("EmaCross:StrategyBAdxPeriod", "Mahayog:AdxPeriod");
        One("EmaCross:StrategyBMinCalendarDaysToExpiry", "Mahayog:MinDaysToExpiry");
        return m.ToArray();
    }

    /// <summary>Whole sections that no longer exist: all their rows are deleted at startup (after KeyRenames copied what is still used).</summary>
    private static readonly string[] ObsoleteSections = { "Strategy", "EmaCross" };

    /// <summary>Single "Section:Key" rows that no longer exist inside a section that stays.</summary>
    private static readonly string[] ObsoleteRows =
    {
        "Upstox:HistoricalCandleUrlTemplate3Min", "Upstox:IntradayCandleUrlTemplate3Min",   // the 3-min MACD strategy was removed
        // entry window and force-exit time are now ONE common setting in Global (Trading hours)
        "Vajra:ForceExitTime",
        "Vajra:LastEntryTime",
        "Gandiva:ForceExitTime",
        "Gandiva:LastEntryTime",
        "Sudarshan:EarliestEntryTime",
        "Sudarshan:LastEntryTime",
        "Sudarshan:ForceExitTime",
        "Brahmastra:EarliestEntryTime",
        "Brahmastra:LastEntryTime",
        "Brahmastra:ForceExitTime",
        "Trishul:EarliestEntryTime",
        "Trishul:LastEntryTime",
        "Trishul:ForceExitTime",
        "Pinaka:EarliestEntryTime",
        "Pinaka:LastEntryTime",
        "Pinaka:ForceExitTime",
        "Dhruva:LastEntryTime",
        "Achala:LastEntryTime",
        "Prajna:LastEntryTime",
        "Garuda:LastEntryTime",
        "Mahayog:LastEntryTime",
        "Kalki:LastEntryTime",
        "BankNifty:EntryStartTime",
        "BankNifty:EntryEndTime"
    };

    /// <summary>Bank Nifty sections inherit the Nifty strategies' attribute texts; this swaps the names so the Settings page reads ACHALA, not DHRUVA.</summary>
    private static readonly Dictionary<string, (string From, string To)[]> TextRenames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Achala"] = new[] { ("Dhruva", "Achala"), ("DHRUVA", "ACHALA"), ("Nifty", "Bank Nifty") },
        ["Garuda"] = new[] { ("Prajna", "Garuda"), ("PRAJNA", "GARUDA"), ("Nifty", "Bank Nifty") },
        ["Kalki"] = new[] { ("Mahayog", "Kalki"), ("MAHAYOG", "KALKI"), ("Nifty", "Bank Nifty") },
        ["Gandiva"] = new[] { ("Vajra", "Gandiva"), ("VAJRA", "GANDIVA"), ("Nifty", "Bank Nifty") },
        ["Brahmastra"] = new[] { ("Sudarshan", "Brahmastra"), ("SUDARSHAN", "BRAHMASTRA"), ("Nifty", "Bank Nifty") },
        ["Pinaka"] = new[] { ("Trishul", "Pinaka"), ("TRISHUL", "PINAKA"), ("Nifty", "Bank Nifty") },
    };

    private static string Retitle(string section, string text)
    {
        if (!TextRenames.TryGetValue(section, out var map)) return text;
        foreach (var (from, to) in map) text = text.Replace(from, to);
        return text;
    }

    public static async Task SeedAsync(
        IDbContextFactory<NiftyBotDbContext> factory,
        IReadOnlyList<(string Section, object Options)> sections,
        ILogger logger, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlRawAsync(CreateTableSql, ct);

        // 0) Old "Strategy" / "EmaCross" rows -> new section / key (value copied; the old rows are deleted below).
        {
            var all = await db.AppSettings.ToListAsync(ct);
            var byKey = all.ToDictionary(a => a.Section + ":" + a.Key, StringComparer.OrdinalIgnoreCase);
            var copied = 0;
            foreach (var (oldKey, newKeys) in KeyRenames)
            {
                if (!byKey.TryGetValue(oldKey, out var old)) continue;
                foreach (var newKey in newKeys)
                {
                    if (byKey.ContainsKey(newKey)) continue;
                    var parts = newKey.Split(':', 2);
                    var copy = new AppSettingEntity
                    {
                        Section = parts[0],
                        Key = parts[1],
                        Value = old.Value,
                        ValueType = old.ValueType,
                        IsSecret = old.IsSecret,
                        RequiresRestart = old.RequiresRestart,
                        GroupName = old.GroupName,
                        SortOrder = old.SortOrder,
                        Description = old.Description,
                        UpdatedAt = old.UpdatedAt
                    };
                    db.AppSettings.Add(copy);
                    byKey[newKey] = copy;
                    copied++;
                }
            }
            if (copied > 0)
            {
                await db.SaveChangesAsync(ct);
                logger.LogInformation("Settings: moved {Count} value(s) from the old Strategy / EmaCross sections to Global and the strategy sections.", copied);
            }
        }

        var existing = await db.AppSettings
            .Select(a => a.Section + ":" + a.Key)
            .ToListAsync(ct);
        var known = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        // Rows left behind by settings that no longer exist (the whole BankNifty section, AdxRisingFilter): delete them so the
        // Settings page doesn't show controls that do nothing.
        var obsolete = ObsoleteRows.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = (await db.AppSettings.ToListAsync(ct))
            .Where(a => obsolete.Contains(a.Section + ":" + a.Key) || ObsoleteSections.Contains(a.Section)).ToList();
        if (stale.Count > 0)
        {
            db.AppSettings.RemoveRange(stale);
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Settings: removed {Count} obsolete row(s).", stale.Count);
        }

        // Keep the text of existing rows in step with the code (group, description, restart flag, order); the VALUE is never touched.
        var rows = (await db.AppSettings.ToListAsync(ct)).ToDictionary(a => a.Section + ":" + a.Key, StringComparer.OrdinalIgnoreCase);
        var synced = 0;

        var added = 0;
        var order = 0;
        foreach (var (section, instance) in sections)
        {
            foreach (var prop in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite) continue;
                var type = TypeName(prop.PropertyType);
                if (type is null) continue;

                order++;
                var meta = prop.GetCustomAttribute<SettingAttribute>();
                var group = meta is null ? "General" : Retitle(section, meta.Group);
                var description = meta is null ? string.Empty : Retitle(section, meta.Description);
                if (known.Contains($"{section}:{prop.Name}"))
                {
                    if (meta is not null && rows.TryGetValue($"{section}:{prop.Name}", out var row)
                        && (row.GroupName != group || row.Description != description || row.RequiresRestart != meta.RestartRequired))
                    {
                        row.GroupName = group;
                        row.Description = description;
                        row.RequiresRestart = meta.RestartRequired;
                        synced++;
                    }
                    continue;
                }

                db.AppSettings.Add(new AppSettingEntity
                {
                    Section = section,
                    Key = prop.Name,
                    Value = Format(prop.GetValue(instance)),
                    ValueType = type,
                    IsSecret = meta?.Secret ?? false,
                    RequiresRestart = meta?.RestartRequired ?? false,
                    GroupName = group,
                    SortOrder = order,
                    Description = description,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                added++;
            }
        }

        if (added > 0 || synced > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Settings: seeded {Added} new row(s), refreshed the text of {Synced} existing row(s).", added, synced);
        }
    }

    private static string? TypeName(Type t)
    {
        if (t == typeof(string)) return "string";
        if (t == typeof(int)) return "int";
        if (t == typeof(double)) return "double";
        if (t == typeof(bool)) return "bool";
        return null;
    }

    private static string? Format(object? v) => v switch
    {
        null => string.Empty,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString()
    };
}
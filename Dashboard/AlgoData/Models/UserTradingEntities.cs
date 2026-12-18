namespace AlgoData.Models;

/// <summary>One user's choice for one strategy. No row = the default (on, 1 lot). Table `UserStrategyPrefs`.</summary>
public sealed class UserStrategyPrefEntity
{
    public int UserId { get; set; }
    public StrategyType Strategy { get; set; }
    public bool Enabled { get; set; } = true;
    public int Lots { get; set; } = 1;
}

/// <summary>Per-user risk setting. Table `UserTradeSettings`.</summary>
public sealed class UserTradeSettingEntity
{
    public int UserId { get; set; }
    /// <summary>Stop opening and close this user's open trades once the day's loss reaches this many rupees. Null = no limit.</summary>
    public decimal? DailyLossLimit { get; set; }
    /// <summary>Telegram chat id that gets this user's trade alerts and broker-login reminders. Null/empty = none.</summary>
    public string? TelegramChatId { get; set; }
}

public static class TradeLimits
{
    public const int MaxLotsPerTrade = 10;
}
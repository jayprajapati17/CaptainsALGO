namespace AlgoWorker.Configuration;

public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    [Setting("Alerts", "Master switch for Telegram alerts. Off = nothing is sent to Telegram (signals are still written to the signal log file). Takes effect immediately.")]
    public bool AlertsEnabled { get; set; } = true;
    [Setting("General", "Telegram bot token from @BotFather.", RestartRequired = true, Secret = true)]
    public string BotToken { get; set; } = string.Empty;
    [Setting("General", "Chat / channel id the alerts are sent to.")]
    public string ChatId { get; set; } = string.Empty;
}

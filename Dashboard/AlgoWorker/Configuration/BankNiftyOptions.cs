namespace AlgoWorker.Configuration;

/// <summary>
/// Settings that belong to Bank Nifty as an index (config section "BankNifty"): lot size, strike spacing, the entry window and
/// the monthly-expiry / premium rule that picks the option for every Bank Nifty strategy. The strategies' own numbers live in
/// their own sections (Achala, Garuda, Kalki, Gandiva, Brahmastra).
/// </summary>
public sealed class BankNiftyOptions
{
    public const string SectionName = "BankNifty";
    private const string G = "Bank Nifty · common";
    private const string P = "Bank Nifty · option choice";

    [Setting(G, "Run the Bank Nifty strategies at all (restart needed). Off = only Nifty trades.", RestartRequired = true)]
    public bool Enabled { get; set; } = true;

    [Setting(G, "Bank Nifty lot size (used for every Bank Nifty trade's P&L).")]
    public int LotSize { get; set; } = 30;

    [Setting(G, "Strike spacing of Bank Nifty options (100).")]
    public int StrikeStepPoints { get; set; } = 100;

    [Setting(G, "No Bank Nifty entry before this time (HH:mm, IST).")]
    public string EntryStartTime { get; set; } = "09:20";

    [Setting(G, "No Bank Nifty entry at or after this time (HH:mm, IST). Open trades are not affected.")]
    public string EntryEndTime { get; set; } = "15:15";

    // --- monthly expiry: which expiry and which premium ---
    [Setting(P, "Up to this day of the month (and from the expiry day on, for the next month's expiry) the option is picked in the FIRST-HALF premium band; after it, in the SECOND-HALF band until the day before expiry.")]
    public int FirstHalfUntilDay { get; set; } = 15;

    [Setting(P, "First-half band: lowest premium accepted.")]
    public double FirstHalfPremiumMin { get; set; } = 450;

    [Setting(P, "First-half band: highest premium accepted.")]
    public double FirstHalfPremiumMax { get; set; } = 550;

    [Setting(P, "First-half band: premium to aim for (the strike closest to it inside the band is chosen).")]
    public double FirstHalfPremiumTarget { get; set; } = 500;

    [Setting(P, "Second-half band (16th to the day before expiry): lowest premium accepted.")]
    public double SecondHalfPremiumMin { get; set; } = 250;

    [Setting(P, "Second-half band: highest premium accepted.")]
    public double SecondHalfPremiumMax { get; set; } = 300;

    [Setting(P, "Second-half band: premium to aim for.")]
    public double SecondHalfPremiumTarget { get; set; } = 275;

    [Setting(P, "When no strike falls inside the band, the strike closest to the target is still taken if it is within this many premium points of the band; otherwise the signal is skipped. 0 = never go outside the band.")]
    public double OutsideBandTolerance { get; set; } = 25;
}

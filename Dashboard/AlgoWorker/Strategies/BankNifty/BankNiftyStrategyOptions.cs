using AlgoWorker.Strategies.Dhruva;
using AlgoWorker.Strategies.Mahayog;
using AlgoWorker.Strategies.Prajna;
using AlgoWorker.Strategies.Sudarshan;
using AlgoWorker.Strategies.Trishul;
using AlgoWorker.Strategies.Vajra;

namespace AlgoWorker.Strategies.BankNifty;

// The five Bank Nifty strategies are the Nifty strategies run on the Bank Nifty index, each with its OWN settings section (so the
// Settings page has a Nifty tab and a Bank Nifty tab). They inherit every setting; only the defaults below differ. The option itself
// is chosen by the Bank Nifty premium rule (see BankNiftyOptions), so the Nifty-only premium / ITM-depth settings are unused here.

/// <summary>ACHALA = EMA 21/50 (15 min) on Bank Nifty. Same as DHRUVA.</summary>
public sealed class AchalaOptions : DhruvaOptions
{
    public new const string SectionName = "Achala";
}

/// <summary>GARUDA = EMA 9/21 (15 min) on Bank Nifty. Same as PRAJNA.</summary>
public sealed class GarudaOptions : PrajnaOptions
{
    public new const string SectionName = "Garuda";
    public GarudaOptions() { RollWhenDaysToExpiryAtMost = 1; }
}

/// <summary>KALKI = EMA 9/21 (1 hour) on Bank Nifty. Same as MAHAYOG.</summary>
public sealed class KalkiOptions : MahayogOptions
{
    public new const string SectionName = "Kalki";
    public KalkiOptions() { RollWhenDaysToExpiryAtMost = 1; }
}

/// <summary>GANDIVA = Opening Range Breakout on Bank Nifty: SL 30-40 option points, trailing every 10 points.</summary>
public sealed class GandivaOptions : VajraOptions
{
    public new const string SectionName = "Gandiva";
    public GandivaOptions()
    {
        SlMinRiskPoints = 30;
        SlMaxRiskPoints = 40;
        TrailStepPoints = 10;
    }
}

/// <summary>BRAHMASTRA = Liquidity Sweep (CE) on Bank Nifty: initial trailing 40, step 10, target 50.</summary>
public sealed class BrahmastraOptions : SudarshanOptions
{
    public new const string SectionName = "Brahmastra";
    public BrahmastraOptions()
    {
        TrailingInitialRiskPoints = 40;
        TrailingStepPoints = 10;
        TrailingStepSlPoints = 10;
        TrailingTargetPoints = 50;
        TrailingTargetLockPoints = 20;
        TrailingPostStepPoints = 0;
        TrailingPostStepSlPoints = 0;
    }
}

/// <summary>PINAKA = EMA 9 + MACD + RSI on Bank Nifty (5-min). Same rules as TRISHUL; the option is chosen by the Bank Nifty premium rule and entries follow its 09:20-15:15 window.</summary>
public sealed class PinakaOptions : TrishulOptions
{
    public new const string SectionName = "Pinaka";
}
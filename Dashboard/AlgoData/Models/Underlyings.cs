namespace AlgoData.Models;

/// <summary>
/// The underlying keys stored in Positions.Underlying / SignalLog.Underlying and sent over SignalR.
/// One place for the strings, so a typo can never silently split rows.
/// </summary>
public static class Underlyings
{
    public const string Nifty50 = "NIFTY50";
    public const string BankNifty = "BANKNIFTY";

    /// <summary>Contract size of one lot, used to size each user's copy of a trade (lots x this). Change here if the exchange revises it.</summary>
    public static int LotSize(string underlying) => underlying == BankNifty ? 30 : 65;
}

/// <summary>Shared "filter by underlying" step, so every query spells it the same way.</summary>
public static class UnderlyingQueryExtensions
{
    /// <summary>Null or empty underlying means "all instruments".</summary>
    public static IQueryable<PositionEntity> ForUnderlying(this IQueryable<PositionEntity> query, string? underlying) =>
        string.IsNullOrEmpty(underlying) ? query : query.Where(p => p.Underlying == underlying);

    public static IQueryable<SignalLogEntity> ForUnderlying(this IQueryable<SignalLogEntity> query, string? underlying) =>
        string.IsNullOrEmpty(underlying) ? query : query.Where(s => s.Underlying == underlying);
}
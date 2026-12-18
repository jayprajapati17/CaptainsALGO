namespace AlgoData.Models;

/// <summary>
/// A user's own broker login (Upstox, Zerodha or Dhan). Table `BrokerAccounts`.
/// The API secret and the access token are stored encrypted (ASP.NET Data Protection) and are never shown again.
/// This is separate from the market-data feed, which keeps using the Worker's own Upstox token.
/// </summary>
public sealed class BrokerAccountEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }

    /// <summary>Upstox | Zerodha | Dhan</summary>
    public string BrokerType { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;

    /// <summary>Dhan client id (optional, for display).</summary>
    public string ClientCode { get; set; } = string.Empty;

    public string ApiKeyEnc { get; set; } = string.Empty;
    public string ApiSecretEnc { get; set; } = string.Empty;

    /// <summary>Upstox: must match the redirect URL registered in the Upstox app exactly.</summary>
    public string RedirectUri { get; set; } = string.Empty;

    public string TokenEnc { get; set; } = string.Empty;
    public DateTimeOffset? TokenIssuedAt { get; set; }
    public DateTimeOffset? TokenExpiresAt { get; set; }

    public DateTimeOffset? LastCheckAt { get; set; }
    public string LastMessage { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
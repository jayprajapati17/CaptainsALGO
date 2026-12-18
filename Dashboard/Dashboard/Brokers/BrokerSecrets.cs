using Microsoft.AspNetCore.DataProtection;

namespace Dashboard.Brokers;

/// <summary>Encrypts broker API secrets and tokens before they go to the database (ASP.NET Data Protection).</summary>
public sealed class BrokerSecrets
{
    private readonly IDataProtector _p;
    public BrokerSecrets(IDataProtectionProvider provider) => _p = provider.CreateProtector("Dashboard.BrokerAccounts.v1");

    public string Protect(string plain) => string.IsNullOrEmpty(plain) ? "" : _p.Protect(plain);

    /// <summary>Returns "" when the value is empty or cannot be decrypted (e.g. the key folder was lost).</summary>
    public string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try { return _p.Unprotect(cipher); } catch { return ""; }
    }
}
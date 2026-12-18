using System.Security.Cryptography;
using System.Text;

namespace AlgoData.Models;

/// <summary>
/// A short signed pass the Dashboard hands to a logged-in browser so the Worker's SignalR hub knows whose positions to push.
/// Format: base64url("userId|isOwner|expiryUnix") + "." + base64url(HMAC-SHA256 of that text, keyed with NiftyBot:ServiceKey).
/// </summary>
public static class HubTicket
{
    public sealed record Claims(int UserId, bool IsOwner);

    public static string Create(string key, int userId, bool isOwner, TimeSpan lifetime)
    {
        var payload = $"{userId}|{(isOwner ? 1 : 0)}|{DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds()}";
        var body = Encoding.UTF8.GetBytes(payload);
        return B64(body) + "." + B64(Sign(key, body));
    }

    public static Claims? Validate(string key, string? ticket)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ticket) || string.IsNullOrEmpty(key)) return null;
            var parts = ticket.Split('.');
            if (parts.Length != 2) return null;
            var body = FromB64(parts[0]); var sig = FromB64(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(sig, Sign(key, body))) return null;
            var f = Encoding.UTF8.GetString(body).Split('|');
            if (f.Length != 3 || !int.TryParse(f[0], out var uid) || !long.TryParse(f[2], out var exp)) return null;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return null;
            return new Claims(uid, f[1] == "1");
        }
        catch { return null; }
    }

    private static byte[] Sign(string key, byte[] body) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), body);
    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromB64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dashboard.Brokers;

public static class BrokerTypes
{
    public const string Upstox = "Upstox", Zerodha = "Zerodha", Dhan = "Dhan";
    public static readonly string[] All = { Upstox, Zerodha, Dhan };
    public static bool IsValid(string? t) => All.Contains(t ?? "");
}

public sealed record ConnectResult(bool Ok, string Message, string Token = "", DateTimeOffset? ExpiresAt = null);

/// <summary>Login URL, code-to-token exchange and token check for each broker. Paper trading only for now: nothing here places an order.</summary>
public sealed class BrokerConnectors
{
    private static readonly TimeZoneInfo Ist = FindIst();
    private readonly IHttpClientFactory _http;
    public BrokerConnectors(IHttpClientFactory http) => _http = http;

    private static TimeZoneInfo FindIst()
    {
        foreach (var id in new[] { "Asia/Kolkata", "India Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST");
    }

    /// <summary>The next occurrence of hh:mm India time after now.</summary>
    public static DateTimeOffset NextIst(int hour, int minute, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Ist);
        var t = new DateTimeOffset(local.Year, local.Month, local.Day, hour, minute, 0, local.Offset);
        if (t <= local) t = t.AddDays(1);
        return t;
    }

    /// <summary>Where to send the browser to log in. Null for Dhan (token is pasted).</summary>
    public static string? LoginUrl(string brokerType, string apiKey, string redirectUri, string state) => brokerType switch
    {
        BrokerTypes.Upstox => "https://api.upstox.com/v2/login/authorization/dialog?response_type=code"
            + $"&client_id={Uri.EscapeDataString(apiKey)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}",
        // Zerodha sends the user to the redirect URL registered in the Kite console; redirect_params is echoed back to it.
        BrokerTypes.Zerodha => $"https://kite.zerodha.com/connect/login?v=3&api_key={Uri.EscapeDataString(apiKey)}"
            + $"&redirect_params={Uri.EscapeDataString("state=" + state)}",
        _ => null
    };

    public async Task<ConnectResult> ExchangeAsync(string brokerType, string apiKey, string apiSecret, string redirectUri, string codeOrRequestToken, CancellationToken ct)
    {
        try
        {
            var http = _http.CreateClient("Broker");
            var now = DateTimeOffset.UtcNow;
            if (brokerType == BrokerTypes.Upstox)
            {
                var resp = await http.PostAsync("https://api.upstox.com/v2/login/authorization/token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = codeOrRequestToken,
                    ["client_id"] = apiKey,
                    ["client_secret"] = apiSecret,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code"
                }), ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) return new(false, $"Upstox refused the login ({(int)resp.StatusCode}). Check API key, secret and the redirect URL.");
                var token = JsonDocument.Parse(body).RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
                return string.IsNullOrEmpty(token) ? new(false, "Upstox did not return a token.") : new(true, "Connected.", token, NextIst(3, 30, now));
            }
            if (brokerType == BrokerTypes.Zerodha)
            {
                var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey + codeOrRequestToken + apiSecret))).ToLowerInvariant();
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.kite.trade/session/token")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["api_key"] = apiKey, ["request_token"] = codeOrRequestToken, ["checksum"] = checksum })
                };
                req.Headers.Add("X-Kite-Version", "3");
                var resp = await http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) return new(false, $"Zerodha refused the login ({(int)resp.StatusCode}). Check API key and secret.");
                var data = JsonDocument.Parse(body).RootElement.GetProperty("data");
                var token = data.TryGetProperty("access_token", out var t) ? t.GetString() : null;
                return string.IsNullOrEmpty(token) ? new(false, "Zerodha did not return a token.") : new(true, "Connected.", token, NextIst(6, 0, now));
            }
            return new(false, "This broker uses a pasted token.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return new(false, "Could not reach the broker or read its answer: " + ex.GetType().Name);
        }
    }

    /// <summary>Checks a stored token. Ok=false only when the broker clearly rejects it; an unclear answer is reported but not treated as a failure.</summary>
    public async Task<ConnectResult> CheckAsync(string brokerType, string apiKey, string token, CancellationToken ct)
    {
        try
        {
            var http = _http.CreateClient("Broker");
            HttpRequestMessage req;
            switch (brokerType)
            {
                case BrokerTypes.Upstox:
                    req = new(HttpMethod.Get, "https://api.upstox.com/v2/user/profile");
                    req.Headers.Add("Authorization", "Bearer " + token); req.Headers.Add("Accept", "application/json"); break;
                case BrokerTypes.Zerodha:
                    req = new(HttpMethod.Get, "https://api.kite.trade/user/profile");
                    req.Headers.Add("X-Kite-Version", "3"); req.Headers.Add("Authorization", $"token {apiKey}:{token}"); break;
                default:
                    req = new(HttpMethod.Get, "https://api.dhan.co/v2/profile");
                    req.Headers.Add("access-token", token); break;
            }
            using (req)
            {
                var resp = await http.SendAsync(req, ct);
                var code = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    DateTimeOffset? exp = null;
                    if (brokerType == BrokerTypes.Dhan)
                    {
                        try
                        {
                            var root = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement;
                            if (root.TryGetProperty("tokenValidity", out var v) && v.ValueKind == JsonValueKind.String
                                && DateTime.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
                                exp = new DateTimeOffset(dt, Ist.GetUtcOffset(dt));
                        }
                        catch { }
                    }
                    return new(true, "Token is valid.", token, exp);
                }
                if (code is 401 or 403) return new(false, "The broker rejected the token. Connect again.");
                return new(true, $"Saved, but the check was not conclusive (HTTP {code}).", token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(true, "Saved, but the broker could not be reached to check.", token);
        }
    }
}
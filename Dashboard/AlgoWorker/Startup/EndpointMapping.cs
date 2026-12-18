using AlgoWorker.Strategies.Shared.Ema9x21;
using AlgoData.Models;
using AlgoWorker.Configuration;
using AlgoWorker.Hubs;
using AlgoWorker.Services;
using AlgoWorker.Services.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Startup;

/// <summary>
/// Every HTTP endpoint the Worker serves, grouped by purpose. The Dashboard's C# backend calls the command / settings /
/// telegram / token endpoints server-to-server (no CORS needed); the browser only talks to the SignalR hub and, for
/// "Generate token", navigates to /auth/upstox/authorize.
/// </summary>
public static class EndpointMapping
{
    public static WebApplication MapWorkerEndpoints(this WebApplication app, DbConfigurationSource? dbConfigSource)
    {
        app.MapHub<PositionHub>("/hubs/positions");
        app.MapPositionEndpoints();
        app.MapGet("/api/option-chain", (OptionChainService chain) => chain.Latest is { } snapshot ? Results.Ok(snapshot) : Results.NoContent());
        app.MapUpstoxAuthEndpoints();
        app.MapTelegramEndpoints();
        app.MapSettingsEndpoints(dbConfigSource);
        app.MapHealthEndpoint();
        return app;
    }

    // ---- Command API: manual close + open-position snapshot ----
    private static void MapPositionEndpoints(this WebApplication app)
    {
        app.MapPost("/api/positions/{id:int}/close", async (int id, IEnumerable<IStrategy> strategies, CancellationToken ct) =>
        {
            foreach (var strategy in strategies)
                if (await strategy.ForceCloseAsync(id, ct))
                    return Results.Ok(new { closed = true, strategy = strategy.Name });

            return Results.NotFound(new { closed = false, message = $"No OPEN position found with Id {id}." });
        });

        // A user closing their OWN copy of a trade (paper): closed at its last premium. The Dashboard (service key) says who is asking.
        app.MapPost("/api/user-positions/{id:int}/close", async (int id, int userId, AlgoWorker.Services.MultiUser.UserTradeMirror mirror, IHubContext<PositionHub> hub, CancellationToken ct) =>
        {
            var row = await mirror.CloseChildAsync(id, userId, "Closed manually", ct);
            if (row is null) return Results.NotFound(new { closed = false, message = $"No OPEN position {id} found for this user." });
            await mirror.PushChildAsync(hub, row);
            return Results.Ok(new { closed = true });
        });

        // "Send test" on My trading: a test message to the user's saved Telegram chat id.
        app.MapPost("/api/user-telegram/test", async (int userId, AlgoWorker.Services.MultiUser.UserNotifier notifier) =>
        {
            var (ok, message) = await notifier.TestAsync(userId);
            return Results.Ok(new { ok, message });
        });

        app.MapGet("/api/positions/open", (IEnumerable<IStrategy> strategies) =>
            Results.Ok(strategies.SelectMany(s => s.GetOpenPositionsSnapshot())));
    }

    // ---- Upstox OAuth: "Generate token" opens /authorize in a new tab; login/OTP happens at Upstox, which redirects to /callback ----
    private static void MapUpstoxAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/auth/upstox/authorize", (IOptions<UpstoxOptions> upstoxOptions) =>
        {
            var opts = upstoxOptions.Value;
            var url =
                $"{opts.LoginAuthorizeUrl}?response_type=code" +
                $"&client_id={Uri.EscapeDataString(opts.ApiKey)}" +
                $"&redirect_uri={Uri.EscapeDataString(opts.RedirectUri)}";
            return Results.Redirect(url);
        });

        app.MapGet("/auth/upstox/callback", async (
            string? code,
            string? error,
            IHttpClientFactory httpClientFactory,
            IOptions<UpstoxOptions> upstoxOptions,
            ITokenRepository tokenRepository,
            IHubContext<PositionHub> hub,   // so the Dashboard's token widget flips instantly, no polling
            WorkerRestarter restarter,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            const string htmlContentType = "text/html";

            if (error is not null || string.IsNullOrWhiteSpace(code))
            {
                logger.LogWarning("Upstox OAuth callback returned an error or no code (error={Error}).", error);
                return Results.Content("<html><body><h2>Login failed. Please close this tab and try again.</h2></body></html>", htmlContentType);
            }

            var opts = upstoxOptions.Value;
            var http = httpClientFactory.CreateClient();

            var tokenRequestBody = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = opts.ApiKey,
                ["client_secret"] = opts.ApiSecret,
                ["redirect_uri"] = opts.RedirectUri,
                ["grant_type"] = "authorization_code"
            });

            using var tokenResponse = await http.PostAsync(opts.LoginTokenUrl, tokenRequestBody, ct);
            var tokenBody = await tokenResponse.Content.ReadAsStringAsync(ct);

            if (!tokenResponse.IsSuccessStatusCode)
            {
                logger.LogError("Upstox token exchange failed ({Status}): {Body}", (int)tokenResponse.StatusCode, tokenBody);
                return Results.Content("<html><body><h2>Token exchange failed. Check the Worker's logs.</h2></body></html>", htmlContentType);
            }

            using var doc = System.Text.Json.JsonDocument.Parse(tokenBody);
            var accessToken = doc.RootElement.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                logger.LogError("Upstox token exchange succeeded but no access_token was present in the response: {Body}", tokenBody);
                return Results.Content("<html><body><h2>No access token received. Check the Worker's logs.</h2></body></html>", htmlContentType);
            }

            await tokenRepository.SaveTodaysTokenAsync(accessToken, ct);
            logger.LogInformation("Upstox access token generated and saved via the dashboard OAuth flow.");

            TokenCheck.Invalidate();
            var restart = opts.RestartAfterTokenGenerated;

            // Non-fatal if the hub push fails -- the token is already saved; the widget's own 60s poll picks it up anyway.
            try
            {
                await hub.Clients.All.SendAsync("TokenGenerated", new { generatedAt = DateTimeOffset.UtcNow, restarting = restart }, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to broadcast TokenGenerated -- the Dashboard will still pick it up on its next status poll.");
            }

            // Restart so the feed, candle seeding and strategies all start with the new token. Open trades are restored from the DB.
            if (restart) restarter.RestartSoon();

            return Results.Content(
                "<html><body><h2>Token generated successfully." + (restart ? " The Worker is restarting now." : "") +
                " You can close this tab and return to the dashboard.</h2></body></html>",
                htmlContentType);
        });

        // state: "ok" (today's token accepted by Upstox) | "missing" (no token for today) | "expired" (a token exists but Upstox rejects it) | "unknown" (could not reach Upstox)
        app.MapGet("/api/token/status", async (ITokenRepository tokenRepository, UpstoxRestClient upstox, IOptions<UpstoxOptions> upstoxOptions, CancellationToken ct) =>
        {
            var entity = await tokenRepository.GetTodaysTokenEntityAsync(ct);
            var hasToken = entity is not null || !string.IsNullOrWhiteSpace(upstoxOptions.Value.AccessToken);
            var state = hasToken ? await TokenCheck.StateAsync(upstox, ct) : "missing";
            return Results.Ok(new
            {
                state,
                generated = entity is not null,
                generatedAt = entity?.GeneratedAt,
                startedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()
            });
        });
    }

    /// <summary>Asks Upstox whether the current token is accepted. Cached for 30 s so the Dashboard's polling never hammers Upstox.</summary>
    private static class TokenCheck
    {
        private static string? _state;
        private static DateTime _at;

        public static void Invalidate() => _state = null;

        public static async Task<string> StateAsync(UpstoxRestClient upstox, CancellationToken ct)
        {
            if (_state is not null && DateTime.UtcNow - _at < TimeSpan.FromSeconds(30)) return _state;
            string state;
            try
            {
                await upstox.GetMarketStatusAsync(ct);
                state = "ok";
            }
            catch (UnauthorizedTokenException) { state = "expired"; }
            catch { state = "unknown"; }
            _state = state;
            _at = DateTime.UtcNow;
            return state;
        }
    }

    // ---- Settings page "Send test message": sends one message to the configured chat and reports the real result ----
    private static void MapTelegramEndpoints(this WebApplication app)
    {
        app.MapPost("/api/telegram/test", async (TelegramAlertService telegram, CancellationToken ct) =>
        {
            var (ok, error) = await telegram.SendTestAsync(ct);
            if (ok) return Results.Ok(new { sent = true });
            return Results.Json(new { sent = false, error }, statusCode: 502);
        });
    }

    // ---- The Dashboard saved rows into AppSettings: re-read the table and push the values into the live options ----
    private static void MapSettingsEndpoints(this WebApplication app, DbConfigurationSource? dbConfigSource)
    {
        app.MapPost("/api/settings/reload", (IServiceProvider sp, IConfiguration config, ILogger<Program> logger) =>
        {
            if (dbConfigSource?.Provider is null)
                return Results.Problem("DB-backed settings are not available (NiftyBot:ConnectionString missing).");

            dbConfigSource.Provider.Reload();
            StartupTasks.RebindOptions(sp, config);
            logger.LogInformation("Settings reloaded from the AppSettings table (triggered by the Dashboard).");
            return Results.Ok(new { reloaded = true });
        });
    }

    // ---- /health: is the feed alive? 200 = ok, 503 = something is wrong while the market should be open ----
    private static void MapHealthEndpoint(this WebApplication app)
    {
        app.MapGet("/health", async (
            UpstoxWebSocketClient feed, MarketHoursService marketHours, ITokenRepository tokens,
            IOptions<UpstoxOptions> upstox, IEnumerable<IndexPipeline> pipelines, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var marketShouldBeOpen = marketHours.IsWithinConfiguredWindow(now);

            var token = await tokens.GetTodaysTokenEntityAsync(ct);

            IndexHealth Index(string name, string key)
            {
                var at = feed.LastTickAt(key);
                return new IndexHealth(name, key, at, at is null ? null : Math.Round((now - at.Value).TotalSeconds, 1));
            }

            var indices = pipelines.Select(p => Index(p.Profile.Name, p.Profile.UnderlyingKey)).ToList();

            // "Stale" = no tick for 2 minutes while the market should be open (an index ticks several times a second).
            var stale = indices.Any(i => i.AgeSeconds is null || i.AgeSeconds > 120);

            var problems = new List<string>();
            if (marketShouldBeOpen && token is null) problems.Add("no Upstox token for today");
            if (marketShouldBeOpen && !feed.IsConnected) problems.Add("WebSocket not connected");
            if (marketShouldBeOpen && feed.IsConnected && stale) problems.Add("no recent index tick");

            var body = new
            {
                status = problems.Count == 0 ? "ok" : "degraded",
                problems,
                time = now,
                marketShouldBeOpen,
                token = new { generated = token is not null, generatedAt = token?.GeneratedAt },
                feed = new { connected = feed.IsConnected, subscribed = feed.SubscribedCount, indices }
            };
            return problems.Count == 0 ? Results.Ok(body) : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
        });
    }

    private sealed record IndexHealth(string Name, string InstrumentKey, DateTimeOffset? LastTickAt, double? AgeSeconds);
}
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;

namespace AlgoWorker.Startup;

/// <summary>
/// Protects the Worker's command API (exit a position, settings reload, Telegram test, option chain): the Dashboard's server sends the shared
/// key in the X-Worker-Key header. Set the SAME value in NiftyBot:ServiceKey in both appsettings files.
/// Left open on purpose, because the browser calls them directly: the SignalR hub (/hubs/), the Upstox login redirect (/auth/upstox/),
/// /api/token/status and /health. With no key configured the check is off and a warning is logged at start.
/// </summary>
public static class ServiceKey
{
    public const string HeaderName = "X-Worker-Key";
    private static readonly string[] OpenPrefixes = { "/hubs/", "/auth/upstox/", "/api/token/status", "/health" };

    public static IApplicationBuilder UseServiceKey(this IApplicationBuilder app, IConfiguration config, ILogger logger)
    {
        var key = config["NiftyBot:ServiceKey"];
        if (string.IsNullOrWhiteSpace(key))
        {
            logger.LogWarning("NiftyBot:ServiceKey is not set -- the Worker's command API (exit position, settings reload) is open to anyone who can reach this port.");
            return app;
        }
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        logger.LogInformation("Worker command API is protected by the service key.");

        return app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (HttpMethods.IsOptions(ctx.Request.Method) || OpenPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                await next();
                return;
            }
            var given = SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Request.Headers[HeaderName].ToString()));
            if (CryptographicOperations.FixedTimeEquals(given, expected)) { await next(); return; }

            logger.LogWarning("Rejected {Method} {Path} from {Ip}: missing or wrong service key.", ctx.Request.Method, path, ctx.Connection.RemoteIpAddress);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsync("Service key required.");
        });
    }
}
using AlgoData.Data;
using AlgoData.Models;

namespace Dashboard.Auth;

public sealed class AuditService
{
    private readonly NiftyBotDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<AuditService> _log;

    public AuditService(NiftyBotDbContext db, IHttpContextAccessor http, ILogger<AuditService> log) { _db = db; _http = http; _log = log; }

    public async Task WriteAsync(string action, string detail, int? userId, string email, CancellationToken ct = default)
    {
        try
        {
            _db.AuditLogs.Add(new AuditLogEntity
            {
                At = DateTimeOffset.UtcNow,
                UserId = userId,
                UserEmail = Trunc(email, 200),
                Action = Trunc(action, 60),
                Detail = Trunc(detail, 500),
                Ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString() ?? ""
            });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not write audit entry {Action}.", action);   // never block a login because the audit write failed
        }
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];
}
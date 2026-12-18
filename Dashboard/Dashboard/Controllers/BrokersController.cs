using AlgoData.Data;
using AlgoData.Models;
using Dashboard.Auth;
using Dashboard.Brokers;
using Dashboard.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;

namespace Dashboard.Controllers;

/// <summary>Each user's own broker logins. Secrets are encrypted and never sent back to the browser.</summary>
[Authorize(Policy = Permissions.BrokerSelf)]
public sealed class BrokersController : Controller
{
    private readonly NiftyBotDbContext _db;
    private readonly BrokerSecrets _secrets;
    private readonly BrokerConnectors _conn;
    private readonly AuditService _audit;
    private readonly IMemoryCache _cache;

    public BrokersController(NiftyBotDbContext db, BrokerSecrets secrets, BrokerConnectors conn, AuditService audit, IMemoryCache cache)
    { _db = db; _secrets = secrets; _conn = conn; _audit = audit; _cache = cache; }

    private string DefaultRedirect => $"{Request.Scheme}://{Request.Host}/Brokers/Callback";
    private sealed record Pending(int AccountId, int UserId);

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var me = User.UserId();
        var seeAll = User.Can(Permissions.BrokerAll);
        var rows = await (from b in _db.BrokerAccounts
                          join u in _db.Users on b.UserId equals u.Id
                          where seeAll || b.UserId == me
                          orderby b.UserId != me, u.Email, b.Id
                          select new { b, u.Email }).AsNoTracking().ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var vm = new BrokersViewModel
        {
            DefaultRedirect = DefaultRedirect,
            Message = TempData["BrokerMessage"] as string,
            Error = TempData["BrokerError"] as string,
            Accounts = rows.Select(r => new BrokerRow
            {
                Id = r.b.Id,
                BrokerType = r.b.BrokerType,
                Label = r.b.Label,
                OwnerEmail = r.Email,
                Mine = r.b.UserId == me,
                RedirectUri = r.b.RedirectUri,
                PastedToken = r.b.BrokerType == BrokerTypes.Dhan,
                Status = r.b.TokenExpiresAt is null && string.IsNullOrEmpty(r.b.TokenEnc) ? "Not connected"
                       : r.b.TokenExpiresAt is { } e && e <= now ? "Expired"
                       : r.b.TokenExpiresAt is { } e2 ? "Connected until " + e2.ToLocalTime().ToString("dd MMM HH:mm") : "Connected",
                LastCheckAt = r.b.LastCheckAt,
                LastMessage = r.b.LastMessage
            }).ToList()
        };
        return View(vm);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(string? brokerType, string? label, string? apiKey, string? apiSecret, string? redirectUri, string? clientCode, CancellationToken ct)
    {
        var key = (apiKey ?? "").Trim(); var secret = (apiSecret ?? "").Trim();
        var redirect = string.IsNullOrWhiteSpace(redirectUri) ? DefaultRedirect : redirectUri.Trim();
        string? error = null;
        if (!BrokerTypes.IsValid(brokerType)) error = "Choose a broker.";
        else if (brokerType != BrokerTypes.Dhan && (key.Length == 0 || secret.Length == 0)) error = "API key and API secret are both required.";
        else if (!Uri.TryCreate(redirect, UriKind.Absolute, out var ru) || (ru.Scheme != "http" && ru.Scheme != "https")) error = "Redirect URL must be a full http(s) address.";
        else if ((label ?? "").Length > 100) error = "Label is too long.";
        if (error is null && await _db.BrokerAccounts.AnyAsync(b => b.UserId == User.UserId(), ct))
            error = "You already have a broker account. Each user has one broker; remove it first to use a different one.";
        if (error is not null) { TempData["BrokerError"] = error; return RedirectToAction(nameof(Index)); }

        var acc = new BrokerAccountEntity
        {
            UserId = User.UserId() ?? 0,
            BrokerType = brokerType!,
            Label = string.IsNullOrWhiteSpace(label) ? brokerType! : label.Trim(),
            ClientCode = (clientCode ?? "").Trim(),
            ApiKeyEnc = _secrets.Protect(key),
            ApiSecretEnc = _secrets.Protect(secret),
            RedirectUri = redirect,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.BrokerAccounts.Add(acc);
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("Broker.Added", $"{acc.BrokerType} '{acc.Label}' (#{acc.Id})", User.UserId(), User.Email(), ct);
        TempData["BrokerMessage"] = brokerType == BrokerTypes.Dhan ? "Added. Paste your Dhan access token to connect." : "Added. Press Connect to log in at the broker.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Sends the browser to the broker's login page.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Connect(int id, CancellationToken ct)
    {
        var acc = await MineAsync(id, ct);
        if (acc is null) return NotFound();
        var url = acc.BrokerType == BrokerTypes.Dhan ? null : BrokerConnectors.LoginUrl(acc.BrokerType, _secrets.Unprotect(acc.ApiKeyEnc), acc.RedirectUri, NewState(acc));
        if (url is null) { TempData["BrokerError"] = "Dhan uses a pasted access token. Use the token box on that row."; return RedirectToAction(nameof(Index)); }
        return Redirect(url);
    }

    private string NewState(BrokerAccountEntity acc)
    {
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _cache.Set("brk:" + state, new Pending(acc.Id, acc.UserId), TimeSpan.FromMinutes(10));
        return state;
    }

    /// <summary>The broker sends the user back here with a code (Upstox) or request_token (Zerodha) and our state value.</summary>
    [HttpGet]
    public async Task<IActionResult> Callback(string? state, string? code, string? request_token, string? status, string? error, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(state) || !_cache.TryGetValue("brk:" + state, out Pending? p) || p is null || p.UserId != User.UserId())
        { TempData["BrokerError"] = "This login link has expired or is not yours. Press Connect again."; return RedirectToAction(nameof(Index)); }
        _cache.Remove("brk:" + state);   // one use only

        var acc = await MineAsync(p.AccountId, ct);
        if (acc is null) return NotFound();
        var token = !string.IsNullOrEmpty(request_token) ? request_token : code;
        if (!string.IsNullOrEmpty(error) || (status is not null && status != "success") || string.IsNullOrEmpty(token))
            return await FailAsync(acc, "The broker login was cancelled or failed.", ct);

        var r = await _conn.ExchangeAsync(acc.BrokerType, _secrets.Unprotect(acc.ApiKeyEnc), _secrets.Unprotect(acc.ApiSecretEnc), acc.RedirectUri, token, ct);
        if (!r.Ok) return await FailAsync(acc, r.Message, ct);
        await SaveTokenAsync(acc, r, ct);
        await _audit.WriteAsync("Broker.Connected", $"{acc.BrokerType} '{acc.Label}' (#{acc.Id})", User.UserId(), User.Email(), ct);
        TempData["BrokerMessage"] = $"{acc.Label} connected.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Dhan: save a token generated at web.dhan.co and validate it.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateToken(int id, string? token, CancellationToken ct)
    {
        var acc = await MineAsync(id, ct);
        if (acc is null) return NotFound();
        var t = (token ?? "").Trim();
        if (t.Length < 20 || t.Length > 3000 || t.Any(char.IsWhiteSpace)) return await FailAsync(acc, "That does not look like an access token.", ct);
        var r = await _conn.CheckAsync(acc.BrokerType, _secrets.Unprotect(acc.ApiKeyEnc), t, ct);
        if (!r.Ok) return await FailAsync(acc, r.Message, ct);
        r = r with { ExpiresAt = r.ExpiresAt ?? DateTimeOffset.UtcNow.AddHours(24) };   // Dhan tokens last 24 h
        await SaveTokenAsync(acc, r, ct);
        await _audit.WriteAsync("Broker.Connected", $"{acc.BrokerType} '{acc.Label}' (#{acc.Id}) token pasted", User.UserId(), User.Email(), ct);
        TempData["BrokerMessage"] = $"{acc.Label}: {r.Message}";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Check(int id, CancellationToken ct)
    {
        var acc = await MineAsync(id, ct);
        if (acc is null) return NotFound();
        var token = _secrets.Unprotect(acc.TokenEnc);
        if (token.Length == 0) return await FailAsync(acc, "No token saved yet. Connect first.", ct);
        var r = await _conn.CheckAsync(acc.BrokerType, _secrets.Unprotect(acc.ApiKeyEnc), token, ct);
        acc.LastCheckAt = DateTimeOffset.UtcNow; acc.LastMessage = r.Message;
        if (!r.Ok) { acc.TokenEnc = ""; acc.TokenExpiresAt = null; await _audit.WriteAsync("Broker.CheckFailed", $"{acc.BrokerType} #{acc.Id}: {r.Message}", User.UserId(), User.Email(), ct); }
        else if (r.ExpiresAt is not null) acc.TokenExpiresAt = r.ExpiresAt;
        await _db.SaveChangesAsync(ct);
        TempData[r.Ok ? "BrokerMessage" : "BrokerError"] = $"{acc.Label}: {r.Message}";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(int id, CancellationToken ct)
    {
        var acc = await _db.BrokerAccounts.FirstOrDefaultAsync(b => b.Id == id, ct);
        if (acc is null || (acc.UserId != User.UserId() && !User.Can(Permissions.BrokerAll))) return NotFound();
        _db.BrokerAccounts.Remove(acc);
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("Broker.Removed", $"{acc.BrokerType} '{acc.Label}' (#{acc.Id}) of user {acc.UserId}", User.UserId(), User.Email(), ct);
        TempData["BrokerMessage"] = "Broker account removed.";
        return RedirectToAction(nameof(Index));
    }

    private Task<BrokerAccountEntity?> MineAsync(int id, CancellationToken ct)
    {
        var me = User.UserId();
        return _db.BrokerAccounts.FirstOrDefaultAsync(b => b.Id == id && b.UserId == me, ct);
    }

    private async Task SaveTokenAsync(BrokerAccountEntity acc, ConnectResult r, CancellationToken ct)
    {
        acc.TokenEnc = _secrets.Protect(r.Token);
        acc.TokenIssuedAt = DateTimeOffset.UtcNow; acc.TokenExpiresAt = r.ExpiresAt;
        acc.LastCheckAt = DateTimeOffset.UtcNow; acc.LastMessage = r.Message;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<IActionResult> FailAsync(BrokerAccountEntity acc, string message, CancellationToken ct)
    {
        acc.LastCheckAt = DateTimeOffset.UtcNow; acc.LastMessage = message;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync("Broker.ConnectFailed", $"{acc.BrokerType} #{acc.Id}: {message}", User.UserId(), User.Email(), ct);
        TempData["BrokerError"] = $"{acc.Label}: {message}";
        return RedirectToAction(nameof(Index));
    }
}
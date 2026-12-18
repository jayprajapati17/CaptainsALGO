using AlgoData.Models;
using AlgoWorker.Services.MultiUser;
using Microsoft.AspNetCore.SignalR;

namespace AlgoWorker.Hubs;

/// <summary>
/// Broadcast-only SignalR hub. Market-wide events (spot, PCR, token) go to everyone. Position events are scoped:
/// the Owner's connection joins the "master" group (the strategy's own positions) and every other user joins only their own
/// "u-{id}" group, using the signed ticket the Dashboard gives the browser (query string access_token).
/// With no NiftyBot:ServiceKey configured tickets cannot be checked, so every connection joins "master" (the old behaviour).
/// </summary>
public sealed class PositionHub : Hub
{
    private readonly IConfiguration _config;
    private readonly ILogger<PositionHub> _log;
    public PositionHub(IConfiguration config, ILogger<PositionHub> log) { _config = config; _log = log; }

    public override async Task OnConnectedAsync()
    {
        var key = _config["NiftyBot:ServiceKey"];
        if (string.IsNullOrWhiteSpace(key))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserTradeMirror.MasterGroup);
        }
        else
        {
            var ticket = Context.GetHttpContext()?.Request.Query["access_token"].ToString();
            var claims = HubTicket.Validate(key, ticket);
            if (claims is null) _log.LogDebug("Hub connection without a valid ticket: it receives market data only.");
            else await Groups.AddToGroupAsync(Context.ConnectionId, claims.IsOwner ? UserTradeMirror.MasterGroup : UserTradeMirror.Group(claims.UserId));
        }
        await base.OnConnectedAsync();
    }
}
using Microsoft.AspNetCore.SignalR;

namespace AlgoWorker.Hubs;

/// <summary>
/// The one place that pushes live events to the Dashboard over <see cref="PositionHub"/>. Every tracker and both
/// pipelines used to carry their own copy of this try/catch; a SignalR hiccup must never interrupt trading logic
/// or Telegram alerts, so failures are only logged.
/// </summary>
public static class PositionBroadcast
{
    /// <summary>Set by <see cref="AlgoWorker.Services.MultiUser.UserTradeMirror"/> at start-up; pushes each user's copy to that user's own group.</summary>
    public static AlgoWorker.Services.MultiUser.UserTradeMirror? Mirror { get; set; }

    /// <summary>"PositionChanged": a position opened, updated (premium / stop-loss) or closed.</summary>
    public static async Task PublishAsync(IHubContext<PositionHub> hub, PositionUpdateDto dto, ILogger logger, CancellationToken ct)
    {
        try
        {
            // The master position is the Owner's: only the Owner's connections are in this group. Users get their own copies below.
            await hub.Clients.Group(AlgoWorker.Services.MultiUser.UserTradeMirror.MasterGroup).SendAsync("PositionChanged", dto, ct);
            if (Mirror is not null) await Mirror.FanOutAsync(hub, dto, logger);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to broadcast PositionChanged for PositionId {Id}.", dto.PositionId);
        }
    }

    /// <summary>
    /// "SpotChanged": the index price for the Live page header. Nifty's event has no <c>underlying</c> field (the
    /// Dashboard treats a missing field as Nifty).
    /// </summary>
    public static async Task PublishSpotAsync(IHubContext<PositionHub> hub, decimal price, DateTimeOffset time, string? underlying, ILogger logger)
    {
        try
        {
            if (underlying is null)
                await hub.Clients.All.SendAsync("SpotChanged", new { price, time });
            else
                await hub.Clients.All.SendAsync("SpotChanged", new { price, time, underlying });
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to broadcast SpotChanged ({Underlying}).", underlying ?? "NIFTY50");
        }
    }

    /// <summary>"PcrChanged": the latest put/call ratio of one index (the payload is a <see cref="PcrUpdateDto"/>).</summary>
    public static async Task PublishPcrAsync(IHubContext<PositionHub> hub, PcrUpdateDto dto, ILogger logger)
    {
        try
        {
            await hub.Clients.All.SendAsync("PcrChanged", dto);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to broadcast PcrChanged ({Underlying}).", dto.Underlying);
        }
    }
}
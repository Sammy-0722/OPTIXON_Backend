using Microsoft.AspNetCore.SignalR;

namespace AIManagement.Api.services;

/// <summary>
/// The SignalR endpoint the Next.js app connects to for live traffic data. The server only PUSHES to clients
/// (via IHubContext); the browser never calls into it. On connect, each browser joins its own company's group
/// so it receives only that company's frames, events and status messages.
/// </summary>
public sealed class TrafficHub : Hub
{
    private readonly ILogger<TrafficHub> _log;

    public TrafficHub(ILogger<TrafficHub> log) => _log = log;

    public override async Task OnConnectedAsync()
    {
        string? tenantId;
        try
        {
            // Resolved here, at connect time, while the request's cookie / access_token is still available.
            var tenant = Context.GetHttpContext()?.RequestServices.GetService<ITenantContext>();
            tenantId = tenant?.TenantId;   // null falls back to "default" inside TrafficGroups.For
        }
        catch (InvalidOperationException ex)   // a tenant claim that is present but not a valid company id
        {
            _log.LogWarning(ex, "Traffic hub connection refused: invalid company id in the token");
            Context.Abort();
            return;
        }

        // Same helper the processing service uses when it sends, so the group names always match.
        await Groups.AddToGroupAsync(Context.ConnectionId, TrafficGroups.For(tenantId));
        await base.OnConnectedAsync();
    }
}
using Microsoft.AspNetCore.SignalR;


namespace AIManagement.Api.services;

/// <summary>Pushes traffic messages to every browser connected to TrafficHub (or to one SignalR group).</summary>
public sealed class SignalRTrafficBroadcaster : ITrafficBroadcaster
{
    private readonly IHubContext<TrafficHub> _hub;

    public SignalRTrafficBroadcaster(IHubContext<TrafficHub> hub) => _hub = hub;

    public Task SendAsync(string method, object payload, string? group = null)
    {
        IClientProxy target = string.IsNullOrEmpty(group) ? _hub.Clients.All : _hub.Clients.Group(group);
        return target.SendAsync(method, payload);
    }
}

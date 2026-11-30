using Microsoft.AspNetCore.SignalR;

namespace AIManagement.Api.services;

/// <summary>
/// The SignalR endpoint the Next.js app connects to for live traffic data. It has no methods on purpose:
/// the server only PUSHES to clients (via IHubContext), the browser never calls into it.
/// </summary>
public sealed class TrafficHub : Hub { }

using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

/// <summary>Start/stop the live traffic analysis. Results arrive over SignalR (StreamHub), not in these responses.</summary>
[ApiController]
[Route("api/traffic-detection")]
// [Authorize]   // <- add whatever your face/phone controllers use
public sealed class TrafficDetectionController : ControllerBase
{
    private readonly ITrafficProcessingService _traffic;

    public TrafficDetectionController(ITrafficProcessingService traffic) => _traffic = traffic;

    /// <summary>POST /api/traffic-detection/start. 202 = starting (watch the "TrafficStatus" hub message), 409 = already running.</summary>
    [HttpPost("start")]
    public IActionResult Start([FromBody] StartTrafficRequest request)
    {
        switch (_traffic.TryStart(request, out var error))
        {
            case StartResult.Started: return Accepted(_traffic.GetStatus());
            case StartResult.AlreadyRunning: return Conflict(new { error });
            default: return BadRequest(new { error });
        }
    }

    /// <summary>POST /api/traffic-detection/stop. Returns once the loop has ended (up to 10 s).</summary>
    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken ct) => Ok(await _traffic.StopAnalysisAsync(ct));

    /// <summary>GET /api/traffic-detection/status: current state, frame count and processing fps.</summary>
    [HttpGet("status")]
    public IActionResult Status() => Ok(_traffic.GetStatus());
}

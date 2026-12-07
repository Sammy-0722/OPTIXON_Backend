using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CameraMonitorController : ControllerBase
{
    public record CameraDto(
        string Id,
        string Name,
        string Location,
        string Url,
        List<string>? Modules,
        TrafficSettings? Traffic);

    private readonly CameraStore _store;
    private readonly CameraMonitor _monitor;
    private readonly StreamHub _hub;


    public CameraMonitorController(CameraStore store, CameraMonitor monitor, StreamHub hub)
    {
        _store = store;
        _monitor = monitor;
        _hub = hub;
    }

    // Temporary: the Cameras page pushes its whole list here whenever it changes
    [HttpPost("sync")]
    public IActionResult Sync([FromBody] List<CameraDto> cameras)
    {
        const string tenantId = "default";   // later: from the JWT

        var records = cameras
            .Where(c => Uri.TryCreate(c.Url, UriKind.Absolute, out var u) &&
                        (u.Scheme == "http" || u.Scheme == "https" || u.Scheme == "rtsp"))
            .Select(c =>
            {
                var modules = c.Modules ?? new();
                return new CameraRecord
                {
                    Id = c.Id,
                    TenantId = tenantId,
                    Name = c.Name,
                    Location = c.Location,
                    Url = c.Url,
                    Modules = modules,
                    // only keep traffic settings when the module is ticked
                    Traffic = modules.Contains("traffic") ? (c.Traffic ?? new TrafficSettings()) : null
                };
            })
            .ToList();

        _store.ReplaceForTenant(tenantId, records);
        return Ok(new { saved = records.Count });
    }

    // Open this in the browser to see what the worker is doing
    [HttpGet("status")]
    public IActionResult Status() => Ok(_monitor.States.Values);


    // Includes "shots" (best snapshots, newest first) and the traffic fields
    // (trafficError, trafficVehicles, trafficStats, trafficEvents)
    [HttpGet("{id}/state")]
    public IActionResult State(string id) =>
        _monitor.States.TryGetValue(id, out var s) ? Ok(s) : NotFound();

    // The image of one snapshot card: /api/CameraMonitor/{id}/best?key=face:123
    [HttpGet("{id}/best")]
    public IActionResult Best(string id, [FromQuery] string key)
    {
        if (!_monitor.States.TryGetValue(id, out var s)) return NotFound();
        var jpeg = s.GetShot(key);
        return jpeg != null ? File(jpeg, "image/jpeg") : NotFound();
    }

    // Smooth video: fresh frames from StreamHub, with the worker's latest results painted on top
    // (traffic lanes / zone / vehicles / plates with the hide flags applied, then face / phone boxes)
    [HttpGet("{id}/video")]
    public async Task Video(string id, CancellationToken ct)
    {
        var cam = _store.All().FirstOrDefault(c => c.Id == id);
        if (cam == null) { Response.StatusCode = 404; return; }

        Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (jpeg, _) = await _hub.GetFrameAsync(cam.Url);
                if (jpeg != null)
                {
                    if (_monitor.States.TryGetValue(id, out var s))
                        jpeg = s.Annotate(jpeg);

                    await Response.WriteAsync(
                        $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n", ct);
                    await Response.Body.WriteAsync(jpeg, ct);
                    await Response.WriteAsync("\r\n", ct);
                    await Response.Body.FlushAsync(ct);
                }
                await Task.Delay(80, ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
using AIManagement.Api.Repositories;
using AIManagement.Api.services;
using AIManagement.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

public sealed record ModelPlan(string Key, string Name, string Status, string ActiveUntil);

// TrafficPipeline / TrafficCalibration are hardcoded display details for the traffic card
public sealed record CameraInfo(
    string Name,
    bool Online,
    List<string> Models,
    string? TrafficPipeline = null,
    string? TrafficCalibration = null);

public sealed record TrafficEventItem(string Id, string Kind, int TrackId, double Ts, string Detail);

// Traffic data lives in memory for the current / last analysis session (nothing is stored),
// so these numbers are per session, not per 24 hours.
public sealed record TrafficSummary(
    string State,
    string? Message,
    string? Source,
    DateTimeOffset? StartedAt,
    long FramesProcessed,
    double ProcessingFps,
    int VehiclesLogged,
    int VehiclesNow,
    int Violations,
    int SpeedEvents,
    int LaneEvents,
    int Plates,
    double? AvgSpeed,
    bool HasSnapshot,
    List<TrafficEventItem> RecentEvents,
    int EvidenceCount,
    List<TrafficHourlyCount> Hourly)
{
    public static TrafficSummary Unavailable(string message) =>
        new("unavailable", message, null, null, 0, 0, 0, 0, 0, 0, 0, 0, null, false,
            new List<TrafficEventItem>(), 0, TrafficHourlyTracker.EmptyHours());
}

[ApiController]
[Route("api/[controller]")]
public class DashboardController : ControllerBase
{
    // ---- Hardcoded for now: replace with real data once billing / setup exist ----
    private const string AlertEmail = "security@gmail.com";

    private static readonly List<ModelPlan> Models = new()
    {
        new("face", "Face Recognition", "running", "2027-12-04"),
        new("phone", "Phone Detection", "running", "2027-06-04"),
        new("traffic", "Traffic Management", "running", "2027-06-04"),
    };

    // Replace with CameraStore data when you want this live
    private static readonly List<CameraInfo> Cameras = new()
    {
        new("Camera2", false,
            new List<string> { "Face Recognition", "Phone Detection", "Traffic Management" },
            "Lane Detection + Speed + Plates",
            "highway_3lane_calib.json + speed_zone_60kmh_calib.json"),
    };
    // ------------------------------------------------------------------------------

    private readonly FaceRepository _faceRepository;
    private readonly PhoneSnapshotService _phoneSnapshots;
    private readonly ITrafficProcessingService? _traffic;

    // The traffic service is optional: if it is not registered, the dashboard still works
    public DashboardController(
        FaceRepository faceRepository,
        PhoneSnapshotService phoneSnapshots,
        ITrafficProcessingService? traffic = null)
    {
        _faceRepository = faceRepository;
        _phoneSnapshots = phoneSnapshots;
        _traffic = traffic;
    }

    // Face summary: unchanged, the frontend still calls this for the face numbers
    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary() =>
        Ok(await _faceRepository.GetDashboardSummaryAsync());

    // Serves a saved phone snapshot image
    [HttpGet("phone-snapshots/{fileName}")]
    public IActionResult GetPhoneSnapshot(string fileName)
    {
        var full = _phoneSnapshots.Resolve(fileName);
        if (full == null) return NotFound();

        // File names contain a timestamp, so a snapshot never changes
        Response.Headers.CacheControl = "public,max-age=3600";
        return PhysicalFile(full, "image/jpeg");
    }

    // Latest annotated frame from the traffic analysis
    [HttpGet("traffic-snapshot")]
    public IActionResult GetTrafficSnapshot()
    {
        var jpeg = _traffic?.GetSnapshotJpeg();
        if (jpeg == null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        return File(jpeg, "image/jpeg");
    }

    private TrafficSummary BuildTrafficSummary()
    {
        if (_traffic is null)
            return TrafficSummary.Unavailable("Traffic service is not registered.");

        // Also sample here, so the hourly chart fills even if the background sampler is not running
        try { TrafficHourlyTracker.Sample(_traffic); }
        catch (Exception ex) { Console.WriteLine($"Dashboard: traffic hourly sample failed: {ex.Message}"); }

        try
        {
            var status = _traffic.GetStatus();
            var results = _traffic.GetResults();
            var stats = results.Stats;

            var lane = stats?.LaneEvents ?? 0;
            var speed = stats?.SpeedEvents ?? 0;

            // Newest first, thumbnails are already stripped by GetResults()
            var events = results.RecentEvents
                .TakeLast(8)
                .AsEnumerable()
                .Reverse()
                .Select(e => new TrafficEventItem(e.Id, e.Kind, e.TrackId, e.Ts, e.Detail))
                .ToList();

            return new TrafficSummary(
                status.State,
                status.Message,
                status.Source,
                status.StartedAt,
                results.FramesProcessed,
                results.ProcessingFps,
                stats?.Unique ?? 0,
                stats?.VehiclesNow ?? 0,
                lane + speed,
                speed,
                lane,
                stats?.Plates ?? 0,
                stats?.AvgSpeed,
                results.HasSnapshot,
                events,
                results.RecentEvents.Count,   // evidence = violations with a saved thumbnail (newest 100)
                TrafficHourlyTracker.GetHourly());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Dashboard: traffic summary failed: {ex.Message}");
            return TrafficSummary.Unavailable(ex.Message);
        }
    }

    // Everything on the dashboard in one response: face, phone, traffic, plan, cameras.
    // Each part is isolated, so a failure in one (e.g. the face database) cannot
    // blank the others; the reason is returned in faceError instead.
    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview()
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        FaceRepository.DashboardSummary? face = null;
        string? faceError = null;
        try
        {
            face = await _faceRepository.GetDashboardSummaryAsync();
        }
        catch (Exception ex)
        {
            faceError = ex.Message;
            Console.WriteLine($"Dashboard: face summary failed: {ex}");
        }

        PhoneSummary phone;
        try
        {
            phone = _phoneSnapshots.GetSummary(baseUrl);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Dashboard: phone summary failed: {ex.Message}");
            phone = new PhoneSummary(0, null, new List<PhoneHourlyCount>(), new List<SavedSnapshot>());
        }

        var traffic = BuildTrafficSummary();

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var nextExpiry = Models.Min(m => DateOnly.Parse(m.ActiveUntil));

        return Ok(new
        {
            face,
            faceError,
            phone,
            traffic,
            alertEmail = AlertEmail,
            nextExpiryDays = nextExpiry.DayNumber - today.DayNumber,
            models = Models,
            cameras = Cameras,
        });
    }
}
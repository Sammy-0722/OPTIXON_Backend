using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIManagement.Api.Controllers;

/// <summary>Multipart body for POST /api/traffic-detection/upload. Form field name: "file".</summary>
public sealed class TrafficUploadRequest
{
    /// <summary>The video to analyse.</summary>
    [Required]
    public IFormFile File { get; set; } = default!;
}

/// <summary>Multipart body for POST /api/traffic-detection/calibrations. Form field name: "file".</summary>
public sealed class CalibrationUploadRequest
{
    /// <summary>A calibration .json file (max 1 MB).</summary>
    [Required]
    public IFormFile File { get; set; } = default!;
}

/// <summary>Start/stop the traffic analysis. Results arrive over SignalR (TrafficHub), not in these responses.</summary>
[ApiController]
[Route("api/traffic-detection")]
// [Authorize]   // <- add whatever your face/phone controllers use

public sealed class TrafficDetectionController : ControllerBase
{
    private const long MaxRequestBytes = 2L * 1024 * 1024 * 1024;   // hard ceiling; the real limit is Traffic:MaxUploadMb

    private readonly ITrafficProcessingService _traffic;
    private readonly TrafficRecordingService _recordings;
    private readonly TrafficUploadService _uploads;
    private readonly TrafficRenderService _render;
    private readonly ITenantContext _tenant;
    private readonly string _contentRoot;

    public TrafficDetectionController(
        ITrafficProcessingService traffic,
        TrafficRecordingService recordings,
        TrafficUploadService uploads,
        TrafficRenderService render,
        ITenantContext tenant,
        IWebHostEnvironment env)
    {
        _traffic = traffic;
        _recordings = recordings;
        _uploads = uploads;
        _render = render;
        _tenant = tenant;
        _contentRoot = env.ContentRootPath;
    }

    /// <summary>The company this request works on (token claim, else the caller's active company, else "default").</summary>
    private string Tenant => _tenant.TenantId;

    /// <summary>POST /api/traffic-detection/start. 202 = starting (watch the "TrafficStatus" hub message), 409 = already running.</summary>
    [HttpPost("start")]
    public IActionResult Start([FromBody] StartTrafficRequest request)
    {
        var tenant = Tenant;
        switch (_traffic.TryStart(request, out var error, tenant))
        {
            case StartResult.Started: return Accepted(_traffic.GetStatus(tenant));
            case StartResult.AlreadyRunning: return Conflict(new { error });
            default: return BadRequest(new { error });
        }
    }

    /// <summary>POST /api/traffic-detection/stop. Returns once the loop has ended (up to 10 s).</summary>
    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken ct) => Ok(await _traffic.StopAnalysisAsync(ct, Tenant));

    /// <summary>POST /api/traffic-detection/upload (multipart, field "file"). Returns an uploadId to pass to /start.</summary>
    [HttpPost("upload")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Upload([FromForm] TrafficUploadRequest request, CancellationToken ct)
    {
        // saved into this company's own folder, which is where Start looks for it
        try { return Ok(await _uploads.SaveAsync(request.File, ct, Tenant)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    /// <summary>POST /api/traffic-detection/import-url  { "url": "https://.../clip.mp4" }. Downloads the video, returns an uploadId.</summary>
    [HttpPost("import-url")]
    public async Task<IActionResult> ImportUrl([FromBody] ImportUrlRequest request, CancellationToken ct)
    {
        try { return Ok(await _uploads.DownloadAsync(request.Url, ct, Tenant)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        { return BadRequest(new { error = "Could not download the video. Check that the link is public and points to a video file." }); }
    }

    /// <summary>GET /api/traffic-detection/results: vehicles in the last frame, counts and recent violations.
    /// Still available after the run has stopped or the video has ended.</summary>
    [HttpGet("results")]
    public IActionResult Results() => Ok(_traffic.GetResults(Tenant));

    /// <summary>GET /api/traffic-detection/snapshot: the latest annotated frame as a picture. Open it directly in the browser.</summary>
    [HttpGet("snapshot")]
    public IActionResult Snapshot()
    {
        var jpeg = _traffic.GetSnapshotJpeg(Tenant);
        return jpeg is null
            ? NotFound(new { error = "No frame yet. Start an analysis first." })
            : File(jpeg, "image/jpeg");
    }

    /// <summary>GET /api/traffic-detection/recordings: saved result videos, newest first. Start with "saveVideo": true.</summary>
    [HttpGet("recordings")]
    public IActionResult Recordings() => Ok(_recordings.List(Tenant));

    /// <summary>GET /api/traffic-detection/recordings/{fileName}: plays in the browser (seekable). Add ?download=true to save it.</summary>
    [HttpGet("recordings/{fileName}")]
    public IActionResult Recording(string fileName, [FromQuery] bool download = false)
    {
        var path = _recordings.Resolve(fileName, Tenant);
        if (path is null) return NotFound(new { error = "Recording not found, or it is still being recorded/converted." });
        return download
            ? PhysicalFile(path, "video/mp4", fileName, enableRangeProcessing: true)
            : PhysicalFile(path, "video/mp4", enableRangeProcessing: true);
    }

    /// <summary>DELETE /api/traffic-detection/recordings/{fileName}</summary>
    [HttpDelete("recordings/{fileName}")]
    public IActionResult DeleteRecording(string fileName) =>
        _recordings.Delete(fileName, Tenant) ? NoContent() : NotFound(new { error = "Recording not found." });

    /// <summary>GET /api/traffic-detection/status: current state, frame count and processing fps.</summary>
    [HttpGet("status")]
    public IActionResult Status() => Ok(_traffic.GetStatus(Tenant));

    /// <summary>
    /// GET /api/traffic-detection/calibrations: this company's calibration .json files, split into lane and speed lists.
    /// Uses the same folders (and the same order) that Start uses to find a file, so every file listed here can be started.
    /// </summary>
    [HttpGet("calibrations")]
    public IActionResult Calibrations()
    {
        var laneFolder = RelativeUploadFolder("lane");
        var speedFolder = RelativeUploadFolder("speed");
        return Ok(new
        {
            lanes = ListCalibrations("lane"),
            speed = ListCalibrations("speed"),
            folder = laneFolder,        // kept for older callers
            laneFolder,
            speedFolder
        });
    }

    /// <summary>
    /// POST /api/traffic-detection/calibrations?kind=lane|speed (multipart, field "file"):
    /// saves a calibration .json into this company's own folder for that kind.
    /// </summary>
    [HttpPost("calibrations")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> UploadCalibration([FromForm] CalibrationUploadRequest request, [FromQuery] string? kind, CancellationToken ct)
    {
        if (kind is not ("lane" or "speed"))
            return BadRequest(new { error = "kind must be lane or speed." });

        var file = request.File;
        var name = Path.GetFileName(file.FileName ?? "");
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.\-]{1,100}\.json$"))
            return BadRequest(new { error = "Use a .json file whose name has only letters, numbers, dots, dashes or underscores." });
        if (file.Length == 0 || file.Length > 1_000_000)
            return BadRequest(new { error = "The calibration file must be between 1 byte and 1 MB." });

        try
        {
            await using var probe = file.OpenReadStream();
            using var doc = await JsonDocument.ParseAsync(probe, cancellationToken: ct);
        }
        catch (JsonException) { return BadRequest(new { error = "That file is not valid JSON." }); }

        // the first folder in the list is the company's own folder: the one Start searches first
        var dir = TrafficCalibrationController.Folders(_contentRoot, kind, null, Tenant)[0];
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        if (System.IO.File.Exists(path))
            return Conflict(new { error = $"{name} already exists. Rename your file and upload it again." });

        await using (var fs = System.IO.File.Create(path))
        {
            await using var src = file.OpenReadStream();
            await src.CopyToAsync(fs, ct);
        }
        return Ok(new { fileName = name });
    }

    /// <summary>POST recordings/{fileName}/render: prepare a version with the chosen switches. Call again until status is "ready".</summary>
    [HttpPost("recordings/{fileName}/render")]
    public IActionResult Render(string fileName, [FromBody] RenderRequest req)
    {
        var r = _render.Ensure(fileName, req.HideLaneColors, req.HideSpeedZone, req.HideVehiclesOutsideLanes, req.HidePlates, Tenant);
        return r.Status == "unavailable" ? NotFound(new { status = r.Status, error = r.Error }) : Ok(r);
    }

    /// <summary>GET recordings/{fileName}/variant?flags=L0Z0O1P0: plays that version (add &download=true to save it).</summary>
    [HttpGet("recordings/{fileName}/variant")]
    public IActionResult Variant(string fileName, [FromQuery] string flags, [FromQuery] bool download = false)
    {
        var path = _render.ResolveVariant(fileName, flags, Tenant);
        if (path is null) return NotFound(new { error = "That version is not ready." });
        var name = Path.GetFileName(path);
        return download
            ? PhysicalFile(path, "video/mp4", name, enableRangeProcessing: true)
            : PhysicalFile(path, "video/mp4", enableRangeProcessing: true);
    }

    // ---------------------------------------------------------------- calibration helpers

    /// <summary>
    /// Calibration file names this company can start with. Same folders as Start (extraRoot is null on purpose:
    /// Start does not search Traffic:CalibrationFolder, so listing it here would offer files that then fail).
    /// Mirrors the filtering in TrafficCalibrationController.List.
    /// </summary>
    private List<string> ListCalibrations(string kind)
    {
        var other = kind == "lane" ? "speed" : "lane";
        var files = new List<string>();

        foreach (var folder in TrafficCalibrationController.Folders(_contentRoot, kind, null, Tenant).Where(Directory.Exists))
        {
            // a folder that is not the lane / speed subfolder holds both kinds: hide files that are clearly the other kind
            var flat = !string.Equals(Path.GetFileName(folder), kind, StringComparison.OrdinalIgnoreCase);
            files.AddRange(Directory.GetFiles(folder, "*.json")
                .Select(f => Path.GetFileName(f)!)
                .Where(n => !flat
                            || n.Contains(kind, StringComparison.OrdinalIgnoreCase)
                            || !n.Contains(other, StringComparison.OrdinalIgnoreCase)));
        }

        return files
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Where uploads of this kind are saved, relative to the app (the absolute server path is not for the browser).</summary>
    private string RelativeUploadFolder(string kind) =>
        Path.GetRelativePath(_contentRoot, TrafficCalibrationController.Folders(_contentRoot, kind, null, Tenant)[0]);
}
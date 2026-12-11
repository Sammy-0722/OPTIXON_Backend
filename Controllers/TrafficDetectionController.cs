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

/// <summary>Start/stop the traffic analysis. Results arrive over SignalR (StreamHub), not in these responses.</summary>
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
    private const string ConfigsDir = "configs";

    public TrafficDetectionController(
        ITrafficProcessingService traffic,
        TrafficRecordingService recordings,
        TrafficUploadService uploads, TrafficRenderService render)
    {
        _traffic = traffic;
        _recordings = recordings;
        _uploads = uploads;
        _render = render;
    }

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

    /// <summary>POST /api/traffic-detection/upload (multipart, field "file"). Returns an uploadId to pass to /start.</summary>
    [HttpPost("upload")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Upload([FromForm] TrafficUploadRequest request, CancellationToken ct)
    {
        try { return Ok(await _uploads.SaveAsync(request.File, ct)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    /// <summary>POST /api/traffic-detection/import-url  { "url": "https://.../clip.mp4" }. Downloads the video, returns an uploadId.</summary>
    [HttpPost("import-url")]
    public async Task<IActionResult> ImportUrl([FromBody] ImportUrlRequest request, CancellationToken ct)
    {
        try { return Ok(await _uploads.DownloadAsync(request.Url, ct)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        { return BadRequest(new { error = "Could not download the video. Check that the link is public and points to a video file." }); }
    }

    /// <summary>GET /api/traffic-detection/results: vehicles in the last frame, counts and recent violations.
    /// Still available after the run has stopped or the video has ended.</summary>
    [HttpGet("results")]
    public IActionResult Results() => Ok(_traffic.GetResults());

    /// <summary>GET /api/traffic-detection/snapshot: the latest annotated frame as a picture. Open it directly in the browser.</summary>
    [HttpGet("snapshot")]
    public IActionResult Snapshot()
    {
        var jpeg = _traffic.GetSnapshotJpeg();
        return jpeg is null
            ? NotFound(new { error = "No frame yet. Start an analysis first." })
            : File(jpeg, "image/jpeg");
    }

    /// <summary>GET /api/traffic-detection/recordings: saved result videos, newest first. Start with "saveVideo": true.</summary>
    [HttpGet("recordings")]
    public IActionResult Recordings() => Ok(_recordings.List());

    /// <summary>GET /api/traffic-detection/recordings/{fileName}: plays in the browser (seekable). Add ?download=true to save it.</summary>
    [HttpGet("recordings/{fileName}")]
    public IActionResult Recording(string fileName, [FromQuery] bool download = false)
    {
        var path = _recordings.Resolve(fileName);
        if (path is null) return NotFound(new { error = "Recording not found, or it is still being recorded/converted." });
        return download
            ? PhysicalFile(path, "video/mp4", fileName, enableRangeProcessing: true)
            : PhysicalFile(path, "video/mp4", enableRangeProcessing: true);
    }

    /// <summary>DELETE /api/traffic-detection/recordings/{fileName}</summary>
    [HttpDelete("recordings/{fileName}")]
    public IActionResult DeleteRecording(string fileName) =>
        _recordings.Delete(fileName) ? NoContent() : NotFound(new { error = "Recording not found." });

    /// <summary>GET /api/traffic-detection/status: current state, frame count and processing fps.</summary>
    [HttpGet("status")]
    public IActionResult Status() => Ok(_traffic.GetStatus());



    /// <summary>GET /api/traffic-detection/calibrations: the .json files in the configs folder, split into lane and speed lists.</summary>
    [HttpGet("calibrations")]
    public IActionResult Calibrations([FromServices] IWebHostEnvironment env, [FromServices] IConfiguration config)
    {
        var extraRoot = config["Traffic:CalibrationFolder"];
        var folders = TrafficCalibrationController.Folders(env.ContentRootPath, "lane", extraRoot)
            .Concat(TrafficCalibrationController.Folders(env.ContentRootPath, "speed", extraRoot))
            .Concat(new[] { Path.GetFullPath(ConfigsDir) })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists)
            .ToList();

        var files = folders
            .SelectMany(f => Directory.EnumerateFiles(f, "*.json"))
            .Select(Path.GetFileName)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lanes = files
            .OrderByDescending(n => n.Contains("lane", StringComparison.OrdinalIgnoreCase))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var speed = files
            .OrderByDescending(n => n.Contains("speed", StringComparison.OrdinalIgnoreCase))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(new
        {
            lanes,
            speed,
            folder = folders.FirstOrDefault() ?? Path.GetFullPath(ConfigsDir)
        });
    }

    /// <summary>POST /api/traffic-detection/calibrations (multipart, field "file"): saves a calibration .json into configs.</summary>
    [HttpPost("calibrations")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> UploadCalibration([FromForm] CalibrationUploadRequest request, CancellationToken ct)
    {
        var file = request.File;
        var name = Path.GetFileName(file.FileName ?? "");
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.\-]{1,100}\.json$"))
            return BadRequest(new { error = "Use a .json file whose name has only letters, numbers, dots, dashes or underscores." });
        if (file.Length == 0 || file.Length > 1_000_000)
            return BadRequest(new { error = "The calibration file must be between 1 byte and 1 MB." });

        try { using var doc = await JsonDocument.ParseAsync(file.OpenReadStream(), cancellationToken: ct); }
        catch (JsonException) { return BadRequest(new { error = "That file is not valid JSON." }); }

        Directory.CreateDirectory(ConfigsDir);
        var path = Path.Combine(ConfigsDir, name);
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
        var r = _render.Ensure(fileName, req.HideLaneColors, req.HideSpeedZone, req.HideVehiclesOutsideLanes, req.HidePlates);
        return r.Status == "unavailable" ? NotFound(new { status = r.Status, error = r.Error }) : Ok(r);
    }

    /// <summary>GET recordings/{fileName}/variant?flags=L0Z0O1P0: plays that version (add &download=true to save it).</summary>
    [HttpGet("recordings/{fileName}/variant")]
    public IActionResult Variant(string fileName, [FromQuery] string flags, [FromQuery] bool download = false)
    {
        var path = _render.ResolveVariant(fileName, flags);
        if (path is null) return NotFound(new { error = "That version is not ready." });
        var name = Path.GetFileName(path);
        return download
            ? PhysicalFile(path, "video/mp4", name, enableRangeProcessing: true)
            : PhysicalFile(path, "video/mp4", enableRangeProcessing: true);
    }
}
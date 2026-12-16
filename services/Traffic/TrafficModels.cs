using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace AIManagement.Api.services;

/// <summary>appsettings.json section "Traffic".</summary>
public sealed class TrafficOptions
{
    /// <summary>Frames analysed per second. Lane-change timing is tuned to this, so keep it steady (CPU: 8-10).</summary>
    public double TargetFps { get; set; } = 10;
    public int JpegQuality { get; set; } = 70;
    /// <summary>Frames wider than this are shrunk before being sent to the browser (bounding boxes stay in source pixels).</summary>
    public int MaxFrameWidth { get; set; } = 960;

    /// <summary>A client-supplied stream must start with one of these (stops callers pointing the server at arbitrary URLs).</summary>
    public string[] AllowedStreamPrefixes { get; set; } = { "rtsp://", "rtsps://" };
    /// <summary>Allow a video file path as the source (testing only). Local camera indexes (0, 1...) are always allowed.</summary>
    public bool AllowFileSources { get; set; } = false;

    public bool AutoReconnect { get; set; } = true;
    /// <summary>0 = retry forever.</summary>
    public int MaxReconnectAttempts { get; set; } = 0;

    /// <summary>null = broadcast to every connected client; otherwise only to this SignalR group.</summary>
    public string? HubGroup { get; set; }

    /// <summary>Where result videos are saved (relative to the API's working directory).</summary>
    public string RecordingsDir { get; set; } = "recordings";
    /// <summary>Frame rate of the saved video. Analysis may be slower: frames are repeated to keep real-time speed.</summary>
    public double RecordFps { get; set; } = 10;
    /// <summary>Saved videos wider than this are shrunk (keeps files small).</summary>
    public int RecordMaxWidth { get; set; } = 1280;
    /// <summary>Only the newest N finished videos are kept. 0 = keep everything.</summary>
    public int MaxRecordings { get; set; } = 20;

    /// <summary>Where uploaded / downloaded videos are stored (relative to the API's working directory).</summary>
    public string UploadsDir { get; set; } = "uploads";
    public int MaxUploadMb { get; set; } = 500;
    /// <summary>Uploaded files older than this are deleted on the next upload.</summary>
    public int UploadRetentionHours { get; set; } = 24;
    /// <summary>false = "From URL" refuses localhost / LAN / cloud-metadata addresses. Turn on only for local testing.</summary>
    public bool AllowPrivateDownloadHosts { get; set; } = false;

    // Client-side method names: change these to whatever your React code listens for.
    public string FrameMethod { get; set; } = "TrafficFrame";
    public string EventMethod { get; set; } = "TrafficEvent";
    public string StatusMethod { get; set; } = "TrafficStatus";
    /// <summary>true: also keep the un-annotated frames of a saved recording, so display switches can be changed later.</summary>
    public bool SaveRawForRerender { get; set; } = true;
}

public sealed class StartTrafficRequest
{
    /// <summary>rtsp://... URL, or a local camera index such as "0". Leave empty when UploadId is used.</summary>
    [MaxLength(2048)] public string? StreamUrl { get; set; }
    /// <summary>Returned by /upload or /import-url. Analyses that saved video instead of a live stream.</summary>
    [MaxLength(100)] public string? UploadId { get; set; }

    public bool DetectLanes { get; set; } = true;
    public bool DetectSpeed { get; set; } = true;
    public bool ReadPlates { get; set; } = true;

    /// <summary>File NAME inside the configs folder, e.g. "SD_lanes.json". Required when DetectLanes is true.</summary>
    [MaxLength(200)] public string? LanesFile { get; set; }
    /// <summary>File NAME inside the configs folder, e.g. "SD_speed.json". Required when DetectSpeed is true.</summary>
    [MaxLength(200)] public string? SpeedFile { get; set; }
    /// <summary>OCR profile from default.yaml (uk, turkey, india...). Null = the yaml default.</summary>
    [MaxLength(50)] public string? OcrProfile { get; set; }

    /// <summary>true: plates are only read for vehicles that sped or changed lanes.</summary>
    public bool PlatesOnlyOnViolation { get; set; } = true;
    /// <summary>true: also save the annotated result as an MP4 (see GET /api/traffic-detection/recordings).</summary>
    public bool SaveVideo { get; set; }
    [Range(1, 300)] public double? SpeedLimitKmh { get; set; }
    [Range(0.05, 0.95)] public double? Confidence { get; set; }
    public bool HideLaneColors { get; set; } = true;
    public bool HideSpeedZone { get; set; } = true;
    public bool HideVehiclesOutsideLanes { get; set; } = true;
    public bool HidePlates { get; set; } = false;
}

/// <summary>The only place that knows how messages reach the browser. Swap the implementation to change transport.</summary>
public interface ITrafficBroadcaster
{
    Task SendAsync(string method, object payload, string? group = null);
}

public enum StartResult { Started, AlreadyRunning, Invalid }

public sealed record TrafficStatus(
    string State,              // idle | starting | running | reconnecting | stopping | error
    string? Message,
    string? SessionId,
    string? Source,            // password removed
    DateTimeOffset? StartedAt,
    long FramesProcessed,
    double ProcessingFps,
    string? RecordingFile = null);     // file name of the video being saved (or last saved)

public interface ITrafficProcessingService
{
    string? OwnerTenantId { get; }

    StartResult TryStart(StartTrafficRequest request, out string? error, string? tenantId = null);
    Task<TrafficStatus> StopAnalysisAsync(CancellationToken ct, string? tenantId = null);
    TrafficStatus GetStatus(string? tenantId = null);
    /// <summary>What the detector found most recently (kept after stop, cleared on the next start).</summary>
    TrafficResults GetResults(string? tenantId = null);
    /// <summary>Latest annotated frame as a JPEG, or null if none yet.</summary>
    byte[]? GetSnapshotJpeg(string? tenantId = null);
}

/// <summary>Backend-only proof that detection works: counts, the vehicles in the last frame and recent violations.</summary>
public sealed record TrafficResults(
    string State, string? SessionId, long FramesProcessed, double ProcessingFps,
    EngineStats? Stats, IReadOnlyList<LiveVehicle> VehiclesInLastFrame, IReadOnlyList<LiveEvent> RecentEvents,
    bool HasSnapshot);

// ---- SignalR payloads (System.Text.Json camelCase on the wire) ----

/// <summary>Image is a plain base64 JPEG. In React: src={`data:image/jpeg;base64,${p.image}`}.
/// Vehicle boxes are in SOURCE pixels: multiply by (width / sourceWidth) to draw them on the sent image.</summary>
public sealed record TrafficFramePayload(
    string SessionId, long TimestampMs, string Image, int Width, int Height, int SourceWidth, int SourceHeight,
    IReadOnlyList<LiveVehicle> Vehicles, EngineStats Stats);

/// <summary>Running totals shown above the video.</summary>
public sealed class EngineStats
{
    [JsonPropertyName("vehicles_now")] public int VehiclesNow { get; set; }
    [JsonPropertyName("unique")] public int Unique { get; set; }
    [JsonPropertyName("lane_events")] public int LaneEvents { get; set; }
    [JsonPropertyName("speed_events")] public int SpeedEvents { get; set; }
    [JsonPropertyName("plates")] public int Plates { get; set; }
    [JsonPropertyName("avg_speed")] public double? AvgSpeed { get; set; }
    [JsonPropertyName("fps")] public double Fps { get; set; }
    [JsonPropertyName("progress")] public double? Progress { get; set; }

}

public sealed record TrafficEventPayload(string SessionId, LiveEvent Event);
public sealed record TrafficStatusPayload(string State, string? Message, string? SessionId);

public sealed record ImportUrlRequest([property: Required, MaxLength(2048)] string Url);
public sealed record UploadInfo(string UploadId, string FileName, long SizeBytes);
public sealed record RenderRequest(bool HideLaneColors, bool HideSpeedZone, bool HideVehiclesOutsideLanes, bool HidePlates);
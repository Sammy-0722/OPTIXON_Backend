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

    // Client-side method names: change these to whatever your React code listens for.
    public string FrameMethod { get; set; } = "TrafficFrame";
    public string EventMethod { get; set; } = "TrafficEvent";
    public string StatusMethod { get; set; } = "TrafficStatus";
}

public sealed class StartTrafficRequest
{
    /// <summary>rtsp://... URL, or a local camera index such as "0".</summary>
    [Required, MaxLength(2048)] public string? StreamUrl { get; set; }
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
    [Range(1, 300)] public double? SpeedLimitKmh { get; set; }
    [Range(0.05, 0.95)] public double? Confidence { get; set; }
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
    double ProcessingFps);

public interface ITrafficProcessingService
{
    StartResult TryStart(StartTrafficRequest request, out string? error);
    Task<TrafficStatus> StopAnalysisAsync(CancellationToken ct);
    TrafficStatus GetStatus();
}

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

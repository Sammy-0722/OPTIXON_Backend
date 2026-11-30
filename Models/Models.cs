using System.Text.Json.Serialization;

namespace Autonox.Models;

/// <summary>catalogue[label] = dict(source, lanes, speed)</summary>
public sealed record StreamEntry(string Source, string? Lanes, string? Speed);

/// <summary>One violation row (engine.rows()). JSON names match the Python log file.</summary>
public sealed class EventRow
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";          // "lane" | "speed"
    [JsonPropertyName("tid")] public int Tid { get; set; }
    [JsonPropertyName("ts")] public double Ts { get; set; }
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    [JsonPropertyName("thumb")] public string? Thumb { get; set; }              // base64 JPEG
    [JsonPropertyName("plate")] public string? Plate { get; set; }
    [JsonPropertyName("plate_status")] public string PlateStatus { get; set; } = "";
}

/// <summary>engine.stats()</summary>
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

/// <summary>Entry persisted in data/outputs/autonox_logs.json (same keys as app.py).</summary>
public sealed class LogEntry
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("stream")] public string Stream { get; set; } = "?";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "";
    [JsonPropertyName("started")] public string Started { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("playable")] public bool Playable { get; set; }
    [JsonPropertyName("data")] public string? Data { get; set; }
    [JsonPropertyName("tag")] public string? Tag { get; set; }
    [JsonPropertyName("opts")] public Dictionary<string, bool>? Opts { get; set; }
    [JsonPropertyName("stats")] public EngineStats Stats { get; set; } = new();
    [JsonPropertyName("rows")] public List<EventRow> Rows { get; set; } = new();
    [JsonPropertyName("plates")] public bool Plates { get; set; }
    [JsonPropertyName("lane")] public bool Lane { get; set; }
    [JsonPropertyName("speed")] public bool Speed { get; set; }
}

/// <summary>Live-run snapshot kept per session (S["last"] in Streamlit).</summary>
public sealed class LastRun
{
    public EngineStats Stats { get; set; } = new();
    public string FrameHtml { get; set; } = "";
    public List<EventRow> Rows { get; set; } = new();
    public bool Plates { get; set; }
    public bool Lane { get; set; }
    public bool Speed { get; set; }
    public string Choice { get; set; } = "?";
    public string Mode { get; set; } = "";
    public string Started { get; set; } = "";
    public string? Data { get; set; }
    public string? Tag { get; set; }
    public Dictionary<string, bool>? Opts { get; set; }
    public (string Kind, string Text) Status { get; set; } = ("live", "LIVE");
    public (string? Path, bool Playable)? Rec { get; set; }
    public int? LogId { get; set; }
}

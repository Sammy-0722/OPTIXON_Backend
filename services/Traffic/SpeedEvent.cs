using System.Text.Json.Serialization;

namespace AIManagement.Api.services;

/// <summary>@dataclass SpeedEvent. Property names serialise to the same keys as asdict().</summary>
public sealed record SpeedEvent(
    [property: JsonPropertyName("track_id")] int TrackId,
    [property: JsonPropertyName("speed_kmh")] double SpeedKmh,
    [property: JsonPropertyName("limit_kmh")] double LimitKmh,
    [property: JsonPropertyName("ts")] double Ts,
    [property: JsonPropertyName("frame")] int Frame)
{
    /// <summary>to_dict() / asdict(self)</summary>
    public Dictionary<string, object> ToDict() => new()
    {
        ["track_id"] = TrackId, ["speed_kmh"] = SpeedKmh, ["limit_kmh"] = LimitKmh, ["ts"] = Ts, ["frame"] = Frame
    };
}

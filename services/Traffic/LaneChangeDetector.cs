using System.Text.Json.Serialization;

namespace AIManagement.Api.services;

/// <summary>One confirmed lane change. JSON names match the Python dataclass / asdict() output.</summary>
public sealed record LaneChangeEvent(
    [property: JsonPropertyName("track_id")] int TrackId,
    [property: JsonPropertyName("from_lane")] int FromLane,
    [property: JsonPropertyName("to_lane")] int ToLane,
    [property: JsonPropertyName("lanes_crossed")] int LanesCrossed,
    [property: JsonPropertyName("start_frame")] int StartFrame,   // last frame seen in the old lane
    [property: JsonPropertyName("end_frame")] int EndFrame,       // frame where the new lane was confirmed
    [property: JsonPropertyName("start_ts")] double StartTs,
    [property: JsonPropertyName("end_ts")] double EndTs,
    [property: JsonPropertyName("duration_s")] double DurationS,  // old lane -> change confirmed
    [property: JsonPropertyName("transit_s")] double TransitS,    // old lane -> first frame in new lane
    [property: JsonPropertyName("rapid")] bool Rapid)             // transit_s < rapid_s
{
    /// <summary>Python to_dict() (dataclasses.asdict), keys in field order.</summary>
    public Dictionary<string, object> ToDict() => new()
    {
        ["track_id"] = TrackId,
        ["from_lane"] = FromLane,
        ["to_lane"] = ToLane,
        ["lanes_crossed"] = LanesCrossed,
        ["start_frame"] = StartFrame,
        ["end_frame"] = EndFrame,
        ["start_ts"] = StartTs,
        ["end_ts"] = EndTs,
        ["duration_s"] = DurationS,
        ["transit_s"] = TransitS,
        ["rapid"] = Rapid,
    };
}

/// <summary>Port of events/lane_change_detector.py::LaneChangeDetector.</summary>
public sealed class LaneChangeDetector
{
    private sealed class TrackState
    {
        public int? Stable;            // confirmed "home" lane
        public int? Cand;              // lane we might be moving into
        public int CandN;              // consecutive frames seen in Cand
        public double CandTs;          // when Cand first appeared
        public int LastStableFrame;
        public double LastStableTs;
        public int LastSeen;
    }

    private readonly int _confirm;   // frames in a NEW lane to confirm a change
    private readonly int _init;      // frames in the FIRST lane to learn where a track started
    private readonly int _stale;     // forget tracks unseen for this many frames
    private readonly double _rapidS;
    private readonly Dictionary<int, TrackState> _tracks = new();

    public LaneChangeDetector(int confirmFrames = 8, int staleFrames = 90, double rapidS = 1.5, int initFrames = 3)
    {
        _confirm = confirmFrames;
        _init = initFrames;
        _stale = staleFrames;
        _rapidS = rapidS;
    }

    /// <summary>Number of tracks currently remembered (handy for tests / diagnostics).</summary>
    public int TrackCount => _tracks.Count;

    /// <summary>lane: lane number or null (not in any lane). Returns an event when a change is confirmed.</summary>
    public LaneChangeEvent? Update(int trackId, int? lane, int frameIdx, double ts)
    {
        if (!_tracks.TryGetValue(trackId, out var s))
        {
            s = new TrackState
            {
                Stable = null, Cand = null, CandN = 0, CandTs = ts,
                LastStableFrame = frameIdx, LastStableTs = ts, LastSeen = frameIdx
            };
            _tracks[trackId] = s;
        }

        s.LastSeen = frameIdx;
        if (lane is null) return null;
        int cur = lane.Value;

        // 1) Learning the starting lane.
        if (s.Stable is null)
        {
            if (cur == s.Cand) s.CandN++;
            else { s.Cand = cur; s.CandN = 1; }

            if (s.CandN >= _init)
            {
                s.Stable = cur; s.Cand = null; s.CandN = 0;
                s.LastStableFrame = frameIdx; s.LastStableTs = ts;
            }
            return null;
        }

        // 2) Still in the home lane: forget any candidate.
        if (cur == s.Stable)
        {
            s.Cand = null; s.CandN = 0;
            s.LastStableFrame = frameIdx; s.LastStableTs = ts;
            return null;
        }

        // 3) A different lane: count toward confirmation.
        if (cur == s.Cand) s.CandN++;
        else { s.Cand = cur; s.CandN = 1; s.CandTs = ts; }   // remember when it first appeared

        if (s.CandN >= _confirm)
        {
            double dur = ts - s.LastStableTs;
            double transit = s.CandTs - s.LastStableTs;
            int from = s.Stable.Value;
            var ev = new LaneChangeEvent(
                TrackId: trackId, FromLane: from, ToLane: cur,
                LanesCrossed: Math.Abs(cur - from),
                StartFrame: s.LastStableFrame, EndFrame: frameIdx,
                StartTs: Round2(s.LastStableTs), EndTs: Round2(ts),
                DurationS: Round2(dur), TransitS: Round2(transit),
                Rapid: transit < _rapidS);

            s.Stable = cur; s.Cand = null; s.CandN = 0;
            s.LastStableFrame = frameIdx; s.LastStableTs = ts;
            return ev;
        }
        return null;
    }

    /// <summary>Forget tracks not seen for more than <c>staleFrames</c> frames.</summary>
    public void Cleanup(int frameIdx)
    {
        var dead = _tracks.Where(kv => frameIdx - kv.Value.LastSeen > _stale)
                          .Select(kv => kv.Key).ToList();
        foreach (var t in dead) _tracks.Remove(t);
    }

    // Python round(x, 2) uses round-half-to-even.
    private static double Round2(double v) => Math.Round(v, 2, MidpointRounding.ToEven);
}

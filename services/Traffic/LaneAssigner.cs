using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>Shape of configs/lanes.json: {"lanes":[{"name":"Lane 1","polygon":[[x,y],...]}]}</summary>
public sealed class LaneConfigFile
{
    [JsonPropertyName("lanes")] public List<LaneConfigEntry> Lanes { get; set; } = new();
}

public sealed class LaneConfigEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("polygon")] public List<double[]> Polygon { get; set; } = new();
}

/// <summary>Result of AssignEx: Python's (lane_name_or_None, reason).</summary>
public readonly record struct LaneAssignment(string? Name, string Reason)
{
    public const string Ok = "ok";
    public const string Outside = "outside";
    public const string Dead = "dead";
}

/// <summary>Port of lanes/lane_assignment.py::LaneAssigner (Shapely replaced by <see cref="LanePolygon"/>).</summary>
public sealed class LaneAssigner
{
    private static readonly Scalar[] Colors =
    {
        new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(0, 255, 255) // BGR, same order as Python
    };

    public IReadOnlyList<(string Name, LanePolygon Poly)> Lanes { get; }

    public LaneAssigner(string lanesPath = "configs/lanes.json")
        : this(Load(lanesPath)) { }

    public LaneAssigner(LaneConfigFile data)
    {
        Lanes = data.Lanes
            .Select(l => (l.Name, new LanePolygon(l.Polygon.Select(p => (p[0], p[1])))))
            .ToList();
    }

    private static LaneConfigFile Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<LaneConfigFile>(json)
               ?? throw new InvalidDataException($"Could not parse lanes file: {path}");
    }

    /// <summary>
    /// "Lane 3" -> 3. The change detector works on int lanes while the assigner returns names;
    /// the engine source was not in the upload, so this assumes the calibrator's "Lane N" naming.
    /// Falls back to the 1-based position in <see cref="Lanes"/> when the name has no trailing number.
    /// </summary>
    public int? LaneNumber(string? name)
    {
        if (name is null) return null;
        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        if (digits.Length > 0 && int.TryParse(digits, out var n)) return n;
        for (int i = 0; i < Lanes.Count; i++)
            if (Lanes[i].Name == name) return i + 1;
        return null;
    }

    /// <summary>Python assign_ex: returns (lane name or null, reason: ok | outside | dead).</summary>
    public LaneAssignment AssignEx(
        (double X1, double Y1, double X2, double Y2) bbox,
        IMotionCompensator? comp = null,
        double marginFrac = 0.0)
    {
        // Reference point = bottom-centre of the box (where the tyres meet the road).
        double x = (bbox.X1 + bbox.X2) / 2;
        double y = bbox.Y2;
        if (comp is not null)
            (x, y) = comp.ToRef(x, y);

        foreach (var (name, poly) in Lanes)
        {
            if (!poly.Contains(x, y)) continue;

            if (marginFrac != 0.0)
            {
                var span = poly.Span(x, y);
                if (span is { } s)
                {
                    double dead = marginFrac * (s.Right - s.Left);
                    if (x - s.Left < dead || s.Right - x < dead)
                        return new LaneAssignment(null, LaneAssignment.Dead);
                }
            }
            return new LaneAssignment(name, LaneAssignment.Ok);
        }
        return new LaneAssignment(null, LaneAssignment.Outside);
    }

    /// <summary>Python assign: just the lane name (or null).</summary>
    public string? Assign(
        (double X1, double Y1, double X2, double Y2) bbox,
        IMotionCompensator? comp = null,
        double marginFrac = 0.0)
        => AssignEx(bbox, comp, marginFrac).Name;

    /// <summary>
    /// Python draw: translucent filled lanes (alpha 0.2). Returns a NEW Mat; the caller owns/disposes it.
    /// </summary>
    public Mat Draw(Mat frame, IMotionCompensator? comp = null)
    {
        using var overlay = frame.Clone();

        for (int i = 0; i < Lanes.Count; i++)
        {
            var ring = Lanes[i].Poly.Ring;
            Point[] pts;
            if (comp is not null)
            {
                var f = ring.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
                // numpy astype(int32) truncates toward zero, same as a C# (int) cast.
                pts = comp.PolyToCur(f).Select(p => new Point((int)p.X, (int)p.Y)).ToArray();
            }
            else
            {
                pts = ring.Select(p => new Point((int)p.X, (int)p.Y)).ToArray();
            }
            Cv2.FillPoly(overlay, new[] { pts }, Colors[i % Colors.Length]);
        }

        var result = new Mat();
        Cv2.AddWeighted(overlay, 0.2, frame, 0.8, 0, result);
        return result;
    }
}

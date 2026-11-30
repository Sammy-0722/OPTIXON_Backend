using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AIManagement.Api.services;

// ---------------------------------------------------------------------------------------------
// Plain-data model of the per-frame overlay dict (JSON names match the Python .overlay.json).
//   {"lanes": [[[x, y], ...], ...], "zone": [[x, y], ...] or null,
//    "veh": [{"tid","bbox","inside","lane","why","hot","spd","over","plate": {"box","text","ok"} or null}, ...]}
// ---------------------------------------------------------------------------------------------

public sealed class PlateOverlay
{
    [JsonPropertyName("box")] public int[] Box { get; set; } = new int[4];
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("ok")] public bool Ok { get; set; }
}

public sealed class VehicleOverlay
{
    [JsonPropertyName("tid")] public int Tid { get; set; }
    [JsonPropertyName("bbox")] public int[] Bbox { get; set; } = new int[4];
    /// <summary>v.get("inside", True): missing/null is treated as inside.</summary>
    [JsonPropertyName("inside")] public bool? Inside { get; set; }
    [JsonPropertyName("lane")] public string? Lane { get; set; }
    [JsonPropertyName("why")] public string? Why { get; set; }
    [JsonPropertyName("hot")] public bool Hot { get; set; }
    [JsonPropertyName("spd")] public double? Spd { get; set; }
    [JsonPropertyName("over")] public bool Over { get; set; }
    [JsonPropertyName("plate")] public PlateOverlay? Plate { get; set; }
}

public sealed class OverlayFrame
{
    [JsonPropertyName("lanes")] public List<int[][]>? Lanes { get; set; }
    [JsonPropertyName("zone")] public int[][]? Zone { get; set; }
    [JsonPropertyName("veh")] public List<VehicleOverlay>? Veh { get; set; }
}

/// <summary>The saved .overlay.json document: {"fps": ..., "frames": [...]}.</summary>
public sealed class OverlayFile
{
    [JsonPropertyName("fps")] public double? Fps { get; set; }
    [JsonPropertyName("frames")] public List<OverlayFrame> Frames { get; set; } = new();
}

/// <summary>Port of video/overlay.py (module-level drawing functions).</summary>
public static class Overlay
{
    const HersheyFonts Font = HersheyFonts.HersheySimplex;

    public static readonly IReadOnlyDictionary<string, bool> DefaultOpts = new Dictionary<string, bool>
    {
        ["hide_lanes"] = true,
        ["hide_speed_zone"] = false,
        ["hide_outside"] = true,
        ["hide_plates"] = false,
        ["show_reason"] = false,
    };

    public static readonly IReadOnlyList<string> OptOrder =
        new[] { "hide_lanes", "hide_speed_zone", "hide_outside", "hide_plates" };

    // BGR colours (Scalar is B, G, R)
    static readonly Scalar White = new(245, 245, 245), Green = new(0, 200, 0), Amber = new(0, 200, 255),
                           Orange = new(0, 165, 255), Magenta = new(255, 0, 255), Pink = new(200, 130, 255),
                           Grey = new(150, 150, 150), ZoneColor = new(255, 255, 0);
    static readonly Scalar LaneTxt = new(255, 200, 120), SpeedOk = new(0, 255, 255), SpeedOver = new(0, 140, 255);
    static readonly Scalar[] LaneColors =
    {
        new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(0, 255, 255),
    };

    /// <summary>opts_from_cfg(): DEFAULT_OPTS overridden by cfg["overlay"] (pass that sub-dict, or null).</summary>
    public static Dictionary<string, bool> OptsFromCfg(IReadOnlyDictionary<string, bool>? overlaySection)
    {
        var o = new Dictionary<string, bool>(DefaultOpts);
        if (overlaySection != null)
            foreach (var kv in overlaySection) o[kv.Key] = kv.Value;
        return o;
    }

    /// <summary>
    /// lane_polygons(): lane polygons in the current frame's coordinates (follows camera motion).
    /// Pass each lane polygon's exterior ring (shapely poly.exterior.coords, closing point included).
    /// np.round is half-to-even, same as Math.Round.
    /// </summary>
    public static List<int[][]> LanePolygons(IEnumerable<Point2d[]> laneExteriors, IMotionCompensator? comp = null)
    {
        var res = new List<int[][]>();
        foreach (var ring in laneExteriors)
        {
            Point2d[] pts = ring;
            if (comp != null)
                pts = comp.PolyToCur(ring.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray());
            res.Add(RoundPts(pts));
        }
        return res;
    }

    /// <summary>zone_polygon(): speed-zone corners in the current frame (est.zone.reshape(-1, 2)).</summary>
    public static int[][] ZonePolygon(SpeedEstimator est, IMotionCompensator? comp = null)
    {
        Point2d[] pts = comp != null
            ? comp.PolyToCur(est.Zone)
            : est.Zone.Select(p => new Point2d(p.X, p.Y)).ToArray();
        return RoundPts(pts);
    }

    static int[][] RoundPts(Point2d[] pts)
        => pts.Select(p => new[] { (int)Math.Round(p.X), (int)Math.Round(p.Y) }).ToArray();

    static Point[] ToPoints(int[][] poly) => poly.Select(p => new Point(p[0], p[1])).ToArray();

    static bool Opt(IReadOnlyDictionary<string, bool> opts, string key, bool dflt)
        => opts.TryGetValue(key, out var v) ? v : dflt;

    // -----------------------------------------------------------------------------------------

    /// <summary>_tint(): translucent lane fill, alpha 0.2.</summary>
    static void Tint(Mat frame, List<int[][]>? polys, double alpha = 0.2)
    {
        if (polys == null || polys.Count == 0) return;
        using var over = frame.Clone();
        for (int i = 0; i < polys.Count; i++)
            Cv2.FillPoly(over, new[] { ToPoints(polys[i]) }, LaneColors[i % LaneColors.Length]);
        Cv2.AddWeighted(over, alpha, frame, 1 - alpha, 0, frame);
    }

    /// <summary>_corners(): corner brackets, far less clutter than full rectangles in dense traffic.</summary>
    static void Corners(Mat frame, int x1, int y1, int x2, int y2, Scalar color, int t)
    {
        int L = Math.Max(6, (int)(0.22 * Math.Min(x2 - x1, y2 - y1)));
        (int px, int py, int dx, int dy)[] corners =
            { (x1, y1, 1, 1), (x2, y1, -1, 1), (x1, y2, 1, -1), (x2, y2, -1, -1) };
        foreach (var (px, py, dx, dy) in corners)
        {
            Cv2.Line(frame, new Point(px, py), new Point(px + dx * L, py), color, t, LineTypes.AntiAlias);
            Cv2.Line(frame, new Point(px, py), new Point(px, py + dy * L), color, t, LineTypes.AntiAlias);
        }
    }

    /// <summary>_pill(): dark translucent label with coloured text segments. (x, y) = left edge, bottom edge.</summary>
    static void Pill(Mat frame, int x, int y, IReadOnlyList<(string Text, Scalar Color)> segs, double fs, int th)
    {
        int pad = Math.Max(2, (int)(fs * 5));
        var sizes = segs.Select(s => Cv2.GetTextSize(s.Text, Font, fs, th, out _)).ToArray();
        int w = sizes.Sum(s => s.Width) + 2 * pad;
        int h = sizes.Max(s => s.Height) + 2 * pad;
        int H = frame.Rows, W = frame.Cols;
        int x0 = (int)Math.Max(0, Math.Min(x, W - w));
        int y0 = (int)Math.Max(0, Math.Min(y - h, H - h));

        // Python slicing clamps; the background is only drawn when the full slice fits.
        if (x0 + w <= W && y0 + h <= H)
        {
            using var sub = new Mat(frame, new Rect(x0, y0, w, h));
            using var zeros = new Mat(sub.Size(), sub.Type(), Scalar.All(0));
            Cv2.AddWeighted(sub, 0.35, zeros, 0.65, 0, sub);
        }

        int cx = x0 + pad;
        for (int i = 0; i < segs.Count; i++)
        {
            Cv2.PutText(frame, segs[i].Text, new Point(cx, y0 + h - pad), Font, fs, segs[i].Color, th, LineTypes.AntiAlias);
            cx += sizes[i].Width;
        }
    }

    public static void DrawVehicle(Mat frame, VehicleOverlay v, IReadOnlyDictionary<string, bool> opts, LabelStyle st)
    {
        int x1 = v.Bbox[0], y1 = v.Bbox[1], x2 = v.Bbox[2], y2 = v.Bbox[3];
        bool over = v.Over, hot = v.Hot;
        bool inside = v.Inside ?? true;
        Scalar col = over ? Magenta : hot ? Orange : inside ? Green : Grey;
        if (over || hot)
            Cv2.Rectangle(frame, new Point(x1, y1), new Point(x2, y2), col, st.Bt + 1, LineTypes.AntiAlias);
        else
            Corners(frame, x1, y1, x2, y2, col, st.Bt);

        var segs = new List<(string, Scalar)> { ($"#{v.Tid}", White) };
        if (!string.IsNullOrEmpty(v.Lane))
        {
            // v["lane"].split()[-1]: last whitespace-separated token
            var parts = v.Lane.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            segs.Add((" L" + (parts.Length > 0 ? parts[^1] : ""), LaneTxt));
        }
        else if (Opt(opts, "show_reason", false) && !string.IsNullOrEmpty(v.Why))
            segs.Add(($" {v.Why}", Grey));
        if (hot) segs.Add((" CHANGED", Orange));
        if (v.Spd is double spd)
            segs.Add(($"  {spd.ToString("F0", CultureInfo.InvariantCulture)} km/h", over ? SpeedOver : SpeedOk));
        if (over) segs.Add(("  OVERSPEED", Pink));
        Pill(frame, x1, y1 - 2, segs, st.Fs, st.Th);
    }

    public static void DrawPlate(Mat frame, PlateOverlay p, LabelStyle st)
    {
        int bx1 = p.Box[0], by1 = p.Box[1], bx2 = p.Box[2], by2 = p.Box[3];
        Scalar col = p.Ok ? Green : Amber;
        Cv2.Rectangle(frame, new Point(bx1, by1), new Point(bx2, by2), col, Math.Max(1, st.Bt - 1), LineTypes.AntiAlias);
        string text = p.Ok ? p.Text : $"{p.Text}? (review)";
        Pill(frame, bx1, by1 - 2, new[] { (text, col) }, st.Fs * 0.85, st.Th);   // plates: smaller text
    }

    /// <summary>draw_frame(): draws one frame's overlay in place, honouring the hide switches.</summary>
    public static void DrawFrame(Mat frame, OverlayFrame data, IReadOnlyDictionary<string, bool> opts, LabelStyle st)
    {
        if (!Opt(opts, "hide_lanes", true))
            Tint(frame, data.Lanes);
        if (data.Zone is { Length: > 0 } && !Opt(opts, "hide_speed_zone", false))
            Cv2.Polylines(frame, new[] { ToPoints(data.Zone) }, true, ZoneColor, st.Bt, LineTypes.AntiAlias);

        bool hideOut = Opt(opts, "hide_outside", true);
        var shown = (data.Veh ?? new List<VehicleOverlay>())
            .Where(v => !(hideOut && v.Inside == false))        // v.get("inside") is False
            .ToList();
        foreach (var v in shown) DrawVehicle(frame, v, opts, st);
        if (!Opt(opts, "hide_plates", false))
            foreach (var v in shown)
                if (v.Plate != null) DrawPlate(frame, v.Plate, st);
    }

    /// <summary>render_video(): draws the saved overlay data onto the clean recording. No detection is run.</summary>
    public static string RenderVideo(string cleanPath, string dataPath, string outPath,
                                     IReadOnlyDictionary<string, bool> opts, int boxW = 900, int boxH = 640)
    {
        var d = JsonSerializer.Deserialize<OverlayFile>(File.ReadAllText(dataPath))
                ?? throw new InvalidDataException("empty overlay data file");
        var frames = d.Frames;

        using var cap = new VideoCapture(cleanPath);
        double fps = d.Fps is > 0 ? d.Fps.Value : 0;
        if (fps == 0) { fps = cap.Get(VideoCaptureProperties.Fps); }
        if (!(fps > 0)) fps = 30.0;                              // `or 30.0`
        int w = (int)cap.Get(VideoCaptureProperties.FrameWidth);
        int h = (int)cap.Get(VideoCaptureProperties.FrameHeight);
        var st = Display.GetLabelStyle(w, h, boxW, boxH);

        using var writer = new VideoWriter(outPath, VideoWriter.FourCC('m', 'p', '4', 'v'), fps, new Size(w, h));
        using var fr = new Mat();
        int i = 0;
        while (cap.Read(fr) && !fr.Empty())
        {
            if (i < frames.Count) DrawFrame(fr, frames[i], opts, st);
            writer.Write(fr);
            i++;
        }
        return outPath;
    }
}

using System.Text.Json;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>One (ts, X, Y) entry of the per-track window. X, Y are metres from the float32 homography output.</summary>
public readonly record struct SpeedSample(double Ts, double X, double Y);

/// <summary>The per-track dict from SpeedEstimator.update(): pts, speed, speed_ts, over_since, fired, last.</summary>
public sealed class SpeedTrackState
{
    public LinkedList<SpeedSample> Pts { get; } = new();          // collections.deque
    public double? Speed { get; set; }                        // None
    public double SpeedTs { get; set; } = -1e9;
    public double? OverSince { get; set; }                    // None
    public bool Fired { get; set; }
    public double Last { get; set; }
    public SpeedTrackState(double ts) => Last = ts;
}

/// <summary>
/// Line-for-line port of speed/speed_estimator.py::SpeedEstimator.
/// Homography: cv2.getPerspectiveTransform on float32 points. Zone test: cv2.pointPolygonTest.
/// Speed: least-squares slope of X(t) and Y(t) over a sliding window, hypot * 3.6.
/// </summary>
public sealed class SpeedEstimator : IDisposable
{
    readonly Mat _h;                                          // 3x3 CV_64F
    public Point2f[] Zone { get; }                            // self.zone (float32 image points)
    public double Limit { get; }
    public double Tol { get; }
    public double Window { get; }
    public double MinWindow { get; }
    public double OverS { get; }
    public bool OnlyZone { get; }
    public double MaxKmh { get; }
    public double Contact { get; }
    public Dictionary<int, SpeedTrackState> Tracks { get; } = new();
    public Dictionary<int, double> Peak { get; } = new();

    public SpeedEstimator(AutonoxConfig.SpeedCfg scfg)
    {
        if (string.IsNullOrEmpty(scfg.Calibration))
            throw new KeyNotFoundException("calibration");                    // scfg["calibration"] -> KeyError
        using var doc = JsonDocument.Parse(File.ReadAllText(scfg.Calibration));
        var cal = doc.RootElement;

        var ip = cal.GetProperty("image_points").EnumerateArray().ToArray();
        if (ip.Length != 4) throw new ArgumentException("image_points must contain exactly 4 points");
        var src = new Point2f[4];
        for (int i = 0; i < 4; i++)
        {
            var p = ip[i].EnumerateArray().ToArray();
            src[i] = new Point2f((float)ToDouble(p[0]), (float)ToDouble(p[1]));     // np.float32(...)
        }
        double w = ToDouble(cal.GetProperty("width_m")), l = ToDouble(cal.GetProperty("length_m"));
        var dst = new[]
        {
            new Point2f(0, 0), new Point2f((float)w, 0), new Point2f((float)w, (float)l), new Point2f(0, (float)l)
        };
        _h = Cv2.GetPerspectiveTransform(src, dst);
        Zone = src;

        Limit = scfg.LimitKmh; Tol = scfg.ToleranceKmh; Window = scfg.WindowS; MinWindow = scfg.MinWindowS;
        OverS = scfg.OverS; OnlyZone = scfg.OnlyInZone; MaxKmh = scfg.MaxPlausibleKmh; Contact = scfg.ContactYFrac;
    }

    static double ToDouble(JsonElement e) => e.ValueKind == JsonValueKind.String
        ? double.Parse(e.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : e.GetDouble();

    /// <summary>Returns (speed_kmh or null, over_limit, SpeedEvent or null).</summary>
    public (double? Speed, bool Over, SpeedEvent? Event) Update(
        int tid, (double X1, double Y1, double X2, double Y2) bbox, IMotionCompensator? comp,
        int idx, double ts, bool valid = true)
    {
        if (!Tracks.TryGetValue(tid, out var st)) Tracks[tid] = st = new SpeedTrackState(ts);   // setdefault
        st.Last = ts;
        SpeedEvent? ev = null;

        if (valid)
        {
            var (x1, y1, x2, y2) = bbox;
            double x = (x1 + x2) / 2, y = y1 + Contact * (y2 - y1);
            if (comp != null) (x, y) = comp.ToRef(x, y);

            bool inside = Cv2.PointPolygonTest(Zone, new Point2f((float)x, (float)y), false) >= 0;
            if (inside || !OnlyZone)
            {
                Point2f xy = Cv2.PerspectiveTransform(new[] { new Point2f((float)x, (float)y) }, _h)[0];
                var pts = st.Pts;
                pts.AddLast(new SpeedSample(ts, xy.X, xy.Y));                       // float(X), float(Y) of float32 output
                while (pts.Count > 0 && ts - pts.First!.Value.Ts > Window) pts.RemoveFirst();

                if (pts.Count >= 5 && pts.Last!.Value.Ts - pts.First!.Value.Ts >= MinWindow)
                {
                    double t0 = pts.First!.Value.Ts;
                    var t = new double[pts.Count]; var px = new double[pts.Count]; var py = new double[pts.Count];
                    int i = 0;
                    foreach (var s in pts) { t[i] = s.Ts - t0; px[i] = s.X; py[i] = s.Y; i++; }
                    double vx = Slope(t, px), vy = Slope(t, py);               // np.polyfit(t, v, 1)[0]
                    double kmh = double.Hypot(vx, vy) * 3.6;                   // np.hypot(vx, vy) * 3.6
                    if (kmh <= MaxKmh)
                    {
                        st.Speed = kmh; st.SpeedTs = ts;
                        Peak[tid] = Math.Max(Peak.TryGetValue(tid, out var pk) ? pk : 0.0, kmh);
                    }
                }
            }
            else st.Pts.Clear();                                               // left the calibrated zone
        }

        double? speed = ts - st.SpeedTs <= 0.5 ? st.Speed : null;
        bool over = speed != null && speed > Limit + Tol;
        if (over)
        {
            st.OverSince ??= ts;
            if (!st.Fired && ts - st.OverSince.Value >= OverS)
            {
                st.Fired = true;
                ev = new SpeedEvent(tid, PyMath.Round(speed!.Value, 1), Limit, PyMath.Round(ts, 2), idx);
            }
        }
        else st.OverSince = null;
        return (speed, over, ev);
    }

    /// <summary>
    /// Slope of the degree-1 least-squares fit, same quantity as np.polyfit(t, y, 1)[0].
    /// numpy solves the scaled Vandermonde system with SVD; this uses the centred closed form, which is the
    /// same estimator and agrees to ~1e-12 relative (checked against numpy on 20k random windows).
    /// </summary>
    static double Slope(double[] t, double[] y)
    {
        int n = t.Length; double tm = 0, ym = 0;
        for (int i = 0; i < n; i++) { tm += t[i]; ym += y[i]; }
        tm /= n; ym /= n;
        double sxy = 0, sxx = 0;
        for (int i = 0; i < n; i++) { double dt = t[i] - tm; sxy += dt * (y[i] - ym); sxx += dt * dt; }
        // numpy raises LinAlgError for an all-equal time axis (only reachable with min_window_s <= 0).
        if (sxx == 0) throw new InvalidOperationException("polyfit: degenerate time axis");
        return sxy / sxx;
    }

    public void Cleanup(double ts)
    {
        foreach (var k in Tracks.Where(kv => ts - kv.Value.Last > 3.0).Select(kv => kv.Key).ToList())
            Tracks.Remove(k);                                                  // Peak is intentionally kept
    }

    public void DrawZone(Mat frame, IMotionCompensator? comp = null, int? thickness = null)
    {
        Point2d[] pts = comp != null ? comp.PolyToCur(Zone) : Zone.Select(p => new Point2d(p.X, p.Y)).ToArray();
        int t = thickness is int th && th != 0 ? th : Math.Max(2, frame.Cols / 960);
        var poly = pts.Select(p => new Point((int)p.X, (int)p.Y)).ToArray();   // astype(np.int32) truncates toward 0
        Cv2.Polylines(frame, new[] { poly }, true, new Scalar(255, 255, 0), t);   // BGR (255,255,0)
    }

    public void Dispose() => _h.Dispose();
}

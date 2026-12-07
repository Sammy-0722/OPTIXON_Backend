using System.Reflection;
using OpenCvSharp;



namespace AIManagement.Api.services;

public sealed class LiveTrafficOptions
{
    public bool DoLane { get; init; } = true;
    public bool DoSpeed { get; init; } = true;
    public bool DoPlates { get; init; } = true;
    public string? LanesPath { get; init; }
    public string? SpeedPath { get; init; }
    /// <summary>true: plate OCR only runs for vehicles that have sped or changed lanes (saves a lot of CPU).</summary>
    public bool PlatesOnlyOnViolation { get; init; } = true;
    /// <summary>Per-vehicle state (plate crops etc.) is freed this many seconds after the vehicle was last seen.</summary>
    public double ForgetAfterS { get; init; } = 60;
    public bool HideLaneColors { get; init; }
    public bool HideSpeedZone { get; init; }
    public bool HideOutside { get; init; }
    public bool HidePlates { get; init; }

    // ---- per-camera overrides from the Cameras page (null = keep the value from default.yaml) ----
    /// <summary>Vehicle detection confidence threshold.</summary>
    public double? Confidence { get; init; }
    /// <summary>Speed limit in km/h.</summary>
    public double? SpeedLimitKmh { get; init; }
}

/// <summary>One tracked vehicle in the current frame: exactly what the React side needs.</summary>
public sealed record LiveVehicle(
    int Id, int[] BBox, double? SpeedKmh, bool Overspeed, int? Lane, string? LaneName,
    bool Swerving, string? Plate, string PlateStatus, bool Inside);

/// <summary>A violation. IsUpdate = true re-sends an existing speed event with a higher peak speed.</summary>
public sealed record LiveEvent(string Id, string Kind, int TrackId, double Ts, string Detail, string? ThumbBase64, bool IsUpdate);

public sealed record LiveFrameResult(OverlayFrame Overlay, IReadOnlyList<LiveVehicle> Vehicles, IReadOnlyList<LiveEvent> NewEvents);

/// <summary>
/// Push-style version of AutonoxEngine for endless live streams: call Initialize() once with the first
/// frame, then Process() for each frame. Process() draws the overlay INTO the frame you pass in
/// (or pass draw: false and call Draw() later on any frame, e.g. a fresher one for smooth video).
/// Not thread-safe: use Initialize/Process from one thread. Draw() only reads settings that never
/// change after Initialize(), so it can be called from other threads.
/// Memory stays flat: nothing per-frame is stored and vehicles not seen for ForgetAfterS seconds are dropped.
/// </summary>
public sealed class LiveTrafficEngine : IDisposable
{
    private sealed class SpeedRec { public string Id = ""; public double Value, Emitted; }

    private readonly AutonoxConfig _cfg;
    private readonly LiveTrafficOptions _opt;
    private readonly PlateModels? _models;

    private VehicleDetector? _detector;
    private LaneAssigner? _lanes;
    private LaneChangeDetector? _lcd;
    private SpeedEstimator? _sest;
    private MotionCompensator? _comp;
    private PlateDetector? _pdet;
    private PlateReader? _reader;
    private Dictionary<string, bool> _opts = new();
    private LabelStyle _style;
    private double _fps = 10;
    private int _w, _h, _edge;
    private bool _ready;

    // per-vehicle state (pruned)
    private readonly Dictionary<int, double> _lastSeen = new();
    private readonly Dictionary<int, int> _flagged = new();                       // tid -> last frame still shown as "swerving"
    private readonly HashSet<int> _violators = new();
    private readonly Dictionary<int, SpeedRec> _speedRow = new();
    private readonly Dictionary<int, List<BestObservation>> _best = new();
    private readonly Dictionary<int, PlateTrackState> _state = new();
    private readonly Dictionary<int, (double X1, double Y1, double X2, double Y2)> _rel = new();
    private readonly List<double> _speedsNow = new();

    // counters since start
    private int _uniqueTotal, _laneCount, _speedCount, _confirmedTotal, _vehiclesNow, _framesSincePrune;

    public LiveTrafficEngine(AutonoxConfig cfg, LiveTrafficOptions opt, PlateModels? plateModels)
    {
        _cfg = cfg; _opt = opt; _models = plateModels;
        if (opt.DoLane && string.IsNullOrEmpty(opt.LanesPath)) throw new ArgumentException("Lane detection needs a lane calibration file.");
        if (opt.DoSpeed && string.IsNullOrEmpty(opt.SpeedPath)) throw new ArgumentException("Speed detection needs a speed calibration file.");
        if (opt.DoPlates && plateModels is null) throw new ArgumentException("Plate reading needs plate models.");
        if (!string.IsNullOrEmpty(opt.SpeedPath)) _cfg.Speed.Calibration = opt.SpeedPath;

        // Per-camera overrides. NOTE: they change the config object you pass in, so give every engine its own AutonoxConfig.
        // The property name is looked up by name; the console shows what was applied (or "NO MATCHING SETTING").
        // (The plate format is not here: it is an OCR profile, chosen when the plate models are loaded.)
        if (opt.DoSpeed && opt.SpeedLimitKmh is { } limit)
            TrySet(_cfg.Speed, limit, "speed limit", "LimitKmh", "SpeedLimitKmh", "LimitKph", "SpeedLimit", "Limit");
    }

    /// <summary>Sets a property or field by name (first name that exists wins). Returns false if none matched.</summary>
    private static bool TrySet(object? target, object value, string label, params string[] names)
    {
        if (target is null) return false;
        var type = target.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
        try
        {
            foreach (var name in names)
            {
                var prop = type.GetProperty(name, flags);
                if (prop is { CanWrite: true })
                {
                    var t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    prop.SetValue(target, Convert.ChangeType(value, t));
                    Console.WriteLine($"[traffic] {label} = {value} ({type.Name}.{prop.Name})");
                    return true;
                }
                var field = type.GetField(name, flags);
                if (field is { IsInitOnly: false })
                {
                    var t = Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
                    field.SetValue(target, Convert.ChangeType(value, t));
                    Console.WriteLine($"[traffic] {label} = {value} ({type.Name}.{field.Name})");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[traffic] {label}: could not set ({ex.Message})");
            return false;
        }
        Console.WriteLine($"[traffic] {label}: NO MATCHING SETTING in {type.Name} (tried {string.Join(", ", names)})");
        return false;
    }

    private static T Pick<T>(double? over, T fallback) where T : struct =>
        over is { } v ? (T)Convert.ChangeType(v, typeof(T)) : fallback;

    /// <param name="fps">Rate at which you will call Process(): lane-change confirmation counts frames, so it must match.</param>
    /// <param name="refFrame">First frame of the stream: the camera-motion reference.</param>
    public void Initialize(int width, int height, double fps, Mat refFrame)
    {
        var cfg = _cfg; var ecfg = cfg.Events;
        _w = width; _h = height; _fps = fps;
        _edge = (int)(width * 0.01);
        _style = Display.GetLabelStyle(width, height);
        _opts = Overlay.OptsFromCfg(ParseOverlay(cfg.Overlay));
        // page switches override default.yaml. A key containing "hide" means true = hide; otherwise true = show.
        static bool Has(string key, string word) => key.Contains(word, StringComparison.OrdinalIgnoreCase);
        void Apply(string label, bool hide, Func<string, bool> match)
        {
            var hit = _opts.Keys.Where(match).ToList();
            foreach (var k in hit)
                _opts[k] = Has(k, "hide") ? hide : !hide;
            Console.WriteLine($"[overlay] {label}: " + (hit.Count == 0 ? "NO MATCHING KEY" : string.Join(", ", hit)));
        }
        // "outside lanes" keys also contain the word "lane", so lane colors must leave them alone
        Apply("lane colors", _opt.HideLaneColors, k => Has(k, "lane") && !Has(k, "outside"));
        Apply("speed zone", _opt.HideSpeedZone, k => Has(k, "zone"));
        Apply("vehicles outside lanes", _opt.HideOutside, k => Has(k, "outside"));
        Apply("plates", _opt.HidePlates, k => Has(k, "plate"));
        Console.WriteLine("[overlay] all keys: " + string.Join(", ", _opts.Select(kv => $"{kv.Key}={kv.Value}")));

        _detector = new VehicleDetector(new DetectorSettings(
            ModelPaths.Resolve(cfg.Detector.Model, "Export it with:  yolo export model=yolo11n.pt format=onnx imgsz=" + cfg.Detector.ImgSz),
            Pick(_opt.Confidence, cfg.Detector.Conf), cfg.Detector.Classes, cfg.Detector.ImgSz));

        if (_opt.DoLane)
        {
            _lanes = new LaneAssigner(_opt.LanesPath!);
            _lcd = new LaneChangeDetector(
                confirmFrames: (int)(fps * ecfg.ConfirmS), staleFrames: (int)(fps * 3),
                rapidS: ecfg.RapidS, initFrames: Math.Max(2, (int)(fps * ecfg.InitS)));
        }
        if (_opt.DoSpeed) _sest = new SpeedEstimator(cfg.Speed);
        if (_opt.DoPlates) { _pdet = _models!.Detector; _reader = _models.Reader; }
        if (_opt.DoLane || _opt.DoSpeed)
            _comp = MotionCompensator.Create(_opt.SpeedPath != null ? cfg.Video.MotionMask : "none", _opt.SpeedPath, refFrame);
        _ready = true;
    }

    public EngineStats Stats(double processingFps) => new()
    {
        VehiclesNow = _vehiclesNow,
        Unique = _uniqueTotal,
        LaneEvents = _laneCount,
        SpeedEvents = _speedCount,
        Plates = _confirmedTotal,
        AvgSpeed = _speedsNow.Count > 0 ? _speedsNow.Average() : null,
        Fps = processingFps,
        Progress = null,
    };

    private static Dictionary<string, bool>? ParseOverlay(Dictionary<string, object>? d) =>
        d?.ToDictionary(kv => kv.Key, kv => kv.Value is bool b ? b : bool.TryParse(kv.Value?.ToString(), out var r) && r);

    private static string ThumbB64(Mat img, int h = 64)
    {
        if (img.Empty()) return "";
        double s = (double)h / img.Rows;
        using var small = new Mat();
        Cv2.Resize(img, small, new Size(0, 0), s, s, InterpolationFlags.Area);
        Cv2.ImEncode(".jpg", small, out byte[] buf, new ImageEncodingParam(ImwriteFlags.JpegQuality, 80));
        return buf.Length > 0 ? Convert.ToBase64String(buf) : "";
    }

    /// <summary>
    /// Draws a result's overlay (lanes, speed zone, boxes, plates, with the hide switches applied) onto any frame
    /// of the same size. Lets a viewer paint the latest result on fresh frames for smooth video.
    /// </summary>
    public void Draw(Mat frame, OverlayFrame data)
    {
        if (!_ready) return;
        Overlay.DrawFrame(frame, data, _opts, _style);
    }

    /// <summary>
    /// Analyse one frame. With draw = true (default) the overlay is drawn into <paramref name="frame"/>;
    /// with draw = false the frame is left untouched and you can call Draw() yourself.
    /// </summary>
    public LiveFrameResult Process(Mat frame, int idx, double ts, bool draw = true)
    {
        if (!_ready) throw new InvalidOperationException("Call Initialize() first.");
        var pcfg = _cfg.Plates;
        int width = _w, height = _h;

        _comp?.Update(frame);
        var tracks = _detector!.Update(frame);       // analysis runs on the untouched frame; drawing happens last
        _vehiclesNow = tracks.Count;
        _speedsNow.Clear();

        var data = new OverlayFrame
        {
            Lanes = _lanes is null ? new List<int[][]>()
                : Overlay.LanePolygons(_lanes.Lanes.Select(l => l.Poly.Ring.Select(p => new Point2d(p.X, p.Y)).ToArray()), _comp),
            Zone = _sest is null ? null : Overlay.ZonePolygon(_sest, _comp),
            Veh = new List<VehicleOverlay>(),
        };
        var vehicles = new List<LiveVehicle>(tracks.Count);
        var newEvents = new List<LiveEvent>();

        foreach (var t in tracks)
        {
            int tid = t.TrackId;
            if (!_lastSeen.ContainsKey(tid)) _uniqueTotal++;
            _lastSeen[tid] = ts;

            int x1 = Math.Max(t.BBox.X1, 0), y1 = Math.Max(t.BBox.Y1, 0);
            int x2 = Math.Min(t.BBox.X2, width), y2 = Math.Min(t.BBox.Y2, height);
            int vw = x2 - x1, vh = y2 - y1;
            if (vw <= 0 || vh <= 0) continue;
            bool cut = x1 <= _edge || x2 >= width - _edge || y2 >= height - _edge;

            // ---- lane + lane-change event ----
            string? name = null; string why = cut ? "edge" : "ok"; bool inside = true; int? lane = null;
            bool laneEvent = false;
            if (_lanes is not null)
            {
                if (!cut) { var a = _lanes.AssignEx((x1, y1, x2, y2), _comp, _cfg.Events.MarginFrac); name = a.Name; why = a.Reason; }
                inside = _lanes.AssignEx((x1, y1, x2, y2), _comp, 0.0).Reason != LaneAssignment.Outside;
                lane = name is null ? null : _lanes.LaneNumber(name);
                var ev = _lcd!.Update(tid, lane, idx, ts);
                if (ev is not null)
                {
                    laneEvent = true;
                    using var roi = new Mat(frame, new Rect(x1, y1, vw, vh));
                    newEvents.Add(new LiveEvent($"LC-{++_laneCount:D4}", "lane", tid, ev.EndTs,
                        $"Lane {ev.FromLane} → {ev.ToLane}" + (ev.LanesCrossed > 1 ? "  ·  multi-lane" : "") + (ev.Rapid ? "  ·  rapid" : ""),
                        ThumbB64(roi), false));
                    _flagged[tid] = idx + (int)(_fps * 2);
                }
            }

            // ---- speed + overspeed event ----
            double? spd = null; bool over = false;
            if (_sest is not null)
            {
                var (sp, ov, sev) = _sest.Update(tid, (x1, y1, x2, y2), _comp, idx, ts, valid: !cut);
                spd = sp; over = ov;
                if (spd is not null) _speedsNow.Add(spd.Value);
                if (sev is not null)
                {
                    string Detail(double v) => $"{PyMath.Fixed(v, 0)} km/h  ·  limit {PyMath.Fixed(sev.LimitKmh, 0)}";
                    if (!_speedRow.TryGetValue(tid, out var rec))
                    {
                        using var roi = new Mat(frame, new Rect(x1, y1, vw, vh));
                        rec = new SpeedRec { Id = $"SP-{++_speedCount:D4}", Value = sev.SpeedKmh, Emitted = sev.SpeedKmh };
                        _speedRow[tid] = rec;
                        newEvents.Add(new LiveEvent(rec.Id, "speed", tid, sev.Ts, Detail(rec.Value), ThumbB64(roi), false));
                    }
                    else if (sev.SpeedKmh > rec.Value)
                    {
                        rec.Value = sev.SpeedKmh;
                        if (rec.Value - rec.Emitted >= 3)      // tell the UI about a higher peak, but not on every frame
                        {
                            rec.Emitted = rec.Value;
                            newEvents.Add(new LiveEvent(rec.Id, "speed", tid, sev.Ts, Detail(rec.Value), null, true));
                        }
                    }
                }
            }

            // a vehicle that sped or changed lanes becomes a plate candidate from now on
            if (over || laneEvent || _speedRow.ContainsKey(tid)) _violators.Add(tid);

            // ---- plate pipeline (selective) ----
            PlateOverlay? plate = null;
            if (_pdet is not null && _reader is not null)
            {
                _state.TryGetValue(tid, out var st0);
                bool wanted = !_opt.PlatesOnlyOnViolation || _violators.Contains(tid);
                if (wanted && vh >= pcfg.MinVehicleH && idx % pcfg.EveryN == 0 && st0?.Status != PlateStatus.Confirmed)
                {
                    using var vehicle = new Mat(frame, new Rect(x1, y1, vw, vh));
                    PlateDetection? pick = null;
                    foreach (var d in _pdet.Detect(vehicle))
                    {
                        int pw = d.X2 - d.X1, ph = d.Y2 - d.Y1;
                        double asp = pw / (double)Math.Max(ph, 1);
                        if (pw >= pcfg.MinPlateW && d.Conf >= pcfg.MinConf && pcfg.MinAspect <= asp && asp <= pcfg.MaxAspect
                            && (pick is null || d.Conf > pick.Value.Conf))
                            pick = d;
                    }
                    if (pick is { } p)
                    {
                        int cx1 = Math.Max(p.X1, 0), cy1 = Math.Max(p.Y1, 0), cx2 = Math.Min(p.X2, vw), cy2 = Math.Min(p.Y2, vh);
                        if (cx2 > cx1 && cy2 > cy1)
                        {
                            using var view = new Mat(vehicle, new Rect(cx1, cy1, cx2 - cx1, cy2 - cy1));
                            var crop = view.Clone();
                            double score = PlateQuality.QualityScore(crop).Score;
                            _rel[tid] = (p.X1 / (double)vw, p.Y1 / (double)vh, p.X2 / (double)vw, p.Y2 / (double)vh);
                            if (!_best.TryGetValue(tid, out var lst)) _best[tid] = lst = new List<BestObservation>();
                            if (lst.Count < pcfg.KeepTop || score > lst[^1].Score)
                            {
                                lst.Add(new BestObservation { Score = score, Crop = crop, Read = _reader.Read(crop) });
                                var sorted = lst.OrderByDescending(b => b.Score).ToList();
                                lst.Clear(); lst.AddRange(sorted);
                                for (int i = pcfg.KeepTop; i < lst.Count; i++) lst[i].Crop?.Dispose();
                                if (lst.Count > pcfg.KeepTop) lst.RemoveRange(pcfg.KeepTop, lst.Count - pcfg.KeepTop);
                                var (s, pl) = _reader.Decide(lst.Select(b => b.Read));
                                if (s == PlateStatus.Confirmed && st0?.Status != PlateStatus.Confirmed) _confirmedTotal++;
                                _state[tid] = new PlateTrackState { Status = s, Plate = pl };
                            }
                            else crop.Dispose();
                        }
                    }
                }
                if (_rel.TryGetValue(tid, out var rel) && _state.TryGetValue(tid, out var st) && !string.IsNullOrEmpty(st.Plate))
                {
                    plate = new PlateOverlay
                    {
                        Box = new[] { x1 + (int)(rel.X1 * vw), y1 + (int)(rel.Y1 * vh), x1 + (int)(rel.X2 * vw), y1 + (int)(rel.Y2 * vh) },
                        Text = st.Plate!,
                        Ok = st.Status == PlateStatus.Confirmed,
                    };
                }
            }

            bool hot = _flagged.TryGetValue(tid, out var fl) && fl >= idx;
            data.Veh.Add(new VehicleOverlay
            {
                Tid = tid,
                Bbox = new[] { x1, y1, x2, y2 },
                Inside = inside,
                Lane = name,
                Why = why,
                Hot = hot,
                Spd = spd is null ? null : PyMath.Round(spd.Value, 1),
                Over = over,
                Plate = plate,
            });
            _state.TryGetValue(tid, out var stNow);
            vehicles.Add(new LiveVehicle(tid, new[] { x1, y1, x2, y2 },
                spd is null ? null : PyMath.Round(spd.Value, 1), over, lane, name, hot,
                string.IsNullOrEmpty(stNow?.Plate) ? null : stNow!.Plate,
                stNow?.Status is { Length: > 0 } s2 ? s2 : "NONE", inside));
        }

        if (draw) Overlay.DrawFrame(frame, data, _opts, _style);
        _lcd?.Cleanup(idx);
        _sest?.Cleanup(ts);
        if (++_framesSincePrune >= 100) { _framesSincePrune = 0; Prune(ts); }
        return new LiveFrameResult(data, vehicles, newEvents);
    }

    /// <summary>Frees everything held for vehicles that have left the scene (keeps memory flat on endless streams).</summary>
    private void Prune(double ts)
    {
        foreach (var tid in _lastSeen.Where(kv => ts - kv.Value > _opt.ForgetAfterS).Select(kv => kv.Key).ToList())
        {
            if (_best.Remove(tid, out var lst)) foreach (var b in lst) b.Crop?.Dispose();
            _lastSeen.Remove(tid); _flagged.Remove(tid); _violators.Remove(tid);
            _speedRow.Remove(tid); _state.Remove(tid); _rel.Remove(tid);
        }
    }

    public void Dispose()
    {
        foreach (var lst in _best.Values) foreach (var b in lst) b.Crop?.Dispose();
        _best.Clear();
        _comp?.Dispose();
        _sest?.Dispose();
        _detector?.Dispose();
        // plate models are shared and owned by PlateModelsService: not disposed here
    }
}
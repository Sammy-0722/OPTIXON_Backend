using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AIManagement.Api.services;

// ─────────────────────────────────────────────────────────────────────────────
//  Port of detection/vehicle_detector.py  (class VehicleTracker)
//
//  The Python version was a thin wrapper around ultralytics' model.track(...).
//  Here every step that ultralytics did behind the scenes is written out:
//      1. letterbox preprocessing   2. ONNX inference   3. confidence + class filter
//      4. class-agnostic NMS        5. scale boxes back to the original frame
//      6. give each vehicle a persistent track id
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The values the Python code read from cfg["detector"].
/// (AutonoxConfig wasn't part of the upload, so they are passed in explicitly;
/// map them from your config class when you construct the detector.)
/// </summary>
/// <param name="ModelPath">cfg["detector"]["model"]  - path to the exported .onnx file</param>
/// <param name="Conf">cfg["detector"]["conf"]   - minimum confidence score</param>
/// <param name="Classes">cfg["detector"]["classes"] - class ids to keep (empty = keep all)</param>
/// <param name="ImgSz">cfg["detector"]["imgsz"]   - square network input size, e.g. 640</param>
/// <param name="IouThreshold">NMS overlap limit. 0.7 is the ultralytics default used by model.track</param>
/// <param name="MaxDet">Max boxes kept per frame. 300 is the ultralytics default</param>
public sealed record DetectorSettings(
    string ModelPath,
    double Conf,
    IReadOnlyList<int> Classes,
    int ImgSz,
    double IouThreshold = 0.7,
    int MaxDet = 300);

/// <summary>
/// Same fields as the dicts returned by Python's update():
/// track_id, cls, conf, bbox (x1, y1, x2, y2). BBox is whole pixels (Python did tuple(map(int, box))).
/// </summary>
public sealed record TrackedVehicle(int TrackId, string Cls, double Conf, (int X1, int Y1, int X2, int Y2) BBox);

/// <summary>A box before tracking. Coordinates are floats; ClassId is the YOLO class number.</summary>
internal readonly record struct RawDetection(double X1, double Y1, double X2, double Y2, double Conf, int ClassId);

public sealed class VehicleDetector : IDisposable
{
    private const int PadGray = 114;               // grey used to fill the letterbox borders (ultralytics default)
    private const int MaxNmsCandidates = 30000;    // ultralytics limit on boxes entering NMS

    private readonly DetectorSettings _s;
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inW, _inH;
    private readonly HashSet<int> _classFilter;
    private readonly Dictionary<int, string> _names;
    private readonly IouTracker _tracker = new();

    public VehicleDetector(DetectorSettings settings)
    {
        _s = settings;
        _classFilter = new HashSet<int>(settings.Classes ?? Array.Empty<int>());
        _session = new InferenceSession(settings.ModelPath);

        _inputName = _session.InputMetadata.Keys.First();
        int[] dims = _session.InputMetadata[_inputName].Dimensions;   // [1, 3, H, W]; -1 means "any size"
        _inH = dims.Length == 4 && dims[2] > 0 ? dims[2] : settings.ImgSz;
        _inW = dims.Length == 4 && dims[3] > 0 ? dims[3] : settings.ImgSz;

        _names = ReadClassNames(_session);
    }

    /// <summary>
    /// Python: update(frame). Pass one BGR frame (a normal OpenCvSharp Mat from VideoCapture).
    /// Call it once per frame, in order, so track ids stay consistent (Python's persist=True).
    /// </summary>
    public List<TrackedVehicle> Update(Mat frame)
    {
        if (frame.Empty() || frame.Channels() != 3)
            throw new ArgumentException("Expected a non-empty 3-channel BGR frame.", nameof(frame));

        List<RawDetection> detections = Detect(frame);
        List<(RawDetection Det, int Id)> tracked = _tracker.Update(detections);

        var output = new List<TrackedVehicle>(tracked.Count);
        foreach (var (d, id) in tracked)
        {
            string name = _names.TryGetValue(d.ClassId, out var n) ? n : d.ClassId.ToString();
            // (int) cast truncates, same as Python's int(box)
            output.Add(new TrackedVehicle(id, name, d.Conf, ((int)d.X1, (int)d.Y1, (int)d.X2, (int)d.Y2)));
        }
        return output;
    }

    /// <summary>Forget all tracks (call when you start a new video).</summary>
    public void ResetTracking() => _tracker.Reset();

    public void Dispose() => _session.Dispose();

    // ═════════════════════════════════════════════════════════════════════════
    //  Detection  (what model.predict did inside model.track)
    // ═════════════════════════════════════════════════════════════════════════

    private List<RawDetection> Detect(Mat frame)
    {
        // 1) Preprocess
        DenseTensor<float> input = Preprocess(frame, out double gain, out int padX, out int padY);

        // 2) Inference
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
        Tensor<float> output = results.First().AsTensor<float>();
        int[] od = output.Dimensions.ToArray();
        if (od.Length != 3)
            throw new InvalidOperationException(
                $"Unexpected output shape [{string.Join(",", od)}]. Expected a YOLOv8/YOLO11 style [1, 4+classes, anchors].");

        // YOLOv8/11 exports are [1, 4+nc, anchors] (e.g. [1,84,8400]). Handle the transposed layout too.
        bool channelsFirst = od[1] < od[2];
        int channels = channelsFirst ? od[1] : od[2];
        int anchors = channelsFirst ? od[2] : od[1];
        int numClasses = channels - 4;
        float[] data = output.ToArray();

        float At(int attr, int anchor) => channelsFirst ? data[attr * anchors + anchor] : data[anchor * channels + attr];

        // 3) Confidence + class filter
        var candidates = new List<RawDetection>();
        for (int i = 0; i < anchors; i++)
        {
            int bestClass = 0;
            float bestScore = float.MinValue;
            for (int c = 0; c < numClasses; c++)
            {
                float score = At(4 + c, i);
                if (score > bestScore) { bestScore = score; bestClass = c; }
            }

            if (bestScore <= _s.Conf) continue;                                         // too unsure
            if (_classFilter.Count > 0 && !_classFilter.Contains(bestClass)) continue;  // not a class we want

            // The model gives centre-x, centre-y, width, height -> convert to corners
            double cx = At(0, i), cy = At(1, i), w = At(2, i), h = At(3, i);
            candidates.Add(new RawDetection(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2, bestScore, bestClass));
        }

        // 4) Non-Maximum Suppression (still in letterboxed coordinates)
        List<RawDetection> kept = Nms(candidates);

        // 5) Scale back to the original frame: remove padding, undo resize, clip to the image
        int fw = frame.Cols, fh = frame.Rows;
        var scaled = new List<RawDetection>(kept.Count);
        foreach (var d in kept)
        {
            scaled.Add(d with
            {
                X1 = Math.Clamp((d.X1 - padX) / gain, 0, fw),
                Y1 = Math.Clamp((d.Y1 - padY) / gain, 0, fh),
                X2 = Math.Clamp((d.X2 - padX) / gain, 0, fw),
                Y2 = Math.Clamp((d.Y2 - padY) / gain, 0, fh),
            });
        }
        return scaled;
    }

    /// <summary>
    /// "Letterbox": shrink the frame to fit inside the square network input while keeping its shape,
    /// then fill the leftover space with grey. Finally turn it into the float tensor YOLO expects.
    /// </summary>
    private DenseTensor<float> Preprocess(Mat frame, out double gain, out int padX, out int padY)
    {
        int h = frame.Rows, w = frame.Cols;

        gain = Math.Min((double)_inH / h, (double)_inW / w);          // how much we shrink / grow
        int newW = (int)Math.Round(w * gain);
        int newH = (int)Math.Round(h * gain);

        double dw = (_inW - newW) / 2.0;                              // spare space, split left/right
        double dh = (_inH - newH) / 2.0;                              // spare space, split top/bottom
        padY = (int)Math.Round(dh - 0.1);
        int bottom = (int)Math.Round(dh + 0.1);
        padX = (int)Math.Round(dw - 0.1);
        int right = (int)Math.Round(dw + 0.1);

        using var resized = new Mat();
        if (newW != w || newH != h)
            Cv2.Resize(frame, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Linear);
        else
            frame.CopyTo(resized);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(resized, padded, padY, bottom, padX, right,
                           BorderTypes.Constant, new Scalar(PadGray, PadGray, PadGray));
        if (padded.Rows != _inH || padded.Cols != _inW)
            throw new InvalidOperationException("Letterbox produced the wrong size; check ImgSz vs. model input.");

        using var rgb = new Mat();
        Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGR2RGB);     // OpenCV is BGR, YOLO wants RGB
        using var f32 = new Mat();
        rgb.ConvertTo(f32, MatType.CV_32FC3, 1.0 / 255.0);           // 0..255  ->  0..1

        // Mat memory is [pixel][R,G,B]; the network wants [R plane][G plane][B plane]
        int plane = _inH * _inW;
        var hwc = new float[plane * 3];
        Marshal.Copy(f32.Data, hwc, 0, hwc.Length);

        var tensor = new DenseTensor<float>(new[] { 1, 3, _inH, _inW });
        Span<float> span = tensor.Buffer.Span;
        for (int p = 0; p < plane; p++)
        {
            span[p] = hwc[p * 3];
            span[plane + p] = hwc[p * 3 + 1];
            span[2 * plane + p] = hwc[p * 3 + 2];
        }
        return tensor;
    }

    /// <summary>
    /// Greedy NMS, class-agnostic (Python: agnostic_nms=True): highest score wins, and any box that
    /// overlaps a winner by more than IouThreshold is thrown away, whatever its class label is.
    /// </summary>
    private List<RawDetection> Nms(List<RawDetection> boxes)
    {
        boxes.Sort((a, b) => b.Conf.CompareTo(a.Conf));
        if (boxes.Count > MaxNmsCandidates)
            boxes.RemoveRange(MaxNmsCandidates, boxes.Count - MaxNmsCandidates);

        var keep = new List<RawDetection>();
        foreach (var box in boxes)
        {
            bool suppressed = false;
            foreach (var winner in keep)
            {
                if (IouTracker.Iou(box, winner) > _s.IouThreshold) { suppressed = true; break; }
            }
            if (suppressed) continue;

            keep.Add(box);
            if (keep.Count >= _s.MaxDet) break;
        }
        return keep;
    }

    /// <summary>Ultralytics stores class names in the ONNX metadata as text like {0: 'person', 2: 'car'}.</summary>
    private static Dictionary<int, string> ReadClassNames(InferenceSession session)
    {
        var names = new Dictionary<int, string>();
        if (session.ModelMetadata.CustomMetadataMap.TryGetValue("names", out string? raw) && raw != null)
        {
            foreach (Match m in Regex.Matches(raw, @"(\d+)\s*:\s*(?:'([^']*)'|""([^""]*)"")"))
            {
                int id = int.Parse(m.Groups[1].Value);
                names[id] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            }
        }
        return names;   // empty -> class ids are shown as numbers
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Tracking  (replaces ultralytics' ByteTrack / BoT-SORT - see notes)
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// A deliberately simple tracker: each new box is matched to the previous frame's box it overlaps
    /// the most (IoU). No Kalman filter, no appearance model. Good for steady traffic video.
    /// </summary>
    private sealed class IouTracker
    {
        private const double MatchIou = 0.3;     // min overlap to count as "same vehicle"
        private const int MaxLostFrames = 30;    // forget a vehicle after this many frames unseen

        private sealed class Track
        {
            public int Id;
            public RawDetection Last;
            public int Lost;
        }

        private readonly List<Track> _tracks = new();
        private int _nextId = 1;                 // ultralytics ids start at 1

        public void Reset() { _tracks.Clear(); _nextId = 1; }

        public List<(RawDetection Det, int Id)> Update(List<RawDetection> detections)
        {
            // All (track, detection) pairs that overlap enough, best overlap first
            var pairs = new List<(int T, int D, double Iou)>();
            for (int t = 0; t < _tracks.Count; t++)
                for (int d = 0; d < detections.Count; d++)
                {
                    double iou = Iou(_tracks[t].Last, detections[d]);
                    if (iou >= MatchIou) pairs.Add((t, d, iou));
                }
            pairs.Sort((a, b) => b.Iou.CompareTo(a.Iou));

            var ids = new int[detections.Count];
            var trackUsed = new bool[_tracks.Count];
            var detUsed = new bool[detections.Count];

            foreach (var (t, d, _) in pairs)
            {
                if (trackUsed[t] || detUsed[d]) continue;
                trackUsed[t] = detUsed[d] = true;
                _tracks[t].Last = detections[d];
                _tracks[t].Lost = 0;
                ids[d] = _tracks[t].Id;
            }

            // Tracks nobody matched: count a missed frame, drop if gone too long
            for (int t = _tracks.Count - 1; t >= 0; t--)
                if (!trackUsed[t] && ++_tracks[t].Lost > MaxLostFrames)
                    _tracks.RemoveAt(t);

            // Detections nobody matched: brand-new vehicles
            for (int d = 0; d < detections.Count; d++)
            {
                if (detUsed[d]) continue;
                var track = new Track { Id = _nextId++, Last = detections[d] };
                _tracks.Add(track);
                ids[d] = track.Id;
            }

            var result = new List<(RawDetection, int)>(detections.Count);
            for (int d = 0; d < detections.Count; d++) result.Add((detections[d], ids[d]));
            return result;
        }

        /// <summary>Intersection-over-Union: overlap area divided by combined area (0 = apart, 1 = identical).</summary>
        public static double Iou(RawDetection a, RawDetection b)
        {
            double ix = Math.Max(0, Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1));
            double iy = Math.Max(0, Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1));
            double inter = ix * iy;
            double union = (a.X2 - a.X1) * (a.Y2 - a.Y1) + (b.X2 - b.X1) * (b.Y2 - b.Y1) - inter;
            return union <= 0 ? 0 : inter / union;
        }
    }
}

using System.Text.Json;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>
/// Port of video/motion.py. Estimates how the current frame is shifted relative to the reference frame
/// (ORB features + RANSAC homography). H maps current-frame pixels to reference-frame pixels.
/// </summary>
/// <summary>Camera-motion compensation used by lanes, speed and the overlay.</summary>
public interface IMotionCompensator
{
    /// <summary>comp.to_ref(x, y): current-frame point -> reference-frame point.</summary>
    (double X, double Y) ToRef(double x, double y);
    /// <summary>comp.poly_to_cur(pts): reference-frame polygon -> current frame (Nx2).</summary>
    Point2d[] PolyToCur(Point2f[] pts);
}

public sealed class MotionCompensator : IMotionCompensator, IDisposable
{
    private readonly ORB _orb;
    private readonly BFMatcher _bf;
    private readonly Mat? _mask;                    // 255 = use, 0 = ignore
    private readonly KeyPoint[] _kpRef;
    private readonly Mat _desRef;
    private readonly int _w, _h, _minInliers;
    private readonly double _maxShift;
    private double[] _H = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };   // row-major 3x3

    public bool Ok { get; private set; } = true;
    public int Inliers { get; private set; }

    public MotionCompensator(Mat refFrame, int nfeatures = 4000, int minInliers = 15, double maxShift = 0.30, Mat? mask = null)
    {
        _mask = mask;
        _orb = ORB.Create(nfeatures);
        _bf = new BFMatcher(NormTypes.Hamming, crossCheck: true);
        using var gray = new Mat();
        Cv2.CvtColor(refFrame, gray, ColorConversionCodes.BGR2GRAY);
        _desRef = new Mat();
        Detect(gray, out _kpRef, _desRef);
        _h = gray.Rows; _w = gray.Cols;
        _minInliers = minInliers; _maxShift = maxShift;
    }

    /// <summary>make_compensator(cfg, ref_frame). motionMask is cfg video.motion_mask ("none" | "speed_zone").</summary>
    public static MotionCompensator Create(string? motionMask, string? speedCalibrationPath, Mat refFrame)
    {
        Mat? mask = null;
        if (motionMask == "speed_zone")
        {
            if (string.IsNullOrEmpty(speedCalibrationPath))
                throw new InvalidOperationException("motion_mask is speed_zone but there is no speed calibration file.");
            using var doc = JsonDocument.Parse(File.ReadAllText(speedCalibrationPath));
            var pts = doc.RootElement.GetProperty("image_points").EnumerateArray()
                .Select(p => new Point((int)p[0].GetDouble(), (int)p[1].GetDouble()))   // np.int32 truncates
                .ToArray();
            mask = new Mat(refFrame.Rows, refFrame.Cols, MatType.CV_8UC1, Scalar.All(255));
            Cv2.FillPoly(mask, new[] { pts }, Scalar.All(0));
        }
        return new MotionCompensator(refFrame, mask: mask);
    }

    private void Detect(Mat gray, out KeyPoint[] kp, Mat des)
    {
        // a null Mat must not be converted to InputArray, so the two cases are separate calls
        if (_mask is null) _orb.DetectAndCompute(gray, null, out kp, des);
        else _orb.DetectAndCompute(gray, _mask, out kp, des);
    }

    public void Update(Mat frame)
    {
        using var gray = new Mat();
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        using var des = new Mat();
        Detect(gray, out var kp, des);
        Ok = false;
        if (des.Empty() || _desRef.Empty()) return;

        var m = _bf.Match(des, _desRef).OrderBy(x => x.Distance).Take(400).ToArray();
        if (m.Length < _minInliers) return;

        var src = m.Select(x => new Point2d(kp[x.QueryIdx].Pt.X, kp[x.QueryIdx].Pt.Y)).ToArray();
        var dst = m.Select(x => new Point2d(_kpRef[x.TrainIdx].Pt.X, _kpRef[x.TrainIdx].Pt.Y)).ToArray();
        using var inl = new Mat();
        using var hm = Cv2.FindHomography(src, dst, HomographyMethods.Ransac, 3.0, inl);
        if (hm.Empty()) return;
        int n = Cv2.CountNonZero(inl);
        if (n < _minInliers) return;

        var H = new double[9];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) H[r * 3 + c] = hm.Get<double>(r, c);
        if (MaxShiftPx(H) > _maxShift * _w) return;          // reject wild estimates

        _H = H; Ok = true; Inliers = n;
    }

    public double MaxShiftPx(double[]? H = null)
    {
        H ??= _H;
        var corners = new (double X, double Y)[] { (0, 0), (_w, 0), (_w, _h), (0, _h) };
        double best = 0;
        foreach (var (cx, cy) in corners)
        {
            var (px, py) = Apply(H, cx, cy);
            best = Math.Max(best, Math.Max(Math.Abs(px - cx), Math.Abs(py - cy)));
        }
        return best;
    }

    // cv2.perspectiveTransform on one point
    private static (double X, double Y) Apply(double[] H, double x, double y)
    {
        double w = H[6] * x + H[7] * y + H[8];
        w = Math.Abs(w) > double.Epsilon ? 1.0 / w : 0.0;
        return ((H[0] * x + H[1] * y + H[2]) * w, (H[3] * x + H[4] * y + H[5]) * w);
    }

    private static double[] Inverse(double[] a)
    {
        double det = a[0] * (a[4] * a[8] - a[5] * a[7]) - a[1] * (a[3] * a[8] - a[5] * a[6]) + a[2] * (a[3] * a[7] - a[4] * a[6]);
        if (det == 0) throw new InvalidOperationException("Singular homography.");
        double id = 1.0 / det;
        return new[]
        {
            (a[4]*a[8]-a[5]*a[7])*id, (a[2]*a[7]-a[1]*a[8])*id, (a[1]*a[5]-a[2]*a[4])*id,
            (a[5]*a[6]-a[3]*a[8])*id, (a[0]*a[8]-a[2]*a[6])*id, (a[2]*a[3]-a[0]*a[5])*id,
            (a[3]*a[7]-a[4]*a[6])*id, (a[1]*a[6]-a[0]*a[7])*id, (a[0]*a[4]-a[1]*a[3])*id,
        };
    }

    /// <summary>comp.to_ref(x, y): current-frame point -> reference-frame point.</summary>
    public (double X, double Y) ToRef(double x, double y) => Apply(_H, x, y);

    /// <summary>comp.poly_to_cur(pts): reference-frame polygon -> current frame.</summary>
    public Point2d[] PolyToCur(Point2f[] pts)
    {
        var inv = Inverse(_H);
        return pts.Select(p => { var (x, y) = Apply(inv, p.X, p.Y); return new Point2d(x, y); }).ToArray();
    }

    public void Dispose()
    {
        _orb.Dispose(); _bf.Dispose(); _desRef.Dispose(); _mask?.Dispose();
    }
}

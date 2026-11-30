using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>Result of display.label_style(): {"k", "fs", "th", "bt"}.</summary>
public readonly record struct LabelStyle(double K, double Fs, int Th, int Bt);

/// <summary>Port of video/display.py.</summary>
public static class Display
{
    public const HersheyFonts Font = HersheyFonts.HersheySimplex;

    /// <summary>
    /// display.fit(): returns (display_image, scale). Only shrinks, never enlarges.
    /// Like the Python version, when no shrink is needed the SAME Mat is returned (not a copy),
    /// so only dispose the result if it is not the instance you passed in.
    /// </summary>
    public static (Mat Image, double Scale) Fit(Mat img, int maxW = 1280, int maxH = 720)
    {
        int h = img.Rows, w = img.Cols;
        double s = Math.Min(1.0, Math.Min((double)maxW / w, (double)maxH / h));
        if (s < 1.0)
        {
            var dst = new Mat();
            Cv2.Resize(img, dst, new Size(0, 0), s, s, InterpolationFlags.Area);
            return (dst, s);
        }
        return (img, s);
    }

    /// <summary>display.show(): cv2.imshow of the fitted image.</summary>
    public static void Show(string name, Mat img, int maxW = 1280, int maxH = 720)
    {
        var (disp, _) = Fit(img, maxW, maxH);
        Cv2.ImShow(name, disp);
        if (!ReferenceEquals(disp, img)) disp.Dispose();
    }

    /// <summary>display.draw_scale(): how much a w x h frame is shrunk to fit the display box (never below 1).</summary>
    public static double DrawScale(int w, int h, int boxW = 900, int boxH = 640)
        => Math.Max(1.0, Math.Max((double)w / boxW, (double)h / boxH));

    /// <summary>
    /// display.label_style(): text size and line thickness that look the same on screen for any video size.
    /// Math.Round uses banker's rounding by default, identical to Python's round().
    /// </summary>
    public static LabelStyle GetLabelStyle(int w, int h, int boxW = 900, int boxH = 640)
    {
        double k = DrawScale(w, h, boxW, boxH);
        return new LabelStyle(
            K: k,
            Fs: 0.42 * k,
            Th: Math.Max(1, (int)Math.Round(0.8 * k)),
            Bt: Math.Max(1, (int)Math.Round(1.2 * k)));
    }

    /// <summary>display.put_text(): text with a dark outline, readable on any background.</summary>
    public static void PutText(Mat frame, string text, int x, int y, Scalar color, double scale, int thick)
    {
        Cv2.PutText(frame, text, new Point(x, y), Font, scale, new Scalar(0, 0, 0), thick + 2, LineTypes.AntiAlias);
        Cv2.PutText(frame, text, new Point(x, y), Font, scale, color, thick, LineTypes.AntiAlias);
    }
}
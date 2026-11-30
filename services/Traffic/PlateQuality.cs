using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>C# port of plate_quality.py.</summary>
public static class PlateQuality
{
    /// <summary>Variance of the Laplacian: higher means sharper, low means blurry. Expects a 3-channel BGR image.</summary>
    public static double Sharpness(Mat img)
    {
        using var gray = new Mat();
        Cv2.CvtColor(img, gray, ColorConversionCodes.BGR2GRAY);
        using var lap = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_64F);          // ksize=1, Reflect101 border: same as cv2 defaults
        Cv2.MeanStdDev(lap, out _, out Scalar std);        // population std, same as numpy .var()
        return std.Val0 * std.Val0;
    }

    /// <summary>Wide AND sharp plates score higher. Returns (score, sharpness).</summary>
    public static (double Score, double Sharpness) QualityScore(Mat crop)
    {
        int h = crop.Rows, w = crop.Cols;
        if (w < 10 || h < 5) return (0.0, 0.0);
        double s = Sharpness(crop);
        return (w * (s / (s + 100.0)), s);
    }
}

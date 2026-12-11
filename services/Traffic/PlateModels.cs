namespace AIManagement.Api.services;

/// <summary>
/// Resolves model paths. configs say "yolo11n.pt"; .NET needs the exported "yolo11n.onnx".
/// A relative path is tried under every search root, then as &lt;root&gt;/models/&lt;fileName&gt; under every root.
/// </summary>
internal static class ModelPaths
{
    public static string Resolve(string configured, string exportHint, IReadOnlyList<string>? roots = null)
    {
        roots ??= new[] { Directory.GetCurrentDirectory() };

        var p = configured.EndsWith(".pt", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(configured, ".onnx") : configured;

        var tried = new List<string>();
        foreach (var candidate in Candidates(p, roots))
        {
            tried.Add(candidate);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(
            $"Model file not found: {p}. Looked in: {string.Join("; ", tried)}. {exportHint}");
    }

    private static IEnumerable<string> Candidates(string p, IReadOnlyList<string> roots)
    {
        if (Path.IsPathRooted(p)) yield return Path.GetFullPath(p);
        else foreach (var root in roots) yield return Path.GetFullPath(Path.Combine(root, p));

        var name = Path.GetFileName(p);                                  // also look in <root>/models
        foreach (var root in roots) yield return Path.GetFullPath(Path.Combine(root, "models", name));
    }
}

/// <summary>The plate detector + OCR sessions for one OCR profile.</summary>
public sealed class PlateModels : IDisposable
{
    public PlateDetector Detector { get; }
    public PlateReader Reader { get; }
    private PlateModels(PlateDetector d, PlateReader r) { Detector = d; Reader = r; }

    public static PlateModels Load(AutonoxConfig cfg, IReadOnlyList<string>? searchRoots = null)
    {
        var p = cfg.Plates; var o = p.Ocr;
        string det = ModelPaths.Resolve(p.Model,
            "Export it with:  yolo export model=models/plate_detector.pt format=onnx imgsz=" + p.ImgSz, searchRoots);
        if (string.IsNullOrEmpty(o.OnnxPath))
            throw new InvalidOperationException(
                "Plate reading needs plates.ocr.onnx_path (plus alphabet, max_plate_slots, regions) in configs/default.yaml. " +
                "Until then, turn plate reading off.");
        string ocr = ModelPaths.Resolve(o.OnnxPath, "Copy the OCR model's .onnx file there.", searchRoots);

        var pc = new PlatesConfig
        {
            Model = det, Conf = (float)p.Conf, ImgSz = p.ImgSz, OcrProfile = p.OcrProfile,
            OcrProfiles = p.OcrProfiles.ToDictionary(kv => kv.Key,
                kv => new OcrSettings { Regex = kv.Value.Regex, ExpectedRegion = kv.Value.ExpectedRegion }),
            Ocr = new OcrSettings
            {
                MinRegionP = o.MinRegionP, AgreeMinCharP = o.AgreeMinCharP, MinAgree = o.MinAgree,
                OnnxPath = ocr, Alphabet = o.Alphabet, PadChar = o.PadChar, MaxPlateSlots = o.MaxPlateSlots,
                ImgHeight = o.ImgHeight, ImgWidth = o.ImgWidth, ColorMode = o.ColorMode, Regions = o.Regions,
            },
        };
        var detector = new PlateDetector(pc);
        try { return new PlateModels(detector, new PlateReader(pc)); }
        catch { detector.Dispose(); throw; }
    }

    public void Dispose() { Detector.Dispose(); Reader.Dispose(); }
}

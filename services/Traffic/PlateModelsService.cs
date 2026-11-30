using System.Collections.Concurrent;

namespace AIManagement.Api.services;

/// <summary>Resolves model paths. configs say "yolo11n.pt"; .NET needs the exported "yolo11n.onnx".</summary>
internal static class ModelPaths
{
    public static string Resolve(string configured, string exportHint)
    {
        var p = configured.EndsWith(".pt", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(configured, ".onnx") : configured;
        if (File.Exists(p)) return p;
        var alt = Path.Combine("models", Path.GetFileName(p));      // also look in ./models
        if (File.Exists(alt)) return alt;
        throw new FileNotFoundException($"Model file not found: {Path.GetFullPath(p)}. {exportHint}");
    }
}

/// <summary>The plate detector + OCR sessions for one OCR profile.</summary>
public sealed class PlateModels : IDisposable
{
    public PlateDetector Detector { get; }
    public PlateReader Reader { get; }
    private PlateModels(PlateDetector d, PlateReader r) { Detector = d; Reader = r; }

    public static PlateModels Load(AutonoxConfig cfg)
    {
        var p = cfg.Plates; var o = p.Ocr;
        string det = ModelPaths.Resolve(p.Model,
            "Export it with:  yolo export model=models/plate_detector.pt format=onnx imgsz=" + p.ImgSz);
        if (string.IsNullOrEmpty(o.OnnxPath))
            throw new InvalidOperationException(
                "Plate reading needs plates.ocr.onnx_path (plus alphabet, max_plate_slots, regions) in configs/default.yaml. " +
                "Until then, turn plate reading off.");
        string ocr = ModelPaths.Resolve(o.OnnxPath, "Copy the OCR model's .onnx file there.");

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

/// <summary>Singleton service: loads the plate models once per OCR profile and shares them between analyses.</summary>
public sealed class PlateModelsService : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<PlateModels>> _models = new();

    public PlateModels Get(string profile) =>
        _models.GetOrAdd(profile ?? "", pr => new Lazy<PlateModels>(() =>
        {
            var cfg = AutonoxConfig.Load("configs/default.yaml");
            if (!string.IsNullOrEmpty(pr)) cfg.Plates.OcrProfile = pr;
            return PlateModels.Load(cfg);
        }, LazyThreadSafetyMode.PublicationOnly)).Value;       // a failed load is retried, not cached

    public void Dispose()
    {
        foreach (var l in _models.Values) if (l.IsValueCreated) l.Value.Dispose();
    }
}

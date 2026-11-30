using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AIManagement.Api.services;

/// <summary>Mirrors configs/default.yaml (YAML names are the underscored form of these property names).
/// Defaults match the .get(key, default) calls in the Python code.</summary>
public sealed class AutonoxConfig
{
    public VideoCfg Video { get; set; } = new();
    public SpeedCfg Speed { get; set; } = new();
    public DetectorCfg Detector { get; set; } = new();
    public EventsCfg Events { get; set; } = new();
    public PlatesCfg Plates { get; set; } = new();
    public Dictionary<string, object>? Overlay { get; set; }

    public sealed class VideoCfg
    {
        /// <summary>none | speed_zone (mask out the speed zone for motion compensation)</summary>
        public string? MotionMask { get; set; } = "none";
    }

    /// <summary>Keys read by speed_estimator.py with the same defaults as scfg.get(key, default).</summary>
    public sealed class SpeedCfg
    {
        public string? Calibration { get; set; }        // set by the engine from the chosen speed json
        public double LimitKmh { get; set; } = 50;
        public double ToleranceKmh { get; set; } = 0;
        public double WindowS { get; set; } = 1.0;
        public double MinWindowS { get; set; } = 0.5;
        public double OverS { get; set; } = 0.5;
        public bool OnlyInZone { get; set; } = true;
        public double MaxPlausibleKmh { get; set; } = 250;
        public double ContactYFrac { get; set; } = 1.0;
    }

    public sealed class DetectorCfg
    {
        /// <summary>A .pt name is accepted: the engine looks for the exported .onnx with the same name.</summary>
        public string Model { get; set; } = "yolo11n.pt";
        public double Conf { get; set; } = 0.35;
        public List<int> Classes { get; set; } = new();
        [YamlMember(Alias = "imgsz")] public int ImgSz { get; set; } = 640;
    }

    public sealed class EventsCfg
    {
        public double ConfirmS { get; set; } = 0.5;
        public double InitS { get; set; } = 0.1;
        public double RapidS { get; set; } = 1.5;
        public double MarginFrac { get; set; } = 0.12;
        public double StartS { get; set; } = 0;
        public double EndS { get; set; } = 1_000_000_000;
    }

    public sealed class PlatesCfg
    {
        public string Model { get; set; } = "models/plate_detector.pt";
        public double Conf { get; set; } = 0.25;
        [YamlMember(Alias = "imgsz")] public int ImgSz { get; set; } = 320;
        public int MinVehicleH { get; set; } = 150;
        public int EveryN { get; set; } = 1;
        public int MinPlateW { get; set; } = 40;
        public double MinConf { get; set; } = 0.5;
        public double MinAspect { get; set; } = 1.5;
        public double MaxAspect { get; set; } = 6.0;
        public int KeepTop { get; set; } = 5;
        public double MergeWindowS { get; set; } = 6.0;
        public int MergeMaxDist { get; set; } = 1;
        public int MaxFrames { get; set; } = 1_000_000_000;

        public string? OcrProfile { get; set; }
        public Dictionary<string, OcrProfileCfg> OcrProfiles { get; set; } = new();
        public OcrCfg Ocr { get; set; } = new();
    }

    public sealed class OcrProfileCfg
    {
        public string? Regex { get; set; }
        public string? ExpectedRegion { get; set; }
    }

    /// <summary>plates.ocr. The first four keys exist in your Python config; the rest replace what
    /// fast_plate_ocr used to read from the model's plate_config.yaml (see default.yaml).</summary>
    public sealed class OcrCfg
    {
        public string? Model { get; set; }
        public double MinRegionP { get; set; } = 0.9;
        public double AgreeMinCharP { get; set; } = 0.80;
        public int MinAgree { get; set; } = 2;

        public string? OnnxPath { get; set; }
        public string? Alphabet { get; set; }
        public string? PadChar { get; set; }
        public int? MaxPlateSlots { get; set; }
        public int? ImgHeight { get; set; }
        public int? ImgWidth { get; set; }
        public string? ColorMode { get; set; }
        public List<string>? Regions { get; set; }
    }

    static readonly IDeserializer De = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties().Build();

    public static AutonoxConfig Load(string path = "configs/default.yaml")
        => De.Deserialize<AutonoxConfig>(File.ReadAllText(path)) ?? new AutonoxConfig();
}

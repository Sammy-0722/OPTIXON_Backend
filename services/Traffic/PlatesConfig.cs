using System;
using System.Collections.Generic;

namespace AIManagement.Api.services;

/// <summary>Mirror of cfg["plates"] in the Python project.</summary>
public sealed class PlatesConfig
{
    /// <summary>Path to the plate-detector ONNX file (Python: p["model"], a YOLO weights file).</summary>
    public string Model { get; set; } = "";
    public float Conf { get; set; } = 0.25f;
    public int ImgSz { get; set; } = 640;

    public OcrSettings Ocr { get; set; } = new();
    public Dictionary<string, OcrSettings> OcrProfiles { get; set; } = new();
    public string? OcrProfile { get; set; }
}

/// <summary>
/// OCR settings. Every field is nullable so a profile can override only what it sets,
/// exactly like Python's  o = dict(ocr); o.update(profile).
/// </summary>
public sealed class OcrSettings
{
    // ---- Keys the Python reader reads itself ----
    public string? Regex { get; set; }
    public string? ExpectedRegion { get; set; }
    public double? MinRegionP { get; set; }      // default 0.9
    public double? AgreeMinCharP { get; set; }   // default 0.80
    public int? MinAgree { get; set; }           // default 2

    // ---- Keys that fast_plate_ocr normally reads from the model's own plate_config.yaml.
    //      There is no Python library in .NET, so they must be supplied here. ----
    /// <summary>Path to the OCR ONNX file (Python used the model NAME "cct-s-v2-global-model" and auto-downloaded it).</summary>
    public string? OnnxPath { get; set; }
    public string? Alphabet { get; set; }        // e.g. "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_"
    public string? PadChar { get; set; }         // e.g. "_"
    public int? MaxPlateSlots { get; set; }      // e.g. 9
    public int? ImgHeight { get; set; }          // only used if the ONNX input shape is dynamic
    public int? ImgWidth { get; set; }
    public string? ColorMode { get; set; }       // "grayscale" or "rgb"
    public List<string>? Regions { get; set; }   // region labels in model-output order

    public OcrSettings Overlay(OcrSettings? o)
    {
        if (o is null) return this;
        return new OcrSettings
        {
            Regex = o.Regex ?? Regex,
            ExpectedRegion = o.ExpectedRegion ?? ExpectedRegion,
            MinRegionP = o.MinRegionP ?? MinRegionP,
            AgreeMinCharP = o.AgreeMinCharP ?? AgreeMinCharP,
            MinAgree = o.MinAgree ?? MinAgree,
            OnnxPath = o.OnnxPath ?? OnnxPath,
            Alphabet = o.Alphabet ?? Alphabet,
            PadChar = o.PadChar ?? PadChar,
            MaxPlateSlots = o.MaxPlateSlots ?? MaxPlateSlots,
            ImgHeight = o.ImgHeight ?? ImgHeight,
            ImgWidth = o.ImgWidth ?? ImgWidth,
            ColorMode = o.ColorMode ?? ColorMode,
            Regions = o.Regions ?? Regions,
        };
    }
}

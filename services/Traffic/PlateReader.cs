using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>One OCR result. Python used a dict with plate / min_p / region / region_p.</summary>
public sealed record PlateRead(string Plate, double MinP, string? Region, double RegionP);

public static class PlateStatus
{
    public const string Confirmed = "CONFIRMED";
    public const string Unverified = "UNVERIFIED";
    public const string Unreadable = "UNREADABLE";
}

/// <summary>
/// C# port of plate_reader.py. Replaces fast_plate_ocr.LicensePlateRecognizer with a direct
/// ONNX call. The alphabet / slot count / image size / region list come from OcrSettings
/// because fast_plate_ocr normally reads them from the model's plate_config.yaml.
/// </summary>
public sealed class PlateReader : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _plateOutName;
    private readonly string? _regionOutName;
    private readonly bool _inputIsFloat;
    private readonly bool _nhwc;

    private readonly string _alphabet;
    private readonly char _pad;
    private readonly int _slots;
    private readonly int _h, _w, _c;
    private readonly IReadOnlyList<string> _regions;

    private readonly Regex? _regex;
    private readonly string? _expectedRegion;
    private readonly double _minRegionP;
    private readonly double _agreeP;
    private readonly int _minAgree;

    public PlateReader(PlatesConfig cfg)
    {
        // Python: o = dict(ocr); o.update(profile)
        OcrSettings o = cfg.Ocr;
        if (cfg.OcrProfile is not null && cfg.OcrProfiles.TryGetValue(cfg.OcrProfile, out var prof))
            o = o.Overlay(prof);

        // ---- decision-rule settings (same defaults as Python) ----
        _regex = string.IsNullOrEmpty(o.Regex)
            ? null
            : new Regex($@"\A(?:{o.Regex})\z", RegexOptions.CultureInvariant); // \A..\z == Python fullmatch
        _expectedRegion = string.IsNullOrEmpty(o.ExpectedRegion) ? null : o.ExpectedRegion;
        _minRegionP = o.MinRegionP ?? 0.9;
        _agreeP = o.AgreeMinCharP ?? 0.80;
        _minAgree = o.MinAgree ?? 2;

        // ---- model settings ----
        if (string.IsNullOrEmpty(o.OnnxPath)) throw new ArgumentException("plates.ocr.OnnxPath is required.");
        if (string.IsNullOrEmpty(o.Alphabet)) throw new ArgumentException("plates.ocr.Alphabet is required (see the model's plate_config.yaml).");
        if (o.MaxPlateSlots is null) throw new ArgumentException("plates.ocr.MaxPlateSlots is required.");
        _alphabet = o.Alphabet;
        _pad = string.IsNullOrEmpty(o.PadChar) ? '_' : o.PadChar[0];
        _slots = o.MaxPlateSlots.Value;
        _regions = o.Regions ?? new List<string>();
        if (_expectedRegion is not null && _regions.Count == 0)
            throw new ArgumentException("ExpectedRegion is set but plates.ocr.Regions is empty, so every read would be rejected.");

        _session = new InferenceSession(o.OnnxPath);
        _inputName = _session.InputMetadata.Keys.First();
        var meta = _session.InputMetadata[_inputName];
        _inputIsFloat = meta.ElementType == typeof(float);

        // Work out layout and size from the model; fall back to config if dims are dynamic.
        int[] dims = meta.Dimensions;
        string mode = (o.ColorMode ?? "grayscale").ToLowerInvariant();
        int cfgC = mode == "rgb" ? 3 : 1;
        _nhwc = dims.Length == 4 && (dims[3] == 1 || dims[3] == 3);
        if (dims.Length == 4)
        {
            _c = _nhwc ? (dims[3] > 0 ? dims[3] : cfgC) : (dims[1] > 0 ? dims[1] : cfgC);
            _h = _nhwc ? dims[1] : dims[2];
            _w = _nhwc ? dims[2] : dims[3];
        }
        else _c = cfgC;
        if (_h <= 0) _h = o.ImgHeight ?? throw new ArgumentException("ImgHeight required (model input is dynamic).");
        if (_w <= 0) _w = o.ImgWidth ?? throw new ArgumentException("ImgWidth required (model input is dynamic).");

        var outs = _session.OutputMetadata.Keys.ToList();
        _plateOutName = outs.Contains("plate") ? "plate" : outs[0];
        _regionOutName = outs.Contains("region") ? "region" : (outs.Count > 1 ? outs.First(n => n != _plateOutName) : null);
    }

    // ------------------------------------------------------------------ read
    public PlateRead Read(Mat crop)
    {
        using var tensorOwner = new TensorHolder();
        NamedOnnxValue input = BuildInput(crop);
        using var res = _session.Run(new[] { input });

        float[] plateProbs = res.First(r => r.Name == _plateOutName).AsTensor<float>().ToArray();
        int vocab = _alphabet.Length;
        if (plateProbs.Length != _slots * vocab)
            throw new InvalidOperationException(
                $"Model returned {plateProbs.Length} plate values but Alphabet({vocab}) x MaxPlateSlots({_slots}) = {_slots * vocab}. " +
                "Your alphabet/slot config does not match the model.");

        // Per slot: pick the most probable character, remember its probability.
        var chars = new char[_slots];
        var charProbs = new double[_slots];
        for (int s = 0; s < _slots; s++)
        {
            int best = 0; float bp = float.MinValue;
            for (int v = 0; v < vocab; v++)
            {
                float p = plateProbs[s * vocab + v];
                if (p > bp) { bp = p; best = v; }
            }
            chars[s] = _alphabet[best];
            charProbs[s] = bp;
        }
        string raw = new string(chars).TrimEnd(_pad);          // drop trailing padding

        // Region head (optional)
        string? region = null; double regionP = 0.0;
        if (_regionOutName is not null && _regions.Count > 0)
        {
            float[] rp = res.First(r => r.Name == _regionOutName).AsTensor<float>().ToArray();
            int bi = 0;
            for (int i = 1; i < rp.Length; i++) if (rp[i] > rp[bi]) bi = i;
            if (bi < _regions.Count) region = _regions[bi];
            regionP = rp[bi];
        }

        // Same clean-up as Python: upper-case, keep only A-Z / 0-9.
        string plate = Regex.Replace(raw.ToUpperInvariant(), "[^A-Z0-9]", "");
        // NOTE: like Python, probs are sliced to len(plate) AFTER cleaning (kept on purpose for identical behaviour).
        var probs = charProbs.Take(plate.Length).ToList();
        return new PlateRead(plate, probs.Count > 0 ? probs.Min() : 0.0, region, regionP);
    }

    private NamedOnnxValue BuildInput(Mat crop)
    {
        // Colour mode
        using var converted = new Mat();
        int ch = crop.Channels();
        if (_c == 1)
        {
            if (ch == 3) Cv2.CvtColor(crop, converted, ColorConversionCodes.BGR2GRAY);
            else if (ch == 4) Cv2.CvtColor(crop, converted, ColorConversionCodes.BGRA2GRAY);
            else crop.CopyTo(converted);
        }
        else
        {
            if (ch == 3) Cv2.CvtColor(crop, converted, ColorConversionCodes.BGR2RGB);
            else if (ch == 4) Cv2.CvtColor(crop, converted, ColorConversionCodes.BGRA2RGB);
            else Cv2.CvtColor(crop, converted, ColorConversionCodes.GRAY2RGB);
        }

        using var resized = new Mat();
        Cv2.Resize(converted, resized, new Size(_w, _h), 0, 0, InterpolationFlags.Linear);
        byte[] px = MatUtil.ToByteArray(resized); // interleaved HWC

        int[] shape = _nhwc ? new[] { 1, _h, _w, _c } : new[] { 1, _c, _h, _w };

        if (_inputIsFloat)
        {
            var t = new DenseTensor<float>(shape);
            Fill(px, (i, v) => t.Buffer.Span[i] = v / 255f);
            return NamedOnnxValue.CreateFromTensor(_inputName, t);
        }
        else
        {
            var t = new DenseTensor<byte>(shape);
            Fill(px, (i, v) => t.Buffer.Span[i] = v);
            return NamedOnnxValue.CreateFromTensor(_inputName, t);
        }
    }

    // Writes HWC source bytes into either NHWC or NCHW destination positions.
    private void Fill(byte[] hwc, Action<int, byte> write)
    {
        int plane = _h * _w;
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
                for (int c = 0; c < _c; c++)
                {
                    byte v = hwc[(y * _w + x) * _c + c];
                    int dst = _nhwc ? (y * _w + x) * _c + c : c * plane + y * _w + x;
                    write(dst, v);
                }
    }

    private sealed class TensorHolder : IDisposable { public void Dispose() { } }

    // ----------------------------------------------------------------- valid
    public bool Valid(PlateRead r)
    {
        if (string.IsNullOrEmpty(r.Plate)) return false;
        if (_regex is not null && !_regex.IsMatch(r.Plate)) return false;
        if (_expectedRegion is not null && (r.Region != _expectedRegion || r.RegionP < _minRegionP)) return false;
        return true;
    }

    // ---------------------------------------------------------------- decide
    private sealed class Tally { public int N; public int Strong; public double Best; }

    public (string Status, string? Plate) Decide(IEnumerable<PlateRead> reads)
    {
        var valid = reads.Where(Valid).ToList();
        if (valid.Count == 0) return (PlateStatus.Unreadable, null);

        // Insertion-ordered tally so ties resolve to the first-seen plate, like Python's max().
        var order = new List<string>();
        var counts = new Dictionary<string, Tally>();
        foreach (var r in valid)
        {
            if (!counts.TryGetValue(r.Plate, out var c))
            {
                c = new Tally();
                counts[r.Plate] = c;
                order.Add(r.Plate);
            }
            c.N++;
            c.Best = Math.Max(c.Best, r.MinP);
            if (r.MinP >= _agreeP) c.Strong++;
        }

        string top = order[0];
        foreach (var p in order.Skip(1))
        {
            var a = counts[p]; var b = counts[top];
            // (strong, n, best) tuple comparison, strictly greater to keep the first on ties
            if (a.Strong > b.Strong
                || (a.Strong == b.Strong && (a.N > b.N || (a.N == b.N && a.Best > b.Best))))
                top = p;
        }
        var t = counts[top];
        int dissent = valid.Count - t.N;   // valid reads that name a different plate
        if (t.Strong >= _minAgree && dissent == 0) return (PlateStatus.Confirmed, top);
        return (PlateStatus.Unverified, top);
    }

    public void Dispose() => _session.Dispose();
}

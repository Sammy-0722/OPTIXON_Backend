using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>One plate found in a vehicle crop. Box is relative to the crop, not the full frame.</summary>
public readonly record struct PlateDetection(int X1, int Y1, int X2, int Y2, double Conf);

/// <summary>
/// C# port of plate_detector.py. Replaces ultralytics YOLO.predict with a hand-written
/// letterbox -> ONNX -> confidence filter -> NMS -> un-letterbox pipeline.
/// Expects an ONNX exported from your .pt via:  yolo export model=plates.pt format=onnx imgsz=640
/// </summary>
public sealed class PlateDetector : IDisposable
{
    private const float NmsIou = 0.7f;      // ultralytics predict() default
    private const int MaxDet = 300;         // ultralytics predict() default
    private const float ClassOffset = 7680f; // ultralytics' class-aware NMS trick

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly float _conf;
    private readonly int _inH, _inW;

    public PlateDetector(PlatesConfig cfg)
    {
        _conf = cfg.Conf;
        _session = new InferenceSession(cfg.Model);
        _inputName = _session.InputMetadata.Keys.First();

        // Use the model's fixed input size if it has one, otherwise fall back to cfg.ImgSz.
        var dims = _session.InputMetadata[_inputName].Dimensions; // [1,3,H,W]
        _inH = dims.Length == 4 && dims[2] > 0 ? dims[2] : cfg.ImgSz;
        _inW = dims.Length == 4 && dims[3] > 0 ? dims[3] : cfg.ImgSz;
    }

    public IReadOnlyList<PlateDetection> Detect(Mat vehicleImg)
    {
        int h = vehicleImg.Rows, w = vehicleImg.Cols;
        var result = new List<PlateDetection>();
        if (h == 0 || w == 0) return result;

        // ---- 1. Letterbox: scale to fit, pad with grey (114) to the model size ----
        float r = Math.Min((float)_inH / h, (float)_inW / w);
        int newW = (int)Math.Round(w * r), newH = (int)Math.Round(h * r);
        float dw = (_inW - newW) / 2f, dh = (_inH - newH) / 2f;
        int top = (int)Math.Round(dh - 0.1), bottom = (int)Math.Round(dh + 0.1);
        int left = (int)Math.Round(dw - 0.1), right = (int)Math.Round(dw + 0.1);

        using var resized = new Mat();
        if (newW != w || newH != h) Cv2.Resize(vehicleImg, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Linear);
        else vehicleImg.CopyTo(resized);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(resized, padded, top, bottom, left, right, BorderTypes.Constant, new Scalar(114, 114, 114));
        if (padded.Rows != _inH || padded.Cols != _inW)
            Cv2.Resize(padded, padded, new Size(_inW, _inH));

        // ---- 2. BGR bytes -> RGB float CHW, scaled to 0..1 ----
        byte[] px = MatUtil.ToByteArray(padded);
        var tensor = new DenseTensor<float>(new[] { 1, 3, _inH, _inW });
        var span = tensor.Buffer.Span;
        int plane = _inH * _inW;
        for (int i = 0; i < plane; i++)
        {
            span[i] = px[i * 3 + 2] / 255f;              // R
            span[plane + i] = px[i * 3 + 1] / 255f;      // G
            span[2 * plane + i] = px[i * 3] / 255f;      // B
        }

        // ---- 3. Run the model ----
        using var outputs = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
        var t = outputs.First().AsTensor<float>();
        int[] d = t.Dimensions.ToArray();
        float[] o = t.ToArray();

        // ---- 4. Decode into candidate boxes (in letterboxed pixel space) ----
        var cand = new List<(float x1, float y1, float x2, float y2, float score, int cls)>();
        if (d.Length == 3 && d[2] <= 7 && d[1] > d[2])
        {
            // NMS-free export: [1, N, 6] rows of x1,y1,x2,y2,conf,cls
            int n = d[1], k = d[2];
            for (int i = 0; i < n; i++)
            {
                float sc = o[i * k + 4];
                if (sc > _conf) cand.Add((o[i * k], o[i * k + 1], o[i * k + 2], o[i * k + 3], sc, (int)o[i * k + 5]));
            }
        }
        else if (d.Length == 3)
        {
            // Standard YOLOv8/11 export: [1, 4+nc, N], attribute-major
            int c = d[1], n = d[2], nc = c - 4;
            for (int i = 0; i < n; i++)
            {
                int best = 0; float bestSc = float.MinValue;
                for (int k = 0; k < nc; k++)
                {
                    float s = o[(4 + k) * n + i];
                    if (s > bestSc) { bestSc = s; best = k; }
                }
                if (bestSc <= _conf) continue;
                float cx = o[i], cy = o[n + i], bw = o[2 * n + i], bh = o[3 * n + i];
                cand.Add((cx - bw / 2, cy - bh / 2, cx + bw / 2, cy + bh / 2, bestSc, best));
            }
        }
        else throw new InvalidOperationException($"Unexpected detector output shape [{string.Join(",", d)}].");

        // ---- 5. Class-aware greedy NMS, highest confidence first ----
        var sorted = cand.OrderByDescending(c => c.score).ToList();
        var kept = new List<(float x1, float y1, float x2, float y2, float score, int cls)>();
        foreach (var c in sorted)
        {
            bool suppressed = false;
            foreach (var k in kept)
            {
                if (k.cls != c.cls) continue; // different class never suppresses (same effect as offset trick)
                if (Iou(c, k) > NmsIou) { suppressed = true; break; }
            }
            if (suppressed) continue;
            kept.Add(c);
            if (kept.Count >= MaxDet) break;
        }

        // ---- 6. Undo letterbox, clip to the crop, truncate to int like Python's int() ----
        foreach (var k in kept)
        {
            float x1 = Math.Clamp((k.x1 - left) / r, 0, w);
            float y1 = Math.Clamp((k.y1 - top) / r, 0, h);
            float x2 = Math.Clamp((k.x2 - left) / r, 0, w);
            float y2 = Math.Clamp((k.y2 - top) / r, 0, h);
            result.Add(new PlateDetection((int)x1, (int)y1, (int)x2, (int)y2, k.score));
        }
        return result;
    }

    private static float Iou((float x1, float y1, float x2, float y2, float score, int cls) a,
                             (float x1, float y1, float x2, float y2, float score, int cls) b)
    {
        float ix = Math.Max(0, Math.Min(a.x2, b.x2) - Math.Max(a.x1, b.x1));
        float iy = Math.Max(0, Math.Min(a.y2, b.y2) - Math.Max(a.y1, b.y1));
        float inter = ix * iy;
        float union = (a.x2 - a.x1) * (a.y2 - a.y1) + (b.x2 - b.x1) * (b.y2 - b.y1) - inter;
        return union <= 0 ? 0 : inter / union;
    }

    public void Dispose() => _session.Dispose();
}

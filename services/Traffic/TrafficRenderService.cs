using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using static AIManagement.Api.services.TrafficOverlaySwitches;


namespace AIManagement.Api.services;

public sealed record RenderResult(string Status, string? Url, string? Error);   // ready | processing | failed | unavailable

/// <summary>Redraws a saved recording with a chosen set of display switches (no detection is run again).</summary>
public sealed class TrafficRenderService
{
    private static readonly Regex Flags = new(@"^L[01]Z[01]O[01]P[01]$", RegexOptions.Compiled);

    private readonly TrafficRecordingService _recordings;
    private readonly TrafficOptions _opt;
    private readonly ILogger<TrafficRenderService> _log;
    private readonly ConcurrentDictionary<string, (string Status, string? Error)> _jobs = new();
    private readonly SemaphoreSlim _gate = new(1, 1);     // one render at a time: it is CPU heavy
    private readonly object _lock = new();

    public TrafficRenderService(TrafficRecordingService recordings, IOptions<TrafficOptions> options, ILogger<TrafficRenderService> log)
    {
        _recordings = recordings; _opt = options.Value; _log = log;
    }

    private string Stamp(string fileName)
    {
        try { return File.GetLastWriteTimeUtc(_recordings.RawDataPath(fileName)).Ticks.ToString("x"); }
        catch { return "0"; }
    }

    private string VariantName(string fileName, string flags) =>
        Path.GetFileNameWithoutExtension(fileName) + "__" + Stamp(fileName) + "_" + flags + ".mp4";

    /// <summary>Starts (or reports on) the version of a recording with the given switches. Safe to call repeatedly.</summary>
    public RenderResult Ensure(string fileName, bool hideLanes, bool hideZone, bool hideOutside, bool hidePlates)
    {
        if (_recordings.Resolve(fileName) is null)
            return new("unavailable", null, "Recording not found, or it is still being saved.");
        if (!_recordings.HasSidecar(fileName))
            return new("unavailable", null, "This recording was saved without the data needed to change what is shown. Record again to use these options.");
        string wanted = $"L{(hideLanes ? 1 : 0)}Z{(hideZone ? 1 : 0)}O{(hideOutside ? 1 : 0)}P{(hidePlates ? 1 : 0)}";
        if (wanted == _recordings.RecordedFlags(fileName))
            return new("ready", $"/api/traffic-detection/recordings/{fileName}", null);   // already exactly like this: nothing to render
        string flags = $"L{(hideLanes ? 1 : 0)}Z{(hideZone ? 1 : 0)}O{(hideOutside ? 1 : 0)}P{(hidePlates ? 1 : 0)}";
        string variant = VariantName(fileName, flags);
        string path = Path.Combine(_recordings.VariantDir, variant);
        string url = $"/api/traffic-detection/recordings/{fileName}/variant?flags={flags}&v={Stamp(fileName)}";

        lock (_lock)
        {
            if (_jobs.TryGetValue(variant, out var job))
            {
                if (job.Status == "processing") return new("processing", null, null);
                if (job.Status == "failed") { _jobs.TryRemove(variant, out _); return new("failed", null, job.Error); }   // next click retries
                if (File.Exists(path)) return new("ready", url, null);
            }
            else if (File.Exists(path)) return new("ready", url, null);

            _jobs[variant] = ("processing", null);
        }
        _log.LogInformation("Render request for {File}: wanted {Wanted}, recorded {Recorded} -> rendering", fileName, wanted, _recordings.RecordedFlags(fileName) ?? "unknown");
        _ = Task.Run(() => RunAsync(fileName, flags, variant, hideLanes, hideZone, hideOutside, hidePlates));
        return new("processing", null, null);
    }

    /// <summary>Full path of a finished version, or null.</summary>
    public string? ResolveVariant(string fileName, string flags)
    {
        if (!Flags.IsMatch(flags) || _recordings.Resolve(fileName) is null) return null;
        if (flags == _recordings.RecordedFlags(fileName)) return _recordings.Resolve(fileName);
        string variant = VariantName(fileName, flags);
        if (_jobs.TryGetValue(variant, out var j) && j.Status != "ready") return null;
        string path = Path.Combine(_recordings.VariantDir, variant);
        return File.Exists(path) ? path : null;
    }

    private async Task RunAsync(string fileName, string flags, string variant, bool hl, bool hz, bool ho, bool hp)
    {
        await _gate.WaitAsync();
        try
        {
            RenderCore(fileName, variant, hl, hz, ho, hp);
            _jobs[variant] = ("ready", null);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Rendering {Variant} failed", variant);
            _recordings.DeleteVariantFiles(variant);
            _jobs[variant] = ("failed", ex is RenderUserException ? ex.Message : "Could not create this version of the video.");
        }
        finally { _gate.Release(); }
    }

    private void RenderCore(string fileName, string variant, bool hl, bool hz, bool ho, bool hp)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();                     // 1) NEW: first line

        Directory.CreateDirectory(_recordings.VariantDir);
        string finalOut = Path.Combine(_recordings.VariantDir, variant);
        string rawOut = Path.Combine(_recordings.VariantDir, Path.GetFileNameWithoutExtension(variant) + ".raw.mp4");

        using var cap = new VideoCapture(_recordings.RawVideoPath(fileName));
        if (!cap.IsOpened()) throw new InvalidOperationException("Could not open the saved frames.");
        int w0 = cap.FrameWidth, h0 = cap.FrameHeight;

        var cfg = AutonoxConfig.Load("configs/default.yaml");
        var opts = TrafficOverlaySwitches.Build(cfg.Overlay, hl, hz, ho, hp);
        var style = Display.GetLabelStyle(w0, h0);

        double k = w0 > _opt.RecordMaxWidth ? (double)_opt.RecordMaxWidth / w0 : 1.0;
        int w = Math.Max(2, (int)Math.Round(w0 * k) / 2 * 2);
        int h = Math.Max(2, (int)Math.Round(h0 * k) / 2 * 2);

        int rendered = 0, firstLanes = -1, firstZone = -1, firstVeh = -1;
        using (var writer = new RecordingWriter(rawOut, finalOut, Math.Max(1, _opt.RecordFps), new Size(w, h)))
        using (var frame = new Mat())
        {
            foreach (var line in File.ReadLines(_recordings.RawDataPath(fileName)))
            {
                if (!cap.Read(frame) || frame.Empty()) break;
                var stored = JsonSerializer.Deserialize<StoredFrame>(line, TrafficRawCapture.Json);
                if (stored?.O is null) continue;
                if (rendered == 0)
                {
                    firstLanes = stored.O.Lanes?.Count ?? 0;
                    firstZone = stored.O.Zone?.Length ?? 0;
                    firstVeh = stored.O.Veh?.Count ?? 0;
                }
                Overlay.DrawFrame(frame, stored.O, opts, style);
                writer.Write(frame, stored.T);
                rendered++;
            }
            if (rendered == 0)
            {
                if (!hl && firstLanes == 0) throw new RenderUserException("This recording has no lane information, so lane colors cannot be shown.");
                if (!hz && firstZone == 0) throw new RenderUserException("This recording has no speed-zone information, so the speed zone cannot be shown.");
            }
        }
        double drawSeconds = sw.Elapsed.TotalSeconds;                         // 2) NEW: after drawing, before ffmpeg

        if (TrafficRecordingService.ToBrowserMp4(rawOut, finalOut)) File.Delete(rawOut);
        else
        {
            File.Move(rawOut, finalOut, overwrite: true);       // no ffmpeg: may not play in browsers
            _log.LogWarning("ffmpeg not found or failed: {Variant} may not play in browsers.", variant);
        }

        _log.LogInformation(                                                   // 3) NEW: last, after the conversion
            "Rendered {Variant}: {Frames} frames, {Draw:F1}s drawing + {Convert:F1}s converting. First frame had {Lanes} lanes, {Zone} zone points, {Veh} vehicles. Switches used: {Opts}",
            variant, rendered, drawSeconds, sw.Elapsed.TotalSeconds - drawSeconds,
            firstLanes, firstZone, firstVeh, string.Join(", ", opts.Select(kv => $"{kv.Key}={kv.Value}")));
    }
}
    /// <summary>Turns the four page switches into the overlay options the drawing code understands.</summary>
    public static class TrafficOverlaySwitches
{
    public static Dictionary<string, bool> Build(Dictionary<string, object>? overlay, bool hideLanes, bool hideZone, bool hideOutside, bool hidePlates)
    {
        var parsed = overlay?.ToDictionary(kv => kv.Key, kv => kv.Value is bool b ? b : bool.TryParse(kv.Value?.ToString(), out var r) && r);
        var opts = Overlay.OptsFromCfg(parsed);
        Apply(opts, hideLanes, "lane");
        Apply(opts, hideZone, "zone");
        Apply(opts, hideOutside, "outside");
        Apply(opts, hidePlates, "plate");
        return opts;
    }

    // a key containing "hide" means true = hide; otherwise true = show
    private static void Apply(Dictionary<string, bool> opts, bool hide, string word)
    {
        foreach (var k in opts.Keys.Where(k => k.Contains(word, StringComparison.OrdinalIgnoreCase)).ToList())
            opts[k] = k.Contains("hide", StringComparison.OrdinalIgnoreCase) ? hide : !hide;
    }
    public sealed class RenderUserException : Exception
    {
        public RenderUserException(string message) : base(message) { }
    }
}
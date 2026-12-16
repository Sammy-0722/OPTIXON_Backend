using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OpenCvSharp;

namespace AIManagement.Api.services;

public sealed record RenderResult(string Status, string? Url, string? Error);   // ready | processing | failed | unavailable

/// <summary>A problem the user can understand and act on (shown as-is in the UI).</summary>
public sealed class RenderUserException : Exception
{
    public RenderUserException(string message) : base(message) { }
}

/// <summary>Redraws a saved recording with a chosen set of display switches (no detection is run again).</summary>
public sealed class TrafficRenderService
{
    /// <summary>
    /// Part of every cached file name. Bump it whenever the drawing / switch logic changes,
    /// so variants rendered by older (buggy) code are never served again.
    /// </summary>
    private const string RenderVersion = "r2";

    private static readonly Regex Flags = new(@"^L[01]Z[01]O[01]P[01]$", RegexOptions.Compiled);

    private readonly TrafficRecordingService _recordings;
    private readonly TrafficOptions _opt;
    private readonly ILogger<TrafficRenderService> _log;
    private readonly string _contentRoot;
    private readonly ConcurrentDictionary<string, (string Status, string? Error)> _jobs = new();
    private readonly SemaphoreSlim _gate = new(1, 1);     // one render at a time: it is CPU heavy
    private readonly object _lock = new();

    public TrafficRenderService(
        TrafficRecordingService recordings,
        IOptions<TrafficOptions> options,
        ILogger<TrafficRenderService> log,
        IWebHostEnvironment env)
    {
        _recordings = recordings;
        _opt = options.Value;
        _log = log;
        _contentRoot = env.ContentRootPath;
    }

    // ---------- helpers ----------
    // Tenant note: recording file names already contain the owner (traffic_<tenant>_<date>_<id>.mp4) and every
    // sidecar/variant path is derived from that name, so only Resolve(...) needs the tenantId (ownership check).

    private static string FlagString(bool hideLanes, bool hideZone, bool hideOutside, bool hidePlates) =>
        $"L{(hideLanes ? 1 : 0)}Z{(hideZone ? 1 : 0)}O{(hideOutside ? 1 : 0)}P{(hidePlates ? 1 : 0)}";

    private string Stamp(string fileName)
    {
        try
        {
            string p = _recordings.RawDataPath(fileName);
            // GetLastWriteTimeUtc does not throw for a missing file (it returns year 1601), so check first.
            return File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks.ToString("x") : "0";
        }
        catch { return "0"; }
    }

    // Starts with "<recording name>__", which is what DeleteSidecars() uses to clean variants up.
    private string VariantName(string fileName, string flags) =>
        Path.GetFileNameWithoutExtension(fileName) + "__" + Stamp(fileName) + "_" + flags + "_" + RenderVersion + ".mp4";

    /// <summary>A cached file only counts if it exists and is not empty (a killed render can leave 0 bytes).</summary>
    private static bool IsUsable(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private static bool SidecarHas(string dataPath, Func<StoredFrame, bool> test)
    {
        foreach (var line in File.ReadLines(dataPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            StoredFrame? f;
            try { f = JsonSerializer.Deserialize<StoredFrame>(line, TrafficRawCapture.Json); }
            catch (JsonException) { continue; }
            if (f?.O is not null && test(f)) return true;      // stops at the first frame that has it
        }
        return false;
    }

    // ---------- public API ----------

    /// <summary>
    /// Starts (or reports on) the version of a recording with the given switches. Safe to call repeatedly.
    /// <paramref name="force"/> throws away any cached/failed version and renders again.
    /// </summary>
    public RenderResult Ensure(string fileName, bool hideLanes, bool hideZone, bool hideOutside, bool hidePlates,
                               string? tenantId = null, bool force = false)
    {
        if (_recordings.Resolve(fileName, tenantId) is null)       // also checks the name and the owner
            return new("unavailable", null, "Recording not found, or it is still being saved.");
        if (!_recordings.HasSidecar(fileName))
            return new("unavailable", null, "This recording was saved without the data needed to change what is shown. Record again to use these options.");

        string flags = FlagString(hideLanes, hideZone, hideOutside, hidePlates);
        string? recorded = _recordings.RecordedFlags(fileName);
        if (flags == recorded)
            return new("ready", $"/api/traffic-detection/recordings/{fileName}", null);   // already exactly like this: nothing to render

        string variant = VariantName(fileName, flags);
        string path = Path.Combine(_recordings.VariantDir, variant);
        string url = $"/api/traffic-detection/recordings/{fileName}/variant?flags={flags}&v={Stamp(fileName)}";

        lock (_lock)
        {
            bool known = _jobs.TryGetValue(variant, out var job);

            if (known && job.Status == "processing") return new("processing", null, null);

            if (known && job.Status == "failed" && !force)
            {
                _jobs.TryRemove(variant, out _);                 // next click retries
                return new("failed", null, job.Error);
            }

            if (force)
            {
                _jobs.TryRemove(variant, out _);
                _recordings.DeleteVariantFiles(variant);
            }
            else if (IsUsable(path)) return new("ready", url, null);
            else if (File.Exists(path)) _recordings.DeleteVariantFiles(variant);   // empty / partial leftover

            _jobs[variant] = ("processing", null);
        }

        _log.LogInformation("Render request for {File}: wanted {Wanted}, recorded {Recorded} -> rendering (force={Force})",
            fileName, flags, recorded ?? "unknown", force);
        _ = Task.Run(() => RunAsync(fileName, variant, hideLanes, hideZone, hideOutside, hidePlates));
        return new("processing", null, null);
    }

    /// <summary>Full path of a finished version, or null.</summary>
    public string? ResolveVariant(string fileName, string flags, string? tenantId = null)
    {
        if (!Flags.IsMatch(flags)) return null;
        string? original = _recordings.Resolve(fileName, tenantId);
        if (original is null) return null;
        if (flags == _recordings.RecordedFlags(fileName)) return original;

        string variant = VariantName(fileName, flags);
        if (_jobs.TryGetValue(variant, out var j) && j.Status != "ready") return null;
        string path = Path.Combine(_recordings.VariantDir, variant);
        return IsUsable(path) ? path : null;
    }

    // ---------- rendering ----------

    private async Task RunAsync(string fileName, string variant, bool hl, bool hz, bool ho, bool hp)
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
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Same lookup the live analysis uses, so rendering always reads the same default.yaml.
        string configPath = TrafficConfigPaths.ResolveDefaultConfigPath(_contentRoot);
        if (!File.Exists(configPath))
            throw new RenderUserException(
                $"default.yaml was not found. Looked for it at '{configPath}' (content root: '{_contentRoot}').");
        var cfg = AutonoxConfig.Load(configPath);

        string dataPath = _recordings.RawDataPath(fileName);
        string videoPath = _recordings.RawVideoPath(fileName);
        if (!File.Exists(dataPath) || !File.Exists(videoPath))
            throw new RenderUserException("The saved frames for this recording could not be found.");

        // Fail fast, BEFORE spending minutes drawing: if the user wants lanes / zone shown,
        // the recording must actually contain them.
        if (!hl && !SidecarHas(dataPath, f => f.O!.Lanes?.Count > 0))
            throw new RenderUserException("This recording has no lane information, so lane colors cannot be shown.");
        if (!hz && !SidecarHas(dataPath, f => f.O!.Zone?.Length > 0))
            throw new RenderUserException("This recording has no speed-zone information, so the speed zone cannot be shown.");

        Directory.CreateDirectory(_recordings.VariantDir);
        string finalOut = Path.Combine(_recordings.VariantDir, variant);
        string rawOut = Path.Combine(_recordings.VariantDir, Path.GetFileNameWithoutExtension(variant) + ".raw.mp4");

        using var cap = new VideoCapture(videoPath);
        if (!cap.IsOpened()) throw new RenderUserException("Could not open the saved frames.");
        int w0 = cap.FrameWidth, h0 = cap.FrameHeight;

        var opts = TrafficOverlaySwitches.Build(cfg.Overlay, hl, hz, ho, hp);
        if (!hl && !opts.Keys.Any(k => k.Contains("lane", StringComparison.OrdinalIgnoreCase)))
            _log.LogWarning("default.yaml overlay section has no key containing 'lane': the lane switch changes nothing. Keys: {Keys}",
                string.Join(", ", opts.Keys));
        var style = Display.GetLabelStyle(w0, h0);

        double k = w0 > _opt.RecordMaxWidth ? (double)_opt.RecordMaxWidth / w0 : 1.0;
        int w = Math.Max(2, (int)Math.Round(w0 * k) / 2 * 2);
        int h = Math.Max(2, (int)Math.Round(h0 * k) / 2 * 2);

        int rendered = 0, firstLanes = -1, firstZone = -1, firstVeh = -1;
        using (var writer = new RecordingWriter(rawOut, finalOut, Math.Max(1, _opt.RecordFps), new Size(w, h)))
        using (var frame = new Mat())
        {
            foreach (var line in File.ReadLines(dataPath))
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
        }

        // Checked AFTER the loop and after the writer is disposed: an empty result must never be marked "ready".
        if (rendered == 0)
            throw new RenderUserException("No frames could be read from this recording, so a new version could not be created.");

        double drawSeconds = sw.Elapsed.TotalSeconds;

        if (TrafficRecordingService.ToBrowserMp4(rawOut, finalOut)) File.Delete(rawOut);
        else
        {
            File.Move(rawOut, finalOut, overwrite: true);       // no ffmpeg: may not play in browsers
            _log.LogWarning("ffmpeg not found or failed: {Variant} may not play in browsers.", variant);
        }

        _log.LogInformation(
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
}
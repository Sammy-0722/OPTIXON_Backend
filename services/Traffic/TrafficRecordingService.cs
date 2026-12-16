using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OpenCvSharp;

namespace AIManagement.Api.services;

/// <summary>status: recording | processing | ready | ready-no-h264 (ffmpeg missing: file exists but may not play in a browser) | failed</summary>
public sealed record RecordingInfo(string FileName, long SizeBytes, DateTimeOffset CreatedAt, string Status, string? Url, bool CanRerender = false, string? RecordedFlags = null);

/// <summary>Writes the annotated frames of one analysis to an MP4. Created by TrafficRecordingService.Begin().</summary>
public sealed class RecordingWriter : IDisposable
{
    private readonly VideoWriter _writer;
    private readonly Size _size;
    private readonly double _fps;
    private double? _t0;
    private long _written;

    public string RawPath { get; }
    public string FinalPath { get; }
    public string FileName => Path.GetFileName(FinalPath);

    internal RecordingWriter(string rawPath, string finalPath, double fps, Size size)
    {
        RawPath = rawPath; FinalPath = finalPath; _fps = fps; _size = size;
        _writer = new VideoWriter(rawPath, FourCC.MP4V, fps, size);
        if (!_writer.IsOpened())
        {
            _writer.Dispose();
            throw new InvalidOperationException($"Could not create the recording file: {rawPath}");
        }
    }

    /// <summary>
    /// Frames arrive at an uneven rate (detection speed varies), but the file has a fixed frame rate. To keep the
    /// video at real-time speed, a frame is written as many times as the clock says it is due (1 to 2 copies when
    /// analysis is slower than the file's fps). A gap longer than 2 s is not filled.
    /// </summary>
    public void Write(Mat frame, double ts)
    {
        _t0 ??= ts;
        long due = (long)Math.Floor((ts - _t0.Value) * _fps) + 1;      // frames that should exist by now
        long n = Math.Min(due - _written, (long)(_fps * 2));
        if (n <= 0) return;

        Mat src = frame;
        Mat? tmp = null;
        if (frame.Cols != _size.Width || frame.Rows != _size.Height)
        {
            tmp = new Mat();
            Cv2.Resize(frame, tmp, _size, 0, 0, InterpolationFlags.Area);
            src = tmp;
        }
        try
        {
            for (long i = 0; i < n; i++) _writer.Write(src);
            _written = Math.Max(_written + n, due);
        }
        finally { tmp?.Dispose(); }
    }

    public void Dispose() => _writer.Dispose();
}

/// <summary>Saves, converts (ffmpeg -> browser-playable H.264), lists and deletes result videos.</summary>
public sealed class TrafficRecordingService
{
    private static readonly Regex SafeName =
        new(@"^traffic_(?:(?<t>[a-z0-9_-]{1,64})_)?\d{8}_\d{6}_[0-9a-f]{8}\.mp4$", RegexOptions.Compiled);

    // The company a recording belongs to (null for a name this service did not create)
    private static string? OwnerOf(string fileName)
    {
        var m = SafeName.Match(fileName);
        if (!m.Success) return null;
        return m.Groups["t"].Success ? m.Groups["t"].Value : TenantPaths.DefaultTenant;
    }

    private readonly TrafficOptions _opt;
    private readonly ILogger<TrafficRecordingService> _log;
    private readonly ConcurrentDictionary<string, string> _status = new();   // file name -> status

    public string Folder { get; }

    public TrafficRecordingService(IOptions<TrafficOptions> options, ILogger<TrafficRecordingService> log)
    {
        _opt = options.Value; _log = log;
        Folder = Path.GetFullPath(_opt.RecordingsDir);
        Directory.CreateDirectory(Folder);
    }

    public string SidecarDir => Path.Combine(Folder, "raw");
    public string VariantDir => Path.Combine(Folder, "variants");
    public string RawVideoPath(string fileName) => Path.Combine(SidecarDir, Path.GetFileNameWithoutExtension(fileName) + ".frames.avi");
    public string RawDataPath(string fileName) => Path.Combine(SidecarDir, Path.GetFileNameWithoutExtension(fileName) + ".overlay.ndjson");
    public bool HasSidecar(string fileName) => File.Exists(RawVideoPath(fileName)) && File.Exists(RawDataPath(fileName));

    public TrafficRawCapture BeginCapture(string fileName, int width, int height, string flags)
    {
        Directory.CreateDirectory(SidecarDir);
        File.WriteAllText(FlagsPath(fileName), flags);
        return new TrafficRawCapture(RawVideoPath(fileName), RawDataPath(fileName), new Size(width, height), 10);
    }

    public string FlagsPath(string fileName) => Path.Combine(SidecarDir, Path.GetFileNameWithoutExtension(fileName) + ".flags.txt");

    public string? RecordedFlags(string fileName)
    {
        try { var p = FlagsPath(fileName); return File.Exists(p) ? File.ReadAllText(p).Trim() : null; }
        catch { return null; }
    }

    internal void DeleteSidecars(string fileName)
    {
        SafeDelete(RawVideoPath(fileName));
        SafeDelete(RawDataPath(fileName));
        SafeDelete(FlagsPath(fileName));
        if (!Directory.Exists(VariantDir)) return;
        foreach (var f in Directory.EnumerateFiles(VariantDir, Path.GetFileNameWithoutExtension(fileName) + "__*")) SafeDelete(f);
    }

    internal void DeleteVariantFiles(string variant)
    {
        var stem = Path.GetFileNameWithoutExtension(variant);
        SafeDelete(Path.Combine(VariantDir, variant));
        SafeDelete(Path.Combine(VariantDir, stem + ".raw.mp4"));
    }

    /// <summary>Starts a new recording. Width/height are the annotated frame size; larger frames are shrunk and made even.</summary>
    public RecordingWriter Begin(string sessionId, int width, int height, string? tenantId = null)
    {
        var tenant = TenantPaths.Normalize(tenantId);
        double k = width > _opt.RecordMaxWidth ? (double)_opt.RecordMaxWidth / width : 1.0;
        int w = Math.Max(2, (int)Math.Round(width * k) / 2 * 2);          // H.264 needs even sizes
        int h = Math.Max(2, (int)Math.Round(height * k) / 2 * 2);
        string name = $"traffic_{tenant}_{DateTime.Now:yyyyMMdd_HHmmss}_{sessionId}";

        var writer = new RecordingWriter(Path.Combine(Folder, name + ".raw.mp4"), Path.Combine(Folder, name + ".mp4"),
            Math.Max(1, _opt.RecordFps), new Size(w, h));
        _status[writer.FileName] = "recording";
        _log.LogInformation("Recording to {File}", writer.FinalPath);
        PruneOld(tenant);
        return writer;
    }

    /// <summary>Closes the file and converts it in the background, so stopping the analysis is not delayed.</summary>
    public void Complete(RecordingWriter writer)
    {
        writer.Dispose();
        _status[writer.FileName] = "processing";
        _ = Task.Run(() => Finish(writer));
    }

    private void Finish(RecordingWriter w)
    {
        try
        {
            if (!File.Exists(w.RawPath) || new FileInfo(w.RawPath).Length < 1024)
            {
                SafeDelete(w.RawPath);
                _status[w.FileName] = "failed";
                return;
            }
            if (ToBrowserMp4(w.RawPath, w.FinalPath))
            {
                SafeDelete(w.RawPath);
                _status[w.FileName] = "ready";
            }
            else
            {
                File.Move(w.RawPath, w.FinalPath, overwrite: true);        // no ffmpeg: keep the OpenCV file
                _status[w.FileName] = "ready-no-h264";
                _log.LogWarning("ffmpeg not found or failed: {File} may not play in browsers. Install ffmpeg or set FFMPEG_PATH.", w.FileName);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Finishing recording {File} failed", w.FileName);
            _status[w.FileName] = "failed";
        }
    }

    public IReadOnlyList<RecordingInfo> List(string? tenantId = null)
    {
        var tenant = TenantPaths.Normalize(tenantId);
        var items = new Dictionary<string, RecordingInfo>();
        foreach (var f in Directory.EnumerateFiles(Folder, "traffic_*.mp4"))
        {
            if (f.EndsWith(".raw.mp4", StringComparison.OrdinalIgnoreCase)) continue;
            var fi = new FileInfo(f);
            if (OwnerOf(fi.Name) != tenant) continue;
            string status = _status.TryGetValue(fi.Name, out var s) ? s : "ready";
            bool done = status is "ready" or "ready-no-h264";
            items[fi.Name] = new RecordingInfo(fi.Name, fi.Length, fi.CreationTimeUtc, status, UrlFor(fi.Name),
                done && HasSidecar(fi.Name), done ? RecordedFlags(fi.Name) : null);
        }
        foreach (var kv in _status.Where(k => (k.Value is "recording" or "processing" or "failed") && OwnerOf(k.Key) == tenant))
        {
            if (items.ContainsKey(kv.Key)) continue;
            var raw = new FileInfo(Path.Combine(Folder, Path.ChangeExtension(kv.Key, null) + ".raw.mp4"));
            items[kv.Key] = new RecordingInfo(kv.Key, raw.Exists ? raw.Length : 0,
                raw.Exists ? raw.CreationTimeUtc : DateTime.UtcNow, kv.Value, null);       // not downloadable yet
        }
        return items.Values.OrderByDescending(i => i.CreatedAt).ToList();
    }

    /// <summary>Full path of a finished recording, or null. Only names this service created are accepted.</summary>
    public string? Resolve(string fileName, string? tenantId = null)
    {
        if (!SafeName.IsMatch(fileName)) return null;
        if (OwnerOf(fileName) != TenantPaths.Normalize(tenantId)) return null;   // another company's recording
        if (_status.TryGetValue(fileName, out var s) && s is "recording" or "processing") return null;
        var path = Path.Combine(Folder, fileName);
        return File.Exists(path) ? path : null;
    }

    public bool Delete(string fileName, string? tenantId = null)
    {
        var path = Resolve(fileName, tenantId);
        if (path is null) return false;
        File.Delete(path);
        DeleteSidecars(fileName);
        _status.TryRemove(fileName, out _);
        return true;
    }

    private static string UrlFor(string name) => "/api/traffic-detection/recordings/" + name;

    /// <summary>Keeps disk use bounded: only the newest MaxRecordings finished videos are kept.</summary>
    private void PruneOld(string tenant)
    {
        if (_opt.MaxRecordings <= 0) return;
        var old = new DirectoryInfo(Folder).EnumerateFiles("traffic_*.mp4")
            .Where(f => !f.Name.EndsWith(".raw.mp4", StringComparison.OrdinalIgnoreCase) && OwnerOf(f.Name) == tenant)
            .OrderByDescending(f => f.CreationTimeUtc).Skip(_opt.MaxRecordings).ToList();
        foreach (var f in old) { SafeDelete(f.FullName); DeleteSidecars(f.Name); _status.TryRemove(f.Name, out _); }
    }

    private static void SafeDelete(string path) { try { File.Delete(path); } catch { } }

    // ---- ffmpeg (same approach as the Blazor app's VideoEncoder) ----
    private static string? FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { var p = Path.Combine(dir, exe); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    internal static bool ToBrowserMp4(string raw, string output)
    {
        var exe = FindFfmpeg();
        if (exe is null) return false;
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "-y", "-i", raw, "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264",
                                  "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", "-movflags", "+faststart", output })
            psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var so = p.StandardOutput.ReadToEndAsync(); var se = p.StandardError.ReadToEndAsync();   // drain both pipes
            if (!p.WaitForExit(TimeSpan.FromMinutes(15))) { try { p.Kill(true); } catch { } return false; }
            Task.WaitAll(new Task[] { so, se }, TimeSpan.FromSeconds(5));
            return p.ExitCode == 0 && File.Exists(output);
        }
        catch { return false; }
    }
}
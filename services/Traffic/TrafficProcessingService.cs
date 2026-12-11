using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using AIManagement.Api.Controllers;
using Microsoft.Extensions.Options;
using OpenCvSharp;


namespace AIManagement.Api.services;

/// <summary>
/// Headless Autonox host. Idle until the controller calls TryStart(); then it reads the RTSP stream, runs
/// vehicle detection + tracking, lane-change and speed logic, reads plates for violators, and broadcasts each
/// annotated frame plus a JSON list of tracked vehicles through StreamHub. Reconnects if the stream drops.
/// One analysis runs at a time.
/// </summary>
public sealed class TrafficProcessingService : BackgroundService, ITrafficProcessingService
{
    private sealed record Session(
        string Id, string Source, bool DoLane, bool DoSpeed, bool DoPlates, string? LanesPath, string? SpeedPath,
        string? OcrProfile, bool PlatesOnlyOnViolation, double? LimitKmh, double? Confidence, bool SaveVideo,
        bool HideLaneColors, bool HideSpeedZone, bool HideOutside, bool HidePlates);

    private sealed class Active
    {

        public Active(Session s) { S = s; }
        public Session S { get; }
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private enum EndReason { Cancelled, EndOfFile, StreamLost }
    private readonly record struct RunOutcome(EndReason Reason, long Frames);

    private readonly ITrafficBroadcaster _broadcaster;
    private readonly PlateModelsService _plateModels;
    private readonly TrafficRecordingService _recorder;
    private readonly TrafficOptions _opt;
    private readonly ILogger<TrafficProcessingService> _log;

    private readonly Channel<Active> _queue = Channel.CreateUnbounded<Active>();
    private Active? _active;
    private int _busy;

    private volatile string _state = "idle";
    private volatile string? _message;
    private volatile string? _sessionId;
    private volatile string? _source;
    private volatile string? _recordingFile;
    private DateTimeOffset? _startedAt;
    private long _frames;
    private double _fps;
    private volatile byte[]? _lastJpeg;
    private volatile IReadOnlyList<LiveVehicle> _lastVehicles = Array.Empty<LiveVehicle>();
    private volatile EngineStats? _lastStats;
    private readonly object _evLock = new();
    private readonly List<LiveEvent> _recentEvents = new();         // newest last, capped
    private Task? _frameSend;                                   // previous frame still being sent? then drop the next one

    private readonly TrafficUploadService _uploads;
    private readonly string _contentRoot;
    public TrafficProcessingService(ITrafficBroadcaster broadcaster, PlateModelsService plateModels, TrafficRecordingService recorder,
        TrafficUploadService uploads, IOptions<TrafficOptions> options, ILogger<TrafficProcessingService> log, IWebHostEnvironment env)
    {
        _broadcaster = broadcaster; _plateModels = plateModels; _recorder = recorder; _uploads = uploads;
        _opt = options.Value; _log = log; _contentRoot = env.ContentRootPath;
    }

    // ============================================================ control API (called by the controller)

    public StartResult TryStart(StartTrafficRequest req, out string? error)
    {
        error = Validate(req, out var session);
        if (error != null) return StartResult.Invalid;

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            error = "An analysis is already running. Stop it first.";
            return StartResult.AlreadyRunning;
        }
        var active = new Active(session!);
        _active = active;
        _sessionId = session!.Id;
        _source = string.IsNullOrWhiteSpace(req.UploadId) ? RtspFrameGrabber.Redact(session.Source) : "Uploaded video";
        _startedAt = DateTimeOffset.UtcNow;
        Interlocked.Exchange(ref _frames, 0); _fps = 0;
        _recordingFile = null;
        _lastJpeg = null; _lastStats = null; _lastVehicles = Array.Empty<LiveVehicle>();
        lock (_evLock) _recentEvents.Clear();
        SetState("starting", null);
        _queue.Writer.TryWrite(active);
        return StartResult.Started;
    }

    public async Task<TrafficStatus> StopAnalysisAsync(CancellationToken ct)
    {
        var a = _active;
        if (a is null) return GetStatus();
        SetState("stopping", null);
        try { a.Cts.Cancel(); } catch (ObjectDisposedException) { }
        await Task.WhenAny(a.Done.Task, Task.Delay(TimeSpan.FromSeconds(10), ct));
        return GetStatus();
    }

    public TrafficStatus GetStatus() =>
        new(_state, _message, _sessionId, _source, _startedAt, Interlocked.Read(ref _frames), Math.Round(_fps, 1), _recordingFile);

    public TrafficResults GetResults()
    {
        LiveEvent[] events;
        lock (_evLock) events = _recentEvents.Select(e => e with { ThumbBase64 = null }).ToArray();   // thumbnails left out: they are big
        return new TrafficResults(_state, _sessionId, Interlocked.Read(ref _frames), Math.Round(_fps, 1),
            _lastStats, _lastVehicles, events, _lastJpeg is not null);
    }

    public byte[]? GetSnapshotJpeg() => _lastJpeg;

    private string? Validate(StartTrafficRequest req, out Session? session)
    {
        session = null;

        string src;
        if (!string.IsNullOrWhiteSpace(req.UploadId))
        {
            var path = _uploads.Resolve(req.UploadId);
            if (path is null) return "The uploaded video was not found. Upload it again.";
            src = path;
        }
        else
        {
            src = (req.StreamUrl ?? "").Trim();
            if (src.Length == 0) return "StreamUrl or UploadId is required.";

            bool isCamera = src.All(char.IsDigit);
            bool allowedUrl = _opt.AllowedStreamPrefixes.Any(p => src.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            bool allowedFile = _opt.AllowFileSources && File.Exists(src);
            if (!isCamera && !allowedUrl && !allowedFile)
                return $"StreamUrl must start with one of: {string.Join(", ", _opt.AllowedStreamPrefixes)} (or be a camera index).";
        }

        if (!req.DetectLanes && !req.DetectSpeed && !req.ReadPlates) return "Turn on at least one of lanes, speed or plates.";

        var defaultConfigPath = ResolveDefaultConfigPath();
        if (!File.Exists(defaultConfigPath))
            return $"default.yaml not found. Checked path: '{defaultConfigPath}'. Content root: '{_contentRoot}'. " +
                   $"Working directory: '{Directory.GetCurrentDirectory()}'. Copy the configs and models folders into the content root.";

        string? lanes = null, speed = null;
        if (req.DetectLanes &&
            (lanes = TrafficCalibrationController.PathFor(_contentRoot, "lane", req.LanesFile)) is null)
        {
            return "LanesFile is required (a file name inside services/traffic/Calibration/lane) and must exist.";
        }
        if (req.DetectSpeed &&
            (speed = TrafficCalibrationController.PathFor(_contentRoot, "speed", req.SpeedFile)) is null)
        {
            return "SpeedFile is required (a file name inside services/traffic/Calibration/speed) and must exist.";
        }
        session = new Session(Guid.NewGuid().ToString("N")[..8], src, req.DetectLanes, req.DetectSpeed, req.ReadPlates,
            lanes, speed, string.IsNullOrWhiteSpace(req.OcrProfile) ? null : req.OcrProfile.Trim(),
            req.PlatesOnlyOnViolation, req.SpeedLimitKmh, req.Confidence, req.SaveVideo,
            req.HideLaneColors, req.HideSpeedZone, req.HideVehiclesOutsideLanes, req.HidePlates);
        return null;
    }


    /// <summary>Only a bare file name is accepted and it is looked up inside ./configs: no path tricks from the client.</summary>
    private static string? ResolveCalibration(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var calibrationDirectory = Path.Combine(
            AppContext.BaseDirectory,
            "Traffic",
            "Calibrations"
        );

        var path = Path.Combine(
            calibrationDirectory,
            Path.GetFileName(name.Trim())
        );

        return File.Exists(path) ? path : null;
    }

    // ============================================================ config and model paths

    /// <summary>First existing default.yaml; if none exists, the expected content-root location (for the error message).</summary>
    private string ResolveDefaultConfigPath()
    {
        string preferred = Path.Combine(_contentRoot, "configs", "default.yaml");
        string[] candidates =
        {
            preferred,
            Path.Combine(Directory.GetCurrentDirectory(), "configs", "default.yaml"),
            Path.Combine(AppContext.BaseDirectory, "configs", "default.yaml"),
            Path.Combine(_contentRoot, "services", "Traffic", "Calibration", "default.yaml"),
        };
        return candidates.FirstOrDefault(File.Exists) ?? preferred;
    }

    /// <summary>
    /// Turns relative paths inside the loaded config into absolute ones. A value is changed only if it does not
    /// resolve from the working directory (so what works today is untouched) and does exist under another root.
    /// </summary>
    private void ResolveRelativePaths(object cfg, string configPath)
    {
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        string[] roots =
        {
            Directory.GetParent(configDir)?.FullName ?? configDir,   // the folder that holds configs/
            _contentRoot,
            AppContext.BaseDirectory,
            configDir,
        };
        Visit(cfg, roots, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    private void Visit(object node, string[] roots, HashSet<object> seen)
    {
        if (!seen.Add(node)) return;

        foreach (var p in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
            var value = p.GetValue(node);

            if (value is string text)
            {
                if (p.CanWrite && FindUnderRoots(text, roots) is { } full)
                {
                    p.SetValue(node, full);
                    _log.LogInformation("Traffic config path {Property}: {Relative} -> {Full}", p.Name, text, full);
                }
            }
            // only walk into the config's own section classes, not framework types
            else if (value is not null && p.PropertyType.IsClass && p.PropertyType.Assembly == node.GetType().Assembly)
            {
                Visit(value, roots, seen);
            }
        }
    }

    private static string? FindUnderRoots(string value, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value)) return null;

        // must look like a path: has a folder part or an extension (so a profile name is never rewritten)
        if (value.IndexOfAny(new[] { '/', '\\' }) < 0 && !Path.HasExtension(value)) return null;

        if (File.Exists(value) || Directory.Exists(value)) return null;    // already works as it is

        return roots
            .Select(root => Path.GetFullPath(Path.Combine(root, value)))
            .FirstOrDefault(full => File.Exists(full) || Directory.Exists(full));
    }

    // ============================================================ background loop

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var active in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(active.Cts.Token, stoppingToken);
                try
                {
                    await RunSessionAsync(active.S, linked.Token);
                    SetState("idle", null);
                }
                catch (KeyNotFoundException ex)
                {
                    _log.LogError(ex, "A calibration file has the wrong format");
                    SetState("error", "A calibration file has the wrong format. Check that a lane file is chosen under Lane calibration and a speed file under Speed calibration.");
                }
                catch (OperationCanceledException) { SetState("idle", null); }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Traffic analysis stopped with an error");
                    SetState("error", ex.Message);
                }

                finally
                {
                    active.Done.TrySetResult();
                    active.Cts.Dispose();
                    _active = null;
                    Volatile.Write(ref _busy, 0);
                }
            }
        }
        catch (OperationCanceledException) { /* application shutting down */ }
    }

    private async Task RunSessionAsync(Session s, CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            RunOutcome outcome;
            try
            {
                // the frame loop is CPU-bound and blocking: give it its own thread, not a pool thread
                outcome = await Task.Factory.StartNew(() => RunOnce(s, ct),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch (StreamUnavailableException ex)
            {
                _log.LogWarning("{Message}", ex.Message);
                outcome = new RunOutcome(EndReason.StreamLost, 0);
            }

            if (outcome.Reason is EndReason.Cancelled or EndReason.EndOfFile) return;
            if (!_opt.AutoReconnect) throw new InvalidOperationException("The stream was lost and AutoReconnect is off.");

            if (outcome.Frames > 0) attempt = 0;                // it had been working: start the back-off over
            attempt++;
            if (_opt.MaxReconnectAttempts > 0 && attempt > _opt.MaxReconnectAttempts)
                throw new InvalidOperationException($"Gave up after {attempt - 1} reconnect attempts.");

            SetState("reconnecting", $"Stream lost, retrying (attempt {attempt})");
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt)), ct);
        }
    }
    /// <summary>One connection to the stream, from open to drop/stop. Runs on a dedicated thread.</summary>
    private RunOutcome RunOnce(Session s, CancellationToken ct)
    {
        // fresh config per run: the engine writes the calibration path / overrides into it
        var configPath = ResolveDefaultConfigPath();
        var cfg = AutonoxConfig.Load(configPath);
        ResolveRelativePaths(cfg, configPath);
        _log.LogInformation("Traffic start: config={Config} lanes={Lanes} speed={Speed}", configPath, s.LanesPath, s.SpeedPath);
        if (s.OcrProfile != null) cfg.Plates.OcrProfile = s.OcrProfile;
        if (s.LimitKmh is { } lim) cfg.Speed.LimitKmh = lim;
        if (s.Confidence is { } conf) cfg.Detector.Conf = conf;

        // shared across runs (loaded once per OCR profile by PlateModelsService)
        PlateModels? models = s.DoPlates ? _plateModels.Get(cfg.Plates.OcrProfile ?? "") : null;
        double target = Math.Max(1, _opt.TargetFps);
        string recordedFlags = $"L{Convert.ToInt32(s.HideLaneColors)}Z{Convert.ToInt32(s.HideSpeedZone)}O{Convert.ToInt32(s.HideOutside)}P{Convert.ToInt32(s.HidePlates)}";
        using var grabber = new RtspFrameGrabber(s.Source, target);
        if (!grabber.WaitForFirstFrame(TimeSpan.FromSeconds(15)))
            throw new StreamUnavailableException("No frames received within 15 seconds.");

        long seq = 0;
        if (!grabber.TryTakeLatest(ref seq, out var first, out _) || first is null)
            throw new StreamUnavailableException("The stream delivered no usable frame.");

        int srcW = first.Cols, srcH = first.Rows;

        using var engine = new LiveTrafficEngine(cfg, new LiveTrafficOptions
        {
            DoLane = s.DoLane,
            DoSpeed = s.DoSpeed,
            DoPlates = s.DoPlates,
            LanesPath = s.LanesPath,
            SpeedPath = s.SpeedPath,
            PlatesOnlyOnViolation = s.PlatesOnlyOnViolation,
            HideLaneColors = s.HideLaneColors,
            HideSpeedZone = s.HideSpeedZone,
            HideOutside = s.HideOutside,
            HidePlates = s.HidePlates,
        }, models);
        using (first) engine.Initialize(srcW, srcH, grabber.IsFile ? grabber.EffectiveFps : target, first);   // first frame = camera-motion reference

        SetState("running", null);
        var clock = Stopwatch.StartNew();
        double interval = 1.0 / target;
        double lastStart = clock.Elapsed.TotalSeconds;
        int idx = 0;
        long frames = 0;
        double lastLog = 0;

        RecordingWriter? rec = null;
        TrafficRawCapture? rawCap = null;
        bool recOff = false;
        bool capOff = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!grabber.TryTakeLatest(ref seq, out var frame, out double ts) || frame is null)
                {
                    if (grabber.Faulted) return new RunOutcome(grabber.EndOfFile ? EndReason.EndOfFile : EndReason.StreamLost, frames);
                    Thread.Sleep(5);
                    continue;
                }

                double t0 = clock.Elapsed.TotalSeconds;
                using (frame)
                {
                    // 0) clean copy FIRST: Process() draws the overlay into `frame`
                    Mat? rawCopy = (s.SaveVideo && _opt.SaveRawForRerender && !capOff) ? frame.Clone() : null;
                    try
                    {
                        // 1) detect, track, lanes, speed, selective plates. The overlay is drawn INTO `frame`.
                        var result = engine.Process(frame, idx++, ts);
                        frames++;
                        Interlocked.Exchange(ref _frames, frames);
                        double dt = t0 - lastStart; lastStart = t0;
                        if (dt > 0) _fps = _fps == 0 ? 1 / dt : 0.9 * _fps + 0.1 * (1 / dt);

                        // 2) broadcast
                        var stats = engine.Stats(_fps);
                        Broadcast(s, frame, result, stats, srcW, srcH);

                        // 3) save the annotated frame to the result video
                        if (s.SaveVideo && !recOff)
                        {
                            try
                            {
                                rec ??= _recorder.Begin(s.Id, frame.Cols, frame.Rows);
                                _recordingFile = rec.FileName;
                                rec.Write(frame, ts);
                            }
                            catch (Exception ex)
                            {
                                recOff = true;                  // do not retry on every frame; the analysis itself carries on
                                _log.LogError(ex, "Saving the result video failed; analysis continues without it");
                            }
                        }

                        // 4) hand the CLEAN frame + what was drawn to the background saver
                        if (rawCopy is not null && rec is not null)
                        {
                            try
                            {
                                rawCap ??= _recorder.BeginCapture(rec.FileName, rawCopy.Cols, rawCopy.Rows, recordedFlags);
                                rawCap.Enqueue(rawCopy, ts, result.Overlay);    // the capture now owns rawCopy
                                rawCopy = null;
                            }
                            catch (Exception ex)
                            {
                                capOff = true;
                                _log.LogError(ex, "Saving the data for re-rendering failed; this recording will only have the original video");
                            }
                        }

                        if (t0 - lastLog >= 5)      // a heartbeat in the console: proof the detector is seeing vehicles
                        {
                            lastLog = t0;
                            _log.LogInformation(
                                "Traffic: {Frames} frames, {Fps:F1} fps, {Now} vehicles in view, {Unique} seen, {Lane} lane events, {Speed} speed events, {Plates} plates",
                                frames, _fps, stats.VehiclesNow, stats.Unique, stats.LaneEvents, stats.SpeedEvents, stats.Plates);
                        }
                    }
                    finally { rawCopy?.Dispose(); }     // still ours if it was not handed over
                }

                double spent = clock.Elapsed.TotalSeconds - t0;
                if (!grabber.IsFile && spent < interval) Thread.Sleep(TimeSpan.FromSeconds(interval - spent));// frames arriving meanwhile are skipped
            }
            return new RunOutcome(EndReason.Cancelled, frames);
        }
        finally
        {
            if (rawCap is not null)
            {
                rawCap.Dispose();
                if (rawCap.Faulted) _log.LogError("Saving the data for re-rendering failed; this recording will only have the original video");
                else if (rawCap.Dropped > 0) _log.LogWarning("{N} frames were not kept for re-rendering because the disk or CPU could not keep up", rawCap.Dropped);
            }
            if (rec is not null) _recorder.Complete(rec);     // close the file and convert it in the background
        }
    }

    // ============================================================ broadcasting

    private void Broadcast(Session s, Mat annotated, LiveFrameResult r, EngineStats stats, int srcW, int srcH)
    {
        // Encoded once per frame: used for the snapshot endpoint and (if the client can keep up) for SignalR.
        byte[] jpeg = EncodeJpeg(annotated, out int w, out int h);
        _lastJpeg = jpeg; _lastVehicles = r.Vehicles; _lastStats = stats;

        // Violations must not be lost, so each is sent on its own, immediately.
        foreach (var ev in r.NewEvents)
        {
            RememberEvent(ev);
            Observe(_broadcaster.SendAsync(_opt.EventMethod, new TrafficEventPayload(s.Id, ev), _opt.HubGroup));
        }

        // Frames are droppable: if the previous one is still on its way (slow client), skip this one
        // instead of queueing, so latency never builds up.
        if (_frameSend is { IsCompleted: false }) return;

        var payload = new TrafficFramePayload(s.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Convert.ToBase64String(jpeg), w, h, srcW, srcH, r.Vehicles, stats);
        _frameSend = _broadcaster.SendAsync(_opt.FrameMethod, payload, _opt.HubGroup);
        Observe(_frameSend);
    }

    private void RememberEvent(LiveEvent ev)
    {
        lock (_evLock)
        {
            int i = ev.IsUpdate ? _recentEvents.FindIndex(e => e.Id == ev.Id) : -1;
            if (i >= 0) _recentEvents[i] = _recentEvents[i] with { Detail = ev.Detail, Ts = ev.Ts };   // keep the thumbnail
            else _recentEvents.Add(ev);
            if (_recentEvents.Count > 100) _recentEvents.RemoveAt(0);
        }
    }

    /// <summary>Annotated frame -> (optionally shrunk) JPEG bytes.</summary>
    private byte[] EncodeJpeg(Mat annotated, out int width, out int height)
    {
        Mat src = annotated;
        Mat? small = null;
        if (annotated.Cols > _opt.MaxFrameWidth)
        {
            double k = (double)_opt.MaxFrameWidth / annotated.Cols;
            small = new Mat();
            Cv2.Resize(annotated, small, new Size(0, 0), k, k, InterpolationFlags.Area);
            src = small;
        }
        try
        {
            width = src.Cols; height = src.Rows;
            Cv2.ImEncode(".jpg", src, out byte[] jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, _opt.JpegQuality));
            return jpeg;
        }
        finally { small?.Dispose(); }
    }

    private void Observe(Task t) =>
        t.ContinueWith(x => _log.LogDebug(x.Exception, "SignalR send failed"), TaskContinuationOptions.OnlyOnFaulted);

    private void SetState(string state, string? message)
    {
        _state = state; _message = message;
        Observe(_broadcaster.SendAsync(_opt.StatusMethod, new TrafficStatusPayload(state, message, _sessionId), _opt.HubGroup));
    }
}
using System.Diagnostics;
using System.Threading.Channels;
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
        string? OcrProfile, bool PlatesOnlyOnViolation, double? LimitKmh, double? Confidence);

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
    private readonly TrafficOptions _opt;
    private readonly ILogger<TrafficProcessingService> _log;

    private readonly Channel<Active> _queue = Channel.CreateUnbounded<Active>();
    private Active? _active;
    private int _busy;

    private volatile string _state = "idle";
    private volatile string? _message;
    private volatile string? _sessionId;
    private volatile string? _source;
    private DateTimeOffset? _startedAt;
    private long _frames;
    private double _fps;
    private Task? _frameSend;                                   // previous frame still being sent? then drop the next one

    public TrafficProcessingService(ITrafficBroadcaster broadcaster, PlateModelsService plateModels,
        IOptions<TrafficOptions> options, ILogger<TrafficProcessingService> log)
    {
        _broadcaster = broadcaster; _plateModels = plateModels; _opt = options.Value; _log = log;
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
        _source = RtspFrameGrabber.Redact(session.Source);
        _startedAt = DateTimeOffset.UtcNow;
        Interlocked.Exchange(ref _frames, 0); _fps = 0;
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
        new(_state, _message, _sessionId, _source, _startedAt, Interlocked.Read(ref _frames), Math.Round(_fps, 1));

    private string? Validate(StartTrafficRequest req, out Session? session)
    {
        session = null;
        string src = (req.StreamUrl ?? "").Trim();
        if (src.Length == 0) return "StreamUrl is required.";

        bool isCamera = src.All(char.IsDigit);
        bool allowedUrl = _opt.AllowedStreamPrefixes.Any(p => src.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        bool allowedFile = _opt.AllowFileSources && File.Exists(src);
        if (!isCamera && !allowedUrl && !allowedFile)
            return $"StreamUrl must start with one of: {string.Join(", ", _opt.AllowedStreamPrefixes)} (or be a camera index).";

        if (!req.DetectLanes && !req.DetectSpeed && !req.ReadPlates) return "Turn on at least one of lanes, speed or plates.";
        if (!File.Exists(Path.Combine("configs", "default.yaml")))
            return $"configs/default.yaml not found. The API's working directory is '{Directory.GetCurrentDirectory()}': " +
                   "copy the configs and models folders there.";

        string? lanes = null, speed = null;
        if (req.DetectLanes && (lanes = ResolveCalibration(req.LanesFile)) is null)
            return "LanesFile is required (a file name inside the configs folder) and must exist.";
        if (req.DetectSpeed && (speed = ResolveCalibration(req.SpeedFile)) is null)
            return "SpeedFile is required (a file name inside the configs folder) and must exist.";

        session = new Session(Guid.NewGuid().ToString("N")[..8], src, req.DetectLanes, req.DetectSpeed, req.ReadPlates,
            lanes, speed, string.IsNullOrWhiteSpace(req.OcrProfile) ? null : req.OcrProfile.Trim(),
            req.PlatesOnlyOnViolation, req.SpeedLimitKmh, req.Confidence);
        return null;
    }

    /// <summary>Only a bare file name is accepted and it is looked up inside ./configs: no path tricks from the client.</summary>
    private static string? ResolveCalibration(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var path = Path.Combine("configs", Path.GetFileName(name.Trim()));
        return File.Exists(path) ? path : null;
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
        var cfg = AutonoxConfig.Load("configs/default.yaml");
        if (s.OcrProfile != null) cfg.Plates.OcrProfile = s.OcrProfile;
        if (s.LimitKmh is { } lim) cfg.Speed.LimitKmh = lim;
        if (s.Confidence is { } conf) cfg.Detector.Conf = conf;

        // shared across runs (loaded once per OCR profile by PlateModelsService)
        PlateModels? models = s.DoPlates ? _plateModels.Get(cfg.Plates.OcrProfile ?? "") : null;

        using var grabber = new RtspFrameGrabber(s.Source);
        if (!grabber.WaitForFirstFrame(TimeSpan.FromSeconds(15)))
            throw new StreamUnavailableException("No frames received within 15 seconds.");

        long seq = 0;
        if (!grabber.TryTakeLatest(ref seq, out var first, out _) || first is null)
            throw new StreamUnavailableException("The stream delivered no usable frame.");

        int srcW = first.Cols, srcH = first.Rows;
        double target = Math.Max(1, _opt.TargetFps);
        using var engine = new LiveTrafficEngine(cfg, new LiveTrafficOptions
        {
            DoLane = s.DoLane, DoSpeed = s.DoSpeed, DoPlates = s.DoPlates,
            LanesPath = s.LanesPath, SpeedPath = s.SpeedPath, PlatesOnlyOnViolation = s.PlatesOnlyOnViolation,
        }, models);
        using (first) engine.Initialize(srcW, srcH, target, first);     // first frame = camera-motion reference

        SetState("running", null);
        var clock = Stopwatch.StartNew();
        double interval = 1.0 / target;
        double lastStart = clock.Elapsed.TotalSeconds;
        int idx = 0;
        long frames = 0;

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
                // 1) detect, track, lanes, speed, selective plates. The overlay is drawn INTO `frame`.
                var result = engine.Process(frame, idx++, ts);
                frames++;
                Interlocked.Exchange(ref _frames, frames);
                double dt = t0 - lastStart; lastStart = t0;
                if (dt > 0) _fps = _fps == 0 ? 1 / dt : 0.9 * _fps + 0.1 * (1 / dt);

                // 2) broadcast
                Broadcast(s, frame, result, engine.Stats(_fps), srcW, srcH);
            }

            double spent = clock.Elapsed.TotalSeconds - t0;
            if (spent < interval) Thread.Sleep(TimeSpan.FromSeconds(interval - spent));   // frames arriving meanwhile are skipped
        }
        return new RunOutcome(EndReason.Cancelled, frames);
    }

    // ============================================================ broadcasting

    private void Broadcast(Session s, Mat annotated, LiveFrameResult r, EngineStats stats, int srcW, int srcH)
    {
        // Violations must not be lost, so each is sent on its own, immediately.
        foreach (var ev in r.NewEvents)
            Observe(_broadcaster.SendAsync(_opt.EventMethod, new TrafficEventPayload(s.Id, ev), _opt.HubGroup));

        // Frames are droppable: if the previous one is still on its way (slow client), skip this one
        // instead of queueing, so latency never builds up.
        if (_frameSend is { IsCompleted: false }) return;

        string image = EncodeJpegBase64(annotated, out int w, out int h);
        var payload = new TrafficFramePayload(s.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            image, w, h, srcW, srcH, r.Vehicles, stats);
        _frameSend = _broadcaster.SendAsync(_opt.FrameMethod, payload, _opt.HubGroup);
        Observe(_frameSend);
    }

    /// <summary>Annotated frame -> (optionally shrunk) JPEG -> base64 string.</summary>
    private string EncodeJpegBase64(Mat annotated, out int width, out int height)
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
            return Convert.ToBase64String(jpeg);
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

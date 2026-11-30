using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using AIManagement.Api.Repositories;
using AIManagement.Api.Services;
using OpenCvSharp;

namespace AIManagement.Api.services;

public sealed record PersonRow(string EmployeeId, string Name, float Similarity,
    DateTime FirstSeen, DateTime LastSeen, bool Present);

public sealed record AlertRow(DateTime At, string? SnapshotUrl);

// One best snapshot for one person (or one phone pick-up). Kept in memory only.
public sealed class BestShot
{
    public string Key = "";
    public string Name = "";
    public byte[] Jpeg = Array.Empty<byte>();
    public float Score;
    public bool Phone;
    public int Version;
    public DateTime FirstAt;
    public DateTime UpdatedAt;
}

// What the browser gets inside /state (no image bytes)
public sealed record ShotInfo(string Key, string Name, bool Phone, int Version, DateTime FirstAt, DateTime UpdatedAt);

public sealed class CameraState
{
    public string CameraId { get; init; } = "";
    public string Status { get; set; } = "starting";   // starting | online | offline | error
    public string? Error { get; set; }
    public DateTime? LastFrameAt { get; set; }
    public int PhonesInHand { get; set; }
    public bool AlertActive { get; set; }
    public List<AlertRow> Alerts { get; set; } = new();
    public List<PersonRow> People { get; set; } = new();
    [JsonIgnore] public CameraOverlay? Overlay { get; set; }
    public double HeldSeconds { get; set; }

    // ---- best snapshot per person ----
    private const int MaxShots = 30;
    private readonly object _lock = new();
    private readonly Dictionary<string, BestShot> _bests = new();

    // Newest person first (like a playlist). Serialized into /state.
    public IReadOnlyList<ShotInfo> Shots
    {
        get
        {
            lock (_lock)
                return _bests.Values
                    .OrderByDescending(b => b.FirstAt)
                    .Select(b => new ShotInfo(b.Key, b.Name, b.Phone, b.Version, b.FirstAt, b.UpdatedAt))
                    .ToList();
        }
    }

    public byte[]? GetShot(string key)
    {
        lock (_lock) return _bests.TryGetValue(key, out var b) ? b.Jpeg : null;
    }

    // paint() is only called when the shot is new or better, so a JPEG is not encoded every frame
    public void Offer(string key, string name, bool phone, float score, Func<byte[]> paint)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;

            if (_bests.TryGetValue(key, out var b))
            {
                b.UpdatedAt = now;
                b.Name = name;
                if (score <= b.Score + 0.02f) return;

                b.Jpeg = paint();
                b.Score = score;
                b.Phone = phone;
                b.Version++;
                return;
            }

            _bests[key] = new BestShot
            {
                Key = key,
                Name = name,
                Jpeg = paint(),
                Score = score,
                Phone = phone,
                Version = 1,
                FirstAt = now,
                UpdatedAt = now
            };

            if (_bests.Count > MaxShots)   // drop the card that was updated longest ago
                _bests.Remove(_bests.Values.OrderBy(x => x.UpdatedAt).First().Key);
        }
    }
}

public sealed class CameraMonitor : BackgroundService
{
    private const int FrameIntervalMs = 500;       // ~2 analysed frames per second per camera
    private const double AlertAfterSeconds = 20;   // same rule as the browser version
    private const double HoldSeconds = 2;          // keeps a phone "held" through short misses
    private const double ClearAfterSeconds = 3;    // phone gone this long = reset the timer
    private const float FaceSimilarityThreshold = 0.40f;   // same as RecognizeStream

    // One face inference at a time across all cameras (DirectML)
    private static readonly SemaphoreSlim FaceGate = new(1, 1);

    private readonly CameraStore _store;
    private readonly StreamHub _hub;
    private readonly PhoneUseService _phoneUse;
    private readonly PhoneDetectionService _phones;
    private readonly PhoneSnapshotService _snapshots;
    private readonly FaceInferenceService _faceInference;
    private readonly FaceRepository _faceRepo;
    private readonly StickyIdentityService _sticky;
    private readonly SnapshotService _faceSnapshots;
    private readonly string _baseUrl;

    private readonly ConcurrentDictionary<string, (string Signature, CancellationTokenSource Cts)> _running = new();
    public ConcurrentDictionary<string, CameraState> States { get; } = new();

    public CameraMonitor(
        CameraStore store, StreamHub hub, PhoneUseService phoneUse, PhoneDetectionService phones,
        PhoneSnapshotService snapshots, FaceInferenceService faceInference, FaceRepository faceRepo,
        StickyIdentityService sticky, SnapshotService faceSnapshots, IConfiguration config)
    {
        _store = store; _hub = hub; _phoneUse = phoneUse; _phones = phones; _snapshots = snapshots;
        _faceInference = faceInference; _faceRepo = faceRepo; _sticky = sticky; _faceSnapshots = faceSnapshots;
        _baseUrl = config["PublicBaseUrl"] ?? "https://localhost:7112";
    }

    // Every 5 seconds: start workers for new cameras, restart changed ones, stop removed ones
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Reconcile(stoppingToken); }
            catch (Exception ex) { Console.WriteLine($"[monitor] reconcile failed: {ex.Message}"); }

            try { await Task.Delay(5000, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        foreach (var r in _running.Values) r.Cts.Cancel();
    }

    private void Reconcile(CancellationToken stoppingToken)
    {
        var wanted = _store.All().Where(c => c.Modules.Count > 0).ToDictionary(c => c.Id);

        foreach (var id in _running.Keys.Where(id => !wanted.ContainsKey(id)).ToList())
            Stop(id);

        foreach (var cam in wanted.Values)
        {
            var signature = cam.Url + "|" + string.Join(",", cam.Modules.OrderBy(m => m));
            if (_running.TryGetValue(cam.Id, out var current))
            {
                if (current.Signature == signature) continue;
                Stop(cam.Id);                          // url or modules changed: restart
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _running[cam.Id] = (signature, cts);
            _ = Task.Run(() => RunCamera(cam, cts.Token));
        }
    }

    private void Stop(string id)
    {
        if (_running.TryRemove(id, out var r)) r.Cts.Cancel();
        States.TryRemove(id, out _);
    }

    private static byte[] Paint(Mat frame, CameraOverlay overlay)
    {
        using var canvas = frame.Clone();
        OverlayPainter.Draw(canvas, overlay);
        return canvas.ToBytes(".jpg");
    }

    private async Task<List<FaceInferenceResult>> AnalyzeFaces(byte[] jpeg, CancellationToken ct)
    {
        await FaceGate.WaitAsync(ct);
        try { return (await _faceInference.AnalyzeFacesAsync(jpeg, ct)).ToList(); }
        finally { FaceGate.Release(); }
    }

    private async Task RunCamera(CameraRecord cam, CancellationToken ct)
    {
        var state = States.GetOrAdd(cam.Id, id => new CameraState { CameraId = id });
        var doPhone = cam.Modules.Contains("phone");
        var doFace = cam.Modules.Contains("face");
        var streamKey = $"cam:{cam.Id}";

        var recentHeld = new List<(PhoneDetection Box, DateTime Time)>();
        DateTime? heldSince = null;
        var lastHeld = DateTime.MinValue;
        var alerted = false;
        var phoneSession = 0;   // a new number each time a phone is picked up, so each pick-up gets its own card

        var people = new Dictionary<string, PersonRow>();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (jpeg, error) = await _hub.GetFrameAsync(cam.Url);
                if (jpeg == null)
                {
                    state.Status = "offline"; state.Error = error; state.Overlay = null;
                    await Task.Delay(5000, ct);
                    continue;
                }

                using var frame = Cv2.ImDecode(jpeg, ImreadModes.Color);
                if (frame.Empty()) { await Task.Delay(FrameIntervalMs, ct); continue; }

                var now = DateTime.UtcNow;
                state.Status = "online"; state.Error = null; state.LastFrameAt = now;

                var faceBoxes = new List<OverlayBox>();
                var phoneBoxes = new List<OverlayBox>();
                var fireAlert = false;

                // Snapshot candidates found in this frame: one per person, one per phone pick-up
                var candidates = new List<(string Key, string Name, float Score, bool Phone, OverlayBox Box)>();

                // ---------------- FACE ----------------
                if (doFace)
                {
                    var faces = await AnalyzeFaces(jpeg, ct);

                    var input = new List<StickyFace>();
                    foreach (var f in faces)
                    {
                        var match = await _faceRepo.FindMatchAsync(f.Embedding);
                        var ok = match.HasValue && match.Value.Similarity >= FaceSimilarityThreshold;
                        input.Add(new StickyFace(
                            f.X, f.Y, f.Width, f.Height, f.Embedding, ok,
                            ok ? match.Value.EmployeeId : "UNKNOWN",
                            ok ? match.Value.Name : "Unknown",
                            match.HasValue ? match.Value.Similarity : 0f));
                    }

                    // always call it, even with no faces, so faces that left are released
                    var results = _sticky.Resolve(streamKey, input);

                    for (var i = 0; i < faces.Count; i++)
                    {
                        var f = faces[i];
                        var r = results[i];

                        faceBoxes.Add(new OverlayBox(f.X, f.Y, f.Width, f.Height,
                            r.Recognized ? $"{r.Name} {r.Similarity * 100:0}%" : "Unknown", r.Recognized));

                        // one snapshot card per person (all unknown faces share the "UNKNOWN" card)
                        candidates.Add(($"face:{r.EmployeeId}", r.Name,
                            r.Recognized ? f.DetectionConfidence : f.DetectionConfidence * 0.5f,
                            false, faceBoxes[^1]));

                        people[r.EmployeeId] = people.TryGetValue(r.EmployeeId, out var p)
                            ? p with { Name = r.Name, Similarity = Math.Max(p.Similarity, r.Similarity), LastSeen = now }
                            : new PersonRow(r.EmployeeId, r.Name, r.Similarity, now, now, true);

                        // saves the best crop per person; the raw frame has no boxes drawn on it
                        await _faceSnapshots.OfferAsync(
                            jpeg, f.X, f.Y, f.Width, f.Height, f.DetectionConfidence, f.Embedding,
                            r.EmployeeId, r.Name, r.Similarity, $"camera:{cam.Name}", SnapshotMode.BestPerSession);
                    }

                    state.People = people.Values
                        .OrderByDescending(p => p.LastSeen)
                        .Select(p => p with { Present = (now - p.LastSeen).TotalSeconds < 4 })
                        .ToList();
                }

                // ---------------- PHONE ----------------
                if (doPhone)
                {
                    var analysis = _phoneUse.Analyze(frame);

                    recentHeld.RemoveAll(h => (now - h.Time).TotalSeconds > HoldSeconds);
                    var held = analysis.Phones
                        .Where(u => u.Status != PhoneStatus.NotInHand ||
                                    recentHeld.Any(h => PhoneDetectionService.IoU(h.Box, u.Phone) > 0.3f))
                        .Select(u => u.Phone)
                        .ToList();
                    foreach (var p in held) recentHeld.Add((p, now));

                    state.PhonesInHand = held.Count;
                    foreach (var p in held)
                    {
                        phoneBoxes.Add(new OverlayBox(p.X, p.Y, p.Width, p.Height,
                            $"phone in hand {p.Confidence * 100:0}%", true));
                    }

                    if (held.Count > 0)
                    {
                        lastHeld = now;
                        if (heldSince == null) { heldSince = now; phoneSession++; }

                        // a phone card ranks above face cards (score above 1)
                        candidates.Add(($"phone-{phoneSession}", "Phone in hand",
                            1f + held.Max(h => h.Confidence), true, phoneBoxes[0]));

                        if (!alerted && (now - heldSince.Value).TotalSeconds >= AlertAfterSeconds)
                        {
                            alerted = true;
                            fireAlert = true;
                        }
                    }
                    else if ((now - lastHeld).TotalSeconds > ClearAfterSeconds)
                    {
                        heldSince = null; alerted = false; state.AlertActive = false;
                    }
                    state.HeldSeconds = held.Count > 0 && heldSince.HasValue ? (now - heldSince.Value).TotalSeconds : 0;
                }

                // ---------------- publish for the viewer ----------------
                var overlay = new CameraOverlay(faceBoxes, phoneBoxes, now);
                state.Overlay = faceBoxes.Count + phoneBoxes.Count > 0 ? overlay : null;

                foreach (var c in candidates)
                {
                    // a face card shows only that person's box; a phone card shows everything in the frame
                    var ov = c.Phone
                        ? overlay
                        : new CameraOverlay(new List<OverlayBox> { c.Box }, new List<OverlayBox>(), now);

                    state.Offer(c.Key, c.Name, c.Phone, c.Score, () => Paint(frame, ov));
                }

                if (fireAlert)
                {
                    state.AlertActive = true;

                    // the alert frame becomes this phone's card
                    state.Offer($"phone-{phoneSession}", "Phone in hand", true, 100f, () => Paint(frame, overlay));

                    var saved = await _snapshots.SaveAsync(Paint(frame, overlay), null, _baseUrl, ct);
                    state.Alerts = state.Alerts.Prepend(new AlertRow(now, saved?.Url)).Take(20).ToList();
                    Console.WriteLine($"[monitor] ALERT {cam.Name}: phone in hand for {AlertAfterSeconds:0}s");
                }

                await Task.Delay(FrameIntervalMs, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                state.Status = "error"; state.Error = ex.Message;
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
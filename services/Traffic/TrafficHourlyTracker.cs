using AIManagement.Api.Models;
using AIManagement.Api.services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AIManagement.Api.Services;

public sealed record TrafficHourlyCount(DateTime Hour, int Vehicles, int Violations);

// The traffic engine only keeps running totals for the current session, with no per-hour history.
// This class samples those totals and adds the growth to the current hour, so the dashboard can
// draw "detections per hour" for the last 24 hours (kept in memory).
//
// Two sources are sampled:
//   * the AI Modules traffic session (ITrafficProcessingService)  -> Sample()
//   * every camera that has the "traffic" module (CameraMonitor)   -> SampleCameras()
//
// State is kept per tenant (company), always under the key returned by NormalizeTenant(), so one
// company's session never mixes with another's and writers and readers always agree on the key.
//
// All the data is STATIC, so it does not matter how many instances DI creates or how the class is
// registered: the background sampler and the dashboard controller always share the same buckets.
// Sampling is idempotent (it only adds growth since the last sample), so it is safe for both the
// background timer and the controller to call Sample() / SampleCameras().
//
// Remember to register the background timer once:  builder.Services.AddHostedService<TrafficHourlyTracker>();
public sealed class TrafficHourlyTracker : BackgroundService
{
    private const string DefaultTenant = "default";
    private const string TrafficModule = "traffic";

    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(5);

    private static readonly object Gate = new();

    // Keyed by normalized tenant ID, only touched while holding Gate
    private static readonly Dictionary<string, TenantState> Tenants = new(StringComparer.Ordinal);

    // Keyed by camera ID, only touched while holding Gate
    private static readonly Dictionary<string, CameraSample> CameraLast = new(StringComparer.Ordinal);

    private sealed class TenantState
    {
        public Dictionary<DateTime, (int Vehicles, int Violations)> Buckets { get; } = new();
        public string? LastSession { get; set; }
        public int LastVehicles { get; set; }
        public int LastViolations { get; set; }
    }

    // What one camera had counted at the previous sample.
    // Holds the CameraState instance too: CameraMonitor creates a new one whenever it restarts
    // a camera's worker, so a different instance means the counters began again.
    private sealed class CameraSample
    {
        public CameraState? State { get; set; }
        public int Vehicles { get; set; }
        public int Violations { get; set; }
    }

    private readonly IServiceProvider _services;

    public TrafficHourlyTracker(IServiceProvider services)
    {
        _services = services;
    }

    // ---- shared helpers (also used by DashboardController so both sides agree) ----

    /// <summary>The one place a tenant ID becomes a dictionary key / comparison value.</summary>
    public static string NormalizeTenant(string? tenantId) =>
        string.IsNullOrWhiteSpace(tenantId) ? DefaultTenant : TenantPaths.Normalize(tenantId);

    /// <summary>Case-insensitive check for the "traffic" module.</summary>
    public static bool HasTrafficModule(IEnumerable<string>? modules) =>
        modules is not null &&
        modules.Any(m => string.Equals(m, TrafficModule, StringComparison.OrdinalIgnoreCase));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Resolved here (not in the constructor) so a missing service never stops the app.
        // Each source is optional: camera sampling runs even without the session service, and vice versa.
        var traffic = _services.GetService<ITrafficProcessingService>();
        var monitor = _services.GetService<CameraMonitor>();
        var cameras = _services.GetService<CameraStore>();
        var sampleCameras = monitor is not null && cameras is not null;

        if (traffic is null)
            Console.WriteLine("TrafficHourlyTracker: ITrafficProcessingService is not registered, session sampling is off.");
        if (!sampleCameras)
            Console.WriteLine("TrafficHourlyTracker: CameraMonitor / CameraStore are not registered, camera sampling is off.");
        if (traffic is null && !sampleCameras)
            return;

        Console.WriteLine("TrafficHourlyTracker: started.");
        using var timer = new PeriodicTimer(SampleEvery);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (traffic is not null)
                {
                    try { Sample(traffic); }
                    catch (Exception ex) { Console.WriteLine($"TrafficHourlyTracker: sample failed: {ex.Message}"); }
                }

                if (sampleCameras)
                {
                    try { SampleCameras(monitor!, cameras!); }
                    catch (Exception ex) { Console.WriteLine($"TrafficHourlyTracker: camera sample failed: {ex.Message}"); }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // application shutting down
        }
    }

    // Adds whatever the traffic engine counted since the previous sample to the owner's hourly buckets
    public static void Sample(ITrafficProcessingService traffic)
    {
        // The service is asked with the owner's ID exactly as it knows it (raw), the same way the
        // controller asks with the request's raw tenant. Only the bucket key is normalized.
        var owner = string.IsNullOrWhiteSpace(traffic.OwnerTenantId) ? DefaultTenant : traffic.OwnerTenantId!;
        var key = NormalizeTenant(owner);

        var results = traffic.GetResults(owner);
        var stats = results.Stats;
        if (stats is null || results.SessionId is null) return;

        var vehicles = stats.Unique;
        var violations = stats.LaneEvents + stats.SpeedEvents;
        var startedAt = traffic.GetStatus(owner).StartedAt;

        lock (Gate)
        {
            var state = StateFor(key);

            // A new analysis session counts from zero again
            var isNewSession = results.SessionId != state.LastSession;
            if (isNewSession)
            {
                state.LastSession = results.SessionId;
                state.LastVehicles = 0;
                state.LastViolations = 0;
            }

            // Totals that went down inside the same session also mean the engine restarted its counters
            if (vehicles < state.LastVehicles || violations < state.LastViolations)
            {
                state.LastVehicles = 0;
                state.LastViolations = 0;
            }

            var newVehicles = Math.Max(0, vehicles - state.LastVehicles);
            var newViolations = Math.Max(0, violations - state.LastViolations);
            state.LastVehicles = vehicles;
            state.LastViolations = violations;

            // A session we only notice after it has run is credited to the hour it started in
            var when = isNewSession && startedAt is { } started ? started.UtcDateTime : DateTime.UtcNow;
            var hour = AddToBucket(key, when, newVehicles, newViolations);

            if (isNewSession && hour is { } h)
                Console.WriteLine($"TrafficHourlyTracker: tenant {key}, session {results.SessionId}: +{newVehicles} vehicles, +{newViolations} violations at {h:HH}:00 UTC");
        }
    }

    // Adds what every traffic camera counted since the previous sample to its company's hourly buckets.
    // Each camera keeps its own last-seen counters, so cameras never mix, and a camera whose worker
    // restarted (counters began again) is credited from zero instead of losing its growth.
    public static void SampleCameras(CameraMonitor monitor, CameraStore cameras)
    {
        var trafficCameras = cameras.All().Where(c => HasTrafficModule(c.Modules)).ToList();

        lock (Gate)
        {
            // Forget cameras that were removed or no longer have the traffic module
            var ids = new HashSet<string>(trafficCameras.Select(c => c.Id), StringComparer.Ordinal);
            foreach (var gone in CameraLast.Keys.Where(k => !ids.Contains(k)).ToList())
                CameraLast.Remove(gone);

            foreach (var cam in trafficCameras)
            {
                if (!monitor.States.TryGetValue(cam.Id, out var state)) continue;

                var st = state.TrafficStats;   // read once: the worker replaces it every frame
                if (st is null) continue;

                var vehicles = st.Unique;
                var violations = st.LaneEvents + st.SpeedEvents;

                if (!CameraLast.TryGetValue(cam.Id, out var last))
                {
                    last = new CameraSample();
                    CameraLast[cam.Id] = last;
                }

                // Counters began again: a new worker (new CameraState), or a restarted engine (totals went down)
                var restarted = !ReferenceEquals(last.State, state)
                                || vehicles < last.Vehicles
                                || violations < last.Violations;
                if (restarted)
                {
                    last.State = state;
                    last.Vehicles = 0;
                    last.Violations = 0;
                }

                var newVehicles = Math.Max(0, vehicles - last.Vehicles);
                var newViolations = Math.Max(0, violations - last.Violations);
                last.Vehicles = vehicles;
                last.Violations = violations;

                AddToBucket(NormalizeTenant(cam.TenantId), DateTime.UtcNow, newVehicles, newViolations);
            }
        }
    }

    // Last 24 hours for one tenant, oldest first, empty hours included
    public static List<TrafficHourlyCount> GetHourly(string? tenantId = null)
    {
        var key = NormalizeTenant(tenantId);
        var currentHour = FloorHour(DateTime.UtcNow);

        lock (Gate)
        {
            // Reading never creates state for a tenant
            Tenants.TryGetValue(key, out var state);

            return Enumerable.Range(0, 24)
                .Select(i =>
                {
                    var hour = currentHour.AddHours(i - 23);
                    (int Vehicles, int Violations) bucket = default;
                    state?.Buckets.TryGetValue(hour, out bucket);
                    return new TrafficHourlyCount(hour, bucket.Vehicles, bucket.Violations);
                })
                .ToList();
        }
    }

    public static List<TrafficHourlyCount> EmptyHours()
    {
        var currentHour = FloorHour(DateTime.UtcNow);
        return Enumerable.Range(0, 24)
            .Select(i => new TrafficHourlyCount(currentHour.AddHours(i - 23), 0, 0))
            .ToList();
    }

    // Shared by session and camera sampling. The caller must hold Gate.
    // `tenantKey` must already be normalized.
    // Adds the growth to the hour that contains `whenUtc`, drops buckets older than the 24 h window,
    // and returns the hour that was credited (null when there was nothing to add or the hour is too old).
    private static DateTime? AddToBucket(string tenantKey, DateTime whenUtc, int vehicles, int violations)
    {
        if (vehicles <= 0 && violations <= 0) return null;

        var hour = FloorHour(whenUtc);
        var oldestShown = FloorHour(DateTime.UtcNow).AddHours(-23);
        if (hour < oldestShown) return null;

        var state = StateFor(tenantKey);
        state.Buckets.TryGetValue(hour, out var current);
        state.Buckets[hour] = (current.Vehicles + Math.Max(0, vehicles), current.Violations + Math.Max(0, violations));

        foreach (var old in state.Buckets.Keys.Where(k => k < oldestShown.AddHours(-1)).ToList())
            state.Buckets.Remove(old);

        return hour;
    }

    // The caller must hold Gate; `tenantKey` must already be normalized
    private static TenantState StateFor(string tenantKey)
    {
        if (!Tenants.TryGetValue(tenantKey, out var state))
        {
            state = new TenantState();
            Tenants[tenantKey] = state;
        }
        return state;
    }

    private static DateTime FloorHour(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
}
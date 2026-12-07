using AIManagement.Api.services;
using Microsoft.Extensions.DependencyInjection;

namespace AIManagement.Api.Services;

public sealed record TrafficHourlyCount(DateTime Hour, int Vehicles, int Violations);

// The traffic engine only keeps running totals for the current session, with no per-hour history.
// This class samples those totals and adds the growth to the current hour, so the dashboard can
// draw "detections per hour" for the last 24 hours (kept in memory).
//
// All the data is STATIC, so it does not matter how many instances DI creates or how the class is
// registered: the background sampler and the dashboard controller always share the same buckets.
// Sampling is idempotent (it only adds growth since the last sample), so it is safe for both the
// background timer and the controller to call Sample().
public sealed class TrafficHourlyTracker : BackgroundService
{
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(5);

    private static readonly object Gate = new();
    private static readonly Dictionary<DateTime, (int Vehicles, int Violations)> Buckets = new();
    private static string? _lastSession;
    private static int _lastVehicles;
    private static int _lastViolations;

    private readonly IServiceProvider _services;

    public TrafficHourlyTracker(IServiceProvider services)
    {
        _services = services;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Resolved here (not in the constructor) so a missing traffic service never stops the app
        var traffic = _services.GetService<ITrafficProcessingService>();
        if (traffic is null)
        {
            Console.WriteLine("TrafficHourlyTracker: ITrafficProcessingService is not registered, background sampling is off.");
            return;
        }

        Console.WriteLine("TrafficHourlyTracker: started.");
        using var timer = new PeriodicTimer(SampleEvery);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    Sample(traffic);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"TrafficHourlyTracker: sample failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // application shutting down
        }
    }

    // Adds whatever the traffic engine counted since the previous sample to the hourly buckets
    public static void Sample(ITrafficProcessingService traffic)
    {
        var results = traffic.GetResults();
        var stats = results.Stats;
        if (stats is null || results.SessionId is null) return;

        var vehicles = stats.Unique;
        var violations = stats.LaneEvents + stats.SpeedEvents;
        var startedAt = traffic.GetStatus().StartedAt;

        lock (Gate)
        {
            // A new analysis session counts from zero again
            var isNewSession = results.SessionId != _lastSession;
            if (isNewSession)
            {
                _lastSession = results.SessionId;
                _lastVehicles = 0;
                _lastViolations = 0;
            }

            var newVehicles = Math.Max(0, vehicles - _lastVehicles);
            var newViolations = Math.Max(0, violations - _lastViolations);
            _lastVehicles = vehicles;
            _lastViolations = violations;

            if (newVehicles == 0 && newViolations == 0) return;

            // A session we only notice after it has run is credited to the hour it started in
            var when = isNewSession && startedAt is { } started ? started.UtcDateTime : DateTime.UtcNow;
            var hour = FloorHour(when);
            var oldestShown = FloorHour(DateTime.UtcNow).AddHours(-23);
            if (hour < oldestShown) return;

            Buckets.TryGetValue(hour, out var current);
            Buckets[hour] = (current.Vehicles + newVehicles, current.Violations + newViolations);

            if (isNewSession)
                Console.WriteLine($"TrafficHourlyTracker: session {results.SessionId}: +{newVehicles} vehicles, +{newViolations} violations at {hour:HH}:00 UTC");

            foreach (var old in Buckets.Keys.Where(k => k < oldestShown.AddHours(-1)).ToList())
                Buckets.Remove(old);
        }
    }

    // Last 24 hours, oldest first, empty hours included
    public static List<TrafficHourlyCount> GetHourly()
    {
        var currentHour = FloorHour(DateTime.UtcNow);

        lock (Gate)
        {
            return Enumerable.Range(0, 24)
                .Select(i =>
                {
                    var hour = currentHour.AddHours(i - 23);
                    Buckets.TryGetValue(hour, out var bucket);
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

    private static DateTime FloorHour(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
}
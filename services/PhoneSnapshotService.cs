using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AIManagement.Api.Services;

public sealed record SavedSnapshot(string FileName, string Url, DateTime CapturedAt);

public sealed record PhoneHourlyCount(DateTime Hour, int Count);

public sealed record PhoneSummary(
    int Detections24h,
    DateTime? LatestAt,
    List<PhoneHourlyCount> Hourly,
    List<SavedSnapshot> Recent);

public sealed class PhoneSnapshotService
{
    // Must match the folder and URL prefix your face module already uses
    private const string FolderName = "Snapshots";
    // Served by DashboardController (no static-file mapping needed)
    private const string UrlPrefix = "/api/dashboard/phone-snapshots";
    private const string FilePrefix = "phone_";
    private const string TimestampFormat = "yyyyMMdd_HHmmss_fff";

    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(5);

    // Only files this service created can be served (blocks path tricks like ../)
    private static readonly Regex FileNamePattern =
        new(@"^phone_\d{8}_\d{6}_\d{3}\.jpg$", RegexOptions.Compiled);

    private readonly string _folder;
    private readonly ConcurrentDictionary<string, DateTime> _lastSaved = new();

    public PhoneSnapshotService(IWebHostEnvironment environment)
    {
        _folder = Path.Combine(environment.ContentRootPath, FolderName);
        Directory.CreateDirectory(_folder);
    }

    // Saves a JPEG. When a cooldownKey is given (e.g. the stream URL), saves at most
    // once per cooldown and returns null if it was skipped.
    public async Task<SavedSnapshot?> SaveAsync(
        byte[] jpeg,
        string? cooldownKey,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        if (cooldownKey != null)
        {
            if (_lastSaved.TryGetValue(cooldownKey, out var last) && now - last < Cooldown)
                return null;

            _lastSaved[cooldownKey] = now;
        }

        var fileName = $"{FilePrefix}{now.ToString(TimestampFormat, CultureInfo.InvariantCulture)}.jpg";
        await File.WriteAllBytesAsync(Path.Combine(_folder, fileName), jpeg, cancellationToken);

        return new SavedSnapshot(fileName, $"{baseUrl}{UrlPrefix}/{fileName}", now);
    }

    // Full path of a saved snapshot, or null if the name is invalid or the file is gone.
    public string? Resolve(string fileName)
    {
        if (!FileNamePattern.IsMatch(fileName)) return null;

        var full = Path.Combine(_folder, fileName);
        return File.Exists(full) ? full : null;
    }

    // Dashboard summary for the last 24 hours.
    // Phone detections are not stored in the database, so this reads the saved
    // snapshot files: the capture time is part of every file name.
    public PhoneSummary GetSummary(string baseUrl, int recentCount = 8)
    {
        var now = DateTime.UtcNow;
        var since = now.AddHours(-24);
        var snapshots = new List<SavedSnapshot>();

        foreach (var path in Directory.EnumerateFiles(_folder, $"{FilePrefix}*.jpg"))
        {
            var fileName = Path.GetFileName(path);
            var stamp = Path.GetFileNameWithoutExtension(fileName)[FilePrefix.Length..];

            if (!DateTime.TryParseExact(
                    stamp,
                    TimestampFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var capturedAt))
                continue;

            if (capturedAt < since) continue;

            snapshots.Add(new SavedSnapshot(fileName, $"{baseUrl}{UrlPrefix}/{fileName}", capturedAt));
        }

        snapshots.Sort((a, b) => b.CapturedAt.CompareTo(a.CapturedAt));

        var currentHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);

        var hourly = Enumerable.Range(0, 24)
            .Select(i =>
            {
                var hour = currentHour.AddHours(i - 23);
                var end = hour.AddHours(1);
                var count = snapshots.Count(s => s.CapturedAt >= hour && s.CapturedAt < end);
                return new PhoneHourlyCount(hour, count);
            })
            .ToList();

        return new PhoneSummary(
            snapshots.Count,
            snapshots.Count > 0 ? snapshots[0].CapturedAt : null,
            hourly,
            snapshots.Take(recentCount).ToList());
    }
}
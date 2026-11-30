using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace AIManagement.Api.services;

// NOTE: identity.py was in your zip too, so it is ported here. The exact shapes of the
// dicts the caller passes in were not visible, so these types are my best reading of
// how identity.py uses them. Adjust names to match your pipeline if needed.

/// <summary>One "best observation" for a track: its OCR read, quality score, and (optionally) the crop.</summary>
public sealed class BestObservation
{
    public PlateRead Read { get; init; } = new("", 0, null, 0);
    public double Score { get; init; }
    public Mat? Crop { get; init; }
}

/// <summary>Per-track decision so far (Python: state[tid] = {"plate":..., "status":...}).</summary>
public sealed class PlateTrackState
{
    public string? Plate { get; init; }
    public string? Status { get; init; }
}

/// <summary>First / last timestamp (seconds) a track was seen.</summary>
public readonly record struct SeenSpan(double First, double Last);

public sealed class VehicleGroup
{
    public IReadOnlyList<int> Tracks { get; init; } = Array.Empty<int>();
    public string Status { get; init; } = PlateStatus.Unreadable;
    public string? Plate { get; init; }
    public BestObservation Top { get; init; } = new();
    public IReadOnlyList<PlateRead> Reads { get; init; } = Array.Empty<PlateRead>();
    public double FirstTs { get; init; }
    public double LastTs { get; init; }
}

/// <summary>C# port of identity.py.</summary>
public static class TrackGrouper
{
    /// <summary>Hamming distance between equal-length plate strings; 99 if unusable.</summary>
    public static int Dist(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length) return 99;
        int d = 0;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) d++;
        return d;
    }

    /// <summary>Seconds between two tracks' lifetimes. Zero if they overlap.</summary>
    public static double Gap(SeenSpan a, SeenSpan b) =>
        Math.Max(0.0, Math.Max(a.First, b.First) - Math.Min(a.Last, b.Last));

    private static bool CanMerge(int a, int b,
        IReadOnlyDictionary<int, PlateTrackState> state,
        IReadOnlyDictionary<int, SeenSpan> seen,
        double windowS, int maxDist)
    {
        state.TryGetValue(a, out var sa);
        state.TryGetValue(b, out var sb);
        string? pa = sa?.Plate, pb = sb?.Plate;

        if (string.IsNullOrEmpty(pa) || string.IsNullOrEmpty(pb)) return false;

        int distance = Dist(pa, pb);
        if (distance > maxDist) return false;

        // Never merge two different CONFIRMED plates.
        if (distance > 0 && sa!.Status == PlateStatus.Confirmed && sb!.Status == PlateStatus.Confirmed)
            return false;

        if (Gap(seen[a], seen[b]) > windowS) return false;
        return true;
    }

    public static List<VehicleGroup> GroupTracks(
        IReadOnlyDictionary<int, List<BestObservation>> best,
        IReadOnlyDictionary<int, PlateTrackState> state,
        IReadOnlyDictionary<int, SeenSpan> seen,
        PlateReader reader,
        double windowS = 6.0,
        int maxDist = 1,
        IReadOnlyDictionary<int, List<PlateRead>>? allReads = null)
    {
        // Only tracks with a usable plate candidate participate.
        var ids = best.Keys
            .Where(tid => state.TryGetValue(tid, out var s) && !string.IsNullOrEmpty(s.Plate))
            .ToList();
        var idSet = new HashSet<int>(ids);

        // Every track starts as its own group.
        var groups = ids.Select(t => new HashSet<int> { t }).ToList();

        // Conservative complete-link merging: merge two groups only if EVERY cross-pair is compatible.
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < groups.Count && !changed; i++)
            {
                for (int j = i + 1; j < groups.Count; j++)
                {
                    var ga = groups[i]; var gb = groups[j];
                    bool compatible = ga.All(a => gb.All(b => CanMerge(a, b, state, seen, windowS, maxDist)));
                    if (compatible)
                    {
                        ga.UnionWith(gb);
                        groups.RemoveAt(j);
                        changed = true;
                        break;
                    }
                }
            }
        }

        var output = new List<VehicleGroup>();

        foreach (var set in groups)
        {
            var members = set.OrderBy(x => x).ToList();

            List<PlateRead> reads = allReads is not null
                ? members.SelectMany(t => allReads.TryGetValue(t, out var l) ? l : new List<PlateRead>()).ToList()
                : members.SelectMany(t => best[t].Select(b => b.Read)).ToList();

            var (status, plate) = reader.Decide(reads);

            output.Add(new VehicleGroup
            {
                Tracks = members,
                Status = status,
                Plate = plate,
                Top = MaxByScore(members.SelectMany(t => best[t])),
                Reads = reads,
                FirstTs = members.Min(t => seen[t].First),
                LastTs = members.Max(t => seen[t].Last),
            });
        }

        // Tracks with no usable plate candidate: always UNREADABLE.
        foreach (var tid in best.Keys)
        {
            if (idSet.Contains(tid)) continue;
            List<PlateRead> reads = allReads is not null
                ? (allReads.TryGetValue(tid, out var l) ? l : new List<PlateRead>())
                : best[tid].Select(b => b.Read).ToList();

            output.Add(new VehicleGroup
            {
                Tracks = new[] { tid },
                Status = PlateStatus.Unreadable,
                Plate = null,
                Top = MaxByScore(best[tid]),
                Reads = reads,
                FirstTs = seen[tid].First,
                LastTs = seen[tid].Last,
            });
        }
        return output;
    }

    // Python max(): first element wins ties; throws on empty (same as ValueError).
    private static BestObservation MaxByScore(IEnumerable<BestObservation> items)
    {
        BestObservation? top = null;
        foreach (var b in items) if (top is null || b.Score > top.Score) top = b;
        return top ?? throw new InvalidOperationException("Track has no observations.");
    }
}

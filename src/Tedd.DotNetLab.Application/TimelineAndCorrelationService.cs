using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record TimelineBucket(
    double StartMilliseconds,
    double EndMilliseconds,
    int GcCyclesStarted,
    double SuspensionMilliseconds,
    double MaxSuspensionMilliseconds,
    long AllocationSampledBytes,
    long AllocationTicks,
    int ContentionCount,
    double ContentionMilliseconds,
    int WaitCount,
    double WaitMilliseconds,
    int CustomMarkerCount,
    double? MaxMarkerDurationMilliseconds);

public record MarkerCorrelationRow(
    string ProviderName,
    string EventName,
    int ThreadId,
    double TimeMilliseconds,
    double? MarkerDurationMilliseconds,
    double WindowStartMilliseconds,
    double WindowEndMilliseconds,
    double OverlappingSuspensionMilliseconds,
    int OverlappingGcCycles,
    long OverlappingAllocationBytes,
    IReadOnlyList<string> TopAllocationTypes,
    int OverlappingContentions,
    double OverlappingContentionMilliseconds,
    int OverlappingWaits,
    double OverlappingWaitMilliseconds,
    IReadOnlyDictionary<string, string>? Fields);

public sealed partial class LabService
{
    public async Task<object> QueryTimelineAsync(string analysisId, double bucketMilliseconds = 100.0,
        double? startMilliseconds = null, double? endMilliseconds = null, int? threadId = null, int limit = 200)
    {
        if (!double.IsFinite(bucketMilliseconds) || bucketMilliseconds is < 1.0 or > 60_000.0)
            throw new LabException("invalid_request", "Field 'bucket_milliseconds' must be in [1, 60000].");
        if (limit is < 1 or > 1000)
            throw new LabException("resource_limit", "Field 'limit' must be in [1, 1000].");

        var summary = await AnalysisAsync(analysisId);
        double minT = startMilliseconds ?? summary.TraceBounds?.Start ?? 0.0;
        double maxT = endMilliseconds ?? summary.TraceBounds?.End ?? ComputeFallbackEndMs(summary);
        if (!double.IsFinite(minT) || minT < 0) minT = 0;
        if (!double.IsFinite(maxT) || maxT <= minT) maxT = minT + bucketMilliseconds;

        int bucketCount = (int)Math.Ceiling((maxT - minT) / bucketMilliseconds);
        if (bucketCount > 5000)
        {
            bucketMilliseconds = Math.Ceiling((maxT - minT) / 5000.0);
            bucketCount = (int)Math.Ceiling((maxT - minT) / bucketMilliseconds);
        }

        int BucketIndex(double t) => Math.Clamp((int)Math.Floor((t - minT) / bucketMilliseconds), 0, Math.Max(0, bucketCount - 1));

        var gcStarted = new int[bucketCount];
        var suspMs = new double[bucketCount];
        var maxSuspMs = new double[bucketCount];
        var allocBytes = new long[bucketCount];
        var allocTicks = new long[bucketCount];
        var contCount = new int[bucketCount];
        var contMs = new double[bucketCount];
        var waitCount = new int[bucketCount];
        var waitMs = new double[bucketCount];
        var markerCount = new int[bucketCount];
        var maxMarkerDur = new double?[bucketCount];

        foreach (var gc in summary.GcCycles)
        {
            if (gc.StartMilliseconds < minT || gc.StartMilliseconds >= maxT) continue;
            gcStarted[BucketIndex(gc.StartMilliseconds)]++;
        }
        foreach (var s in summary.Suspensions)
        {
            if (s.End < minT || s.Start >= maxT) continue;
            int b = BucketIndex(Math.Max(minT, s.Start));
            double dur = Math.Max(0, s.End - s.Start);
            suspMs[b] += dur;
            if (dur > maxSuspMs[b]) maxSuspMs[b] = dur;
        }
        foreach (var a in summary.Allocations)
        {
            if (a.TimeMilliseconds < minT || a.TimeMilliseconds >= maxT) continue;
            int b = BucketIndex(a.TimeMilliseconds);
            allocBytes[b] += Math.Max(0, a.Amount);
            allocTicks[b]++;
        }
        if (summary.Contentions is not null)
        {
            foreach (var c in summary.Contentions)
            {
                if (threadId.HasValue && c.ThreadId != threadId.Value) continue;
                if (c.StartMilliseconds < minT || c.StartMilliseconds >= maxT) continue;
                int b = BucketIndex(c.StartMilliseconds);
                contCount[b]++;
                contMs[b] += c.DurationMilliseconds;
            }
        }
        if (summary.Waits is not null)
        {
            foreach (var w in summary.Waits)
            {
                if (threadId.HasValue && w.ThreadId != threadId.Value) continue;
                if (w.StartMilliseconds < minT || w.StartMilliseconds >= maxT) continue;
                int b = BucketIndex(w.StartMilliseconds);
                waitCount[b]++;
                waitMs[b] += w.DurationMilliseconds;
            }
        }
        if (summary.CustomMarkers is not null)
        {
            foreach (var m in summary.CustomMarkers)
            {
                if (threadId.HasValue && m.ThreadId != threadId.Value) continue;
                if (m.TimeMilliseconds < minT || m.TimeMilliseconds >= maxT) continue;
                int b = BucketIndex(m.TimeMilliseconds);
                markerCount[b]++;
                if (m.DurationMilliseconds is double d && (maxMarkerDur[b] is null || d > maxMarkerDur[b]!.Value))
                    maxMarkerDur[b] = d;
            }
        }

        var buckets = new List<TimelineBucket>(Math.Min(bucketCount, limit));
        for (int i = 0; i < bucketCount; i++)
        {
            // Keep non-empty buckets so timeline output stays compact and signal-dense.
            if (gcStarted[i] == 0 && suspMs[i] == 0 && allocBytes[i] == 0 && contCount[i] == 0 && waitCount[i] == 0 && markerCount[i] == 0)
                continue;
            buckets.Add(new TimelineBucket(
                Math.Round(minT + i * bucketMilliseconds, 2),
                Math.Round(minT + (i + 1) * bucketMilliseconds, 2),
                gcStarted[i], Math.Round(suspMs[i], 3), Math.Round(maxSuspMs[i], 3),
                allocBytes[i], allocTicks[i], contCount[i], Math.Round(contMs[i], 3),
                waitCount[i], Math.Round(waitMs[i], 3), markerCount[i],
                maxMarkerDur[i] is double md ? Math.Round(md, 3) : null));
        }

        var limited = buckets.Take(limit).ToArray();
        return new
        {
            analysis_id = summary.Id,
            capture_id = summary.CaptureId,
            start_milliseconds = Math.Round(minT, 2),
            end_milliseconds = Math.Round(maxT, 2),
            bucket_milliseconds = bucketMilliseconds,
            thread_id = threadId,
            active_buckets = buckets.Count,
            truncated = buckets.Count > limited.Length,
            wait_summary = summary.WaitSummary,
            contention_summary = summary.ContentionSummary,
            buckets = limited
        };
    }

    public async Task<object> QueryMarkerCorrelationAsync(string analysisId, string? providerFilter = null, string? eventFilter = null,
        double? minimumDurationMilliseconds = null, double paddingMilliseconds = 2.0, int limit = 50)
    {
        if (!double.IsFinite(paddingMilliseconds) || paddingMilliseconds is < 0 or > 5000)
            throw new LabException("invalid_request", "Field 'padding_milliseconds' must be in [0, 5000].");
        if (limit is < 1 or > 200)
            throw new LabException("resource_limit", "Field 'limit' must be in [1, 200].");

        var summary = await AnalysisAsync(analysisId);
        var markers = (summary.CustomMarkers ?? [])
            .Where(m =>
                (string.IsNullOrWhiteSpace(providerFilter) || m.ProviderName.Contains(providerFilter, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(eventFilter) || m.EventName.Contains(eventFilter, StringComparison.OrdinalIgnoreCase)) &&
                (!minimumDurationMilliseconds.HasValue || (m.DurationMilliseconds is double d && d >= minimumDurationMilliseconds.Value)))
            .OrderByDescending(m => m.DurationMilliseconds ?? 0.0)
            .ThenBy(m => m.TimeMilliseconds)
            .Take(limit)
            .ToArray();

        var rows = new List<MarkerCorrelationRow>(markers.Length);
        foreach (var m in markers)
        {
            double winStart = Math.Max(0, m.TimeMilliseconds - (m.DurationMilliseconds ?? 0) - paddingMilliseconds);
            double winEnd = m.TimeMilliseconds + paddingMilliseconds;
            // Also support start-anchored markers (if duration wasn't before timestamp, cover both sides conservatively).
            if (m.DurationMilliseconds is > 0 && winStart == 0)
                winEnd = m.TimeMilliseconds + m.DurationMilliseconds.Value + paddingMilliseconds;

            double suspTotal = 0;
            foreach (var s in summary.Suspensions)
            {
                double overlap = Math.Min(s.End, winEnd) - Math.Max(s.Start, winStart);
                if (overlap > 0) suspTotal += overlap;
            }
            int gcCount = summary.GcCycles.Count(g => g.StartMilliseconds <= winEnd && (g.EndMilliseconds ?? g.StartMilliseconds) >= winStart);

            var allocs = summary.Allocations.Where(a => a.TimeMilliseconds >= winStart && a.TimeMilliseconds <= winEnd).ToArray();
            long allocSum = allocs.Sum(a => Math.Max(0, a.Amount));
            var topTypes = allocs.GroupBy(a => a.TypeName, StringComparer.Ordinal)
                .OrderByDescending(g => g.Sum(x => Math.Max(0, x.Amount)))
                .Take(5)
                .Select(g => $"{g.Key} ({g.Sum(x => Math.Max(0, x.Amount))} B)")
                .ToArray();

            var conts = (summary.Contentions ?? []).Where(c => c.StartMilliseconds <= winEnd && (c.StartMilliseconds + c.DurationMilliseconds) >= winStart).ToArray();
            var waits = (summary.Waits ?? []).Where(w => w.StartMilliseconds <= winEnd && (w.StartMilliseconds + w.DurationMilliseconds) >= winStart).ToArray();

            rows.Add(new MarkerCorrelationRow(
                m.ProviderName, m.EventName, m.ThreadId, Math.Round(m.TimeMilliseconds, 3),
                m.DurationMilliseconds is double md ? Math.Round(md, 3) : null,
                Math.Round(winStart, 3), Math.Round(winEnd, 3),
                Math.Round(suspTotal, 3), gcCount, allocSum, topTypes,
                conts.Length, Math.Round(conts.Sum(c => c.DurationMilliseconds), 3),
                waits.Length, Math.Round(waits.Sum(w => w.DurationMilliseconds), 3),
                m.Fields));
        }

        return new
        {
            analysis_id = summary.Id,
            capture_id = summary.CaptureId,
            total_custom_markers = summary.CustomMarkers?.Count ?? 0,
            matched_markers = rows.Count,
            rows
        };
    }

    private static double ComputeFallbackEndMs(TraceSummary summary)
    {
        double max = 0;
        if (summary.Allocations.Count > 0) max = Math.Max(max, summary.Allocations.Max(a => a.TimeMilliseconds));
        if (summary.Suspensions.Count > 0) max = Math.Max(max, summary.Suspensions.Max(s => s.End));
        if (summary.Contentions is { Count: > 0 }) max = Math.Max(max, summary.Contentions.Max(c => c.StartMilliseconds + c.DurationMilliseconds));
        if (summary.Waits is { Count: > 0 }) max = Math.Max(max, summary.Waits.Max(w => w.StartMilliseconds + w.DurationMilliseconds));
        if (summary.CustomMarkers is { Count: > 0 }) max = Math.Max(max, summary.CustomMarkers.Max(m => m.TimeMilliseconds));
        return max > 0 ? max : 1000.0;
    }
}

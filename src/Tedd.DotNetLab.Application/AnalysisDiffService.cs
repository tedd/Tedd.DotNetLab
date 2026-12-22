using System.Text.Json.Serialization;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record MetricDeltaRow(
    string Metric,
    string Unit,
    double BaselineValue,
    double CandidateValue,
    double Delta,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DeltaPercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BaselineRatePerSecond = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CandidateRatePerSecond = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RateDeltaPercent = null);

public record RankedDiffItem(
    string Key,
    string Direction, // "improved" | "regressed" | "unchanged" | "vanished" | "new"
    double BaselineValue,
    double CandidateValue,
    double Delta,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DeltaPercent,
    string Unit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

public record AnalysisDiffResult(
    string Id,
    string BaselineId,
    string CandidateId,
    string Kind, // "trace_analysis" | "stack_analysis" | "capture_pair"
    bool NormalizedByDuration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BaselineDurationSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CandidateDurationSeconds,
    IReadOnlyList<MetricDeltaRow> SummaryDeltas,
    IReadOnlyList<RankedDiffItem> TopImprovements,
    IReadOnlyList<RankedDiffItem> TopRegressions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RankedDiffItem>? AllocationImprovements,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RankedDiffItem>? AllocationRegressions,
    DateTimeOffset CreatedAt);

public sealed partial class LabService
{
    public async Task<AnalysisDiffResult> CompareAnalysesAsync(
        string baselineId, string candidateId, string? kind = null,
        bool normalizeByDuration = true, bool excludeIdle = true, bool excludeFramework = false,
        int? threadId = null, string? threadName = null, int top = 25)
    {
        if (string.IsNullOrWhiteSpace(baselineId) || string.IsNullOrWhiteSpace(candidateId))
            throw new LabException("invalid_request", "Provide both 'baseline_id' and 'candidate_id'.");
        if (top is < 1 or > 200)
            throw new LabException("resource_limit", "Field 'top' must be in [1, 200].");

        var baseRec = Catalog.Get(baselineId);
        var candRec = Catalog.Get(candidateId);

        if (baseRec.Kind == "analysis" && candRec.Kind == "analysis")
        {
            var b = await AnalysisAsync(baselineId);
            var c = await AnalysisAsync(candidateId);
            return SaveDiff(BuildTraceDiff(baselineId, candidateId, b, c, normalizeByDuration, top));
        }

        if (baseRec.Kind == "stack_analysis" && candRec.Kind == "stack_analysis")
        {
            var b = await ResolveSlicedStackReportAsync(baselineId, threadId, threadName);
            var c = await ResolveSlicedStackReportAsync(candidateId, threadId, threadName);
            return SaveDiff(BuildStackDiff(baselineId, candidateId, b, c, normalizeByDuration, excludeIdle, excludeFramework, top));
        }

        if (baseRec.Kind == "capture" && candRec.Kind == "capture")
        {
            // Resolve matching analysis and/or stack_analysis for both captures!
            var baseTraceId = FindLatestRecordForCapture("analysis", baselineId);
            var candTraceId = FindLatestRecordForCapture("analysis", candidateId);
            var baseStackId = FindLatestRecordForCapture("stack_analysis", baselineId);
            var candStackId = FindLatestRecordForCapture("stack_analysis", candidateId);

            bool wantStacks = string.Equals(kind, "stack_analysis", StringComparison.OrdinalIgnoreCase) ||
                              (string.IsNullOrEmpty(kind) && baseStackId is not null && candStackId is not null && (baseTraceId is null || candTraceId is null));
            if (wantStacks && baseStackId is not null && candStackId is not null)
            {
                var b = await ResolveSlicedStackReportAsync(baseStackId, threadId, threadName);
                var c = await ResolveSlicedStackReportAsync(candStackId, threadId, threadName);
                return SaveDiff(BuildStackDiff(baselineId, candidateId, b, c, normalizeByDuration, excludeIdle, excludeFramework, top) with { Kind = "capture_pair" });
            }
            if (baseTraceId is not null && candTraceId is not null)
            {
                var b = await AnalysisAsync(baseTraceId);
                var c = await AnalysisAsync(candTraceId);
                var traceDiff = BuildTraceDiff(baselineId, candidateId, b, c, normalizeByDuration, top);
                if (baseStackId is not null && candStackId is not null)
                {
                    var bs = await ResolveSlicedStackReportAsync(baseStackId, threadId, threadName);
                    var cs = await ResolveSlicedStackReportAsync(candStackId, threadId, threadName);
                    var stackDiff = BuildStackDiff(baselineId, candidateId, bs, cs, normalizeByDuration, excludeIdle, excludeFramework, top);
                    return SaveDiff(traceDiff with
                    {
                        Kind = "capture_pair",
                        SummaryDeltas = traceDiff.SummaryDeltas.Concat(stackDiff.SummaryDeltas).ToArray(),
                        TopImprovements = stackDiff.TopImprovements.Count > 0 ? stackDiff.TopImprovements : traceDiff.TopImprovements,
                        TopRegressions = stackDiff.TopRegressions.Count > 0 ? stackDiff.TopRegressions : traceDiff.TopRegressions,
                        AllocationImprovements = traceDiff.AllocationImprovements ?? stackDiff.AllocationImprovements,
                        AllocationRegressions = traceDiff.AllocationRegressions ?? stackDiff.AllocationRegressions
                    });
                }
                return SaveDiff(traceDiff with { Kind = "capture_pair" });
            }
            throw new LabException("not_collected", "Both captures must have completed trace or stack analyses before comparing.");
        }

        throw new LabException("not_comparable", $"Cannot compare record kind '{baseRec.Kind}' with '{candRec.Kind}'. Pass two 'analysis', two 'stack_analysis', or two 'capture' IDs.");
    }

    private AnalysisDiffResult SaveDiff(AnalysisDiffResult diff)
    {
        Catalog.Put(diff.Id, "analysis_diff", diff);
        return diff;
    }

    private string? FindLatestRecordForCapture(string kind, string captureId)
    {
        var page = Catalog.List(kind, limit: 200, sort: "recent");
        foreach (var row in page.Rows)
        {
            if (row.Json.Contains($"\"capture_id\":\"{captureId}\"", StringComparison.Ordinal))
                return row.Id;
        }
        return null;
    }

    private static double? TraceDurationSeconds(TraceSummary s)
    {
        if (s.TraceBounds is { } b && b.End > b.Start)
            return (b.End - b.Start) / 1000.0;
        return null;
    }

    private AnalysisDiffResult BuildTraceDiff(string baselineId, string candidateId, TraceSummary b, TraceSummary c, bool normalize, int top)
    {
        double? bDur = TraceDurationSeconds(b);
        double? cDur = TraceDurationSeconds(c);
        bool useRate = normalize && bDur is > 0.05 && cDur is > 0.05;

        var summaryDeltas = new List<MetricDeltaRow>();
        void AddMetric(string name, string unit, double bv, double cv)
        {
            double delta = cv - bv;
            double? pct = bv > 0 ? Math.Round(delta * 100.0 / bv, 2) : (cv > 0 ? null : 0.0);
            double? bRate = useRate ? Math.Round(bv / bDur!.Value, 3) : null;
            double? cRate = useRate ? Math.Round(cv / cDur!.Value, 3) : null;
            double? ratePct = bRate is > 0 && cRate.HasValue ? Math.Round((cRate.Value - bRate.Value) * 100.0 / bRate.Value, 2) : null;
            summaryDeltas.Add(new MetricDeltaRow(name, unit, Math.Round(bv, 3), Math.Round(cv, 3), Math.Round(delta, 3), pct, bRate, cRate, ratePct));
        }

        long bAllocTotal = b.Allocations.Sum(a => Math.Max(0, a.Amount));
        long cAllocTotal = c.Allocations.Sum(a => Math.Max(0, a.Amount));
        if (bAllocTotal > 0 || cAllocTotal > 0) AddMetric("allocation.sampled_bytes", "bytes", bAllocTotal, cAllocTotal);
        if (b.GcCycles.Count > 0 || c.GcCycles.Count > 0) AddMetric("gc.cycle_count", "count", b.GcCycles.Count, c.GcCycles.Count);

        double bSuspTotal = b.Suspensions.Sum(s => Math.Max(0, s.End - s.Start));
        double cSuspTotal = c.Suspensions.Sum(s => Math.Max(0, s.End - s.Start));
        double bSuspMax = b.Suspensions.Count > 0 ? b.Suspensions.Max(s => Math.Max(0, s.End - s.Start)) : 0;
        double cSuspMax = c.Suspensions.Count > 0 ? c.Suspensions.Max(s => Math.Max(0, s.End - s.Start)) : 0;
        if (bSuspTotal > 0 || cSuspTotal > 0)
        {
            AddMetric("gc.suspension_total_ms", "ms", bSuspTotal, cSuspTotal);
            AddMetric("gc.suspension_max_ms", "ms", bSuspMax, cSuspMax);
        }

        if (b.ContentionSummary is not null || c.ContentionSummary is not null)
        {
            AddMetric("contention.count", "count", b.ContentionSummary?.TotalCount ?? 0, c.ContentionSummary?.TotalCount ?? 0);
            AddMetric("contention.duration_ms", "ms", b.ContentionSummary?.TotalDurationMilliseconds ?? 0, c.ContentionSummary?.TotalDurationMilliseconds ?? 0);
            AddMetric("contention.max_duration_ms", "ms", b.ContentionSummary?.MaxDurationMilliseconds ?? 0, c.ContentionSummary?.MaxDurationMilliseconds ?? 0);
        }
        if (b.WaitSummary is not null || c.WaitSummary is not null)
        {
            AddMetric("wait.count", "count", b.WaitSummary?.TotalCount ?? 0, c.WaitSummary?.TotalCount ?? 0);
            AddMetric("wait.duration_ms", "ms", b.WaitSummary?.TotalDurationMilliseconds ?? 0, c.WaitSummary?.TotalDurationMilliseconds ?? 0);
        }
        if (b.JitSummary is not null || c.JitSummary is not null)
        {
            AddMetric("jit.methods_compiled", "count", b.JitSummary?.MethodsCompiledCount ?? 0, c.JitSummary?.MethodsCompiledCount ?? 0);
            AddMetric("jit.inline_failures", "count", b.JitSummary?.InliningFailedCount ?? 0, c.JitSummary?.InliningFailedCount ?? 0);
        }

        // Rank allocation type diffs (bytes/s if normalized else bytes)
        var bTypes = b.Allocations.GroupBy(a => a.TypeName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(x => (double)Math.Max(0, x.Amount)), StringComparer.Ordinal);
        var cTypes = c.Allocations.GroupBy(a => a.TypeName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(x => (double)Math.Max(0, x.Amount)), StringComparer.Ordinal);
        var (allocImp, allocReg) = RankKeyedDiffs(bTypes, cTypes, useRate ? bDur!.Value : 1.0, useRate ? cDur!.Value : 1.0, useRate ? "bytes/s" : "bytes", top);

        return new AnalysisDiffResult(
            Wire.Id("analysis-diff"), baselineId, candidateId, "trace_analysis", useRate,
            bDur is double bd ? Math.Round(bd, 3) : null, cDur is double cd ? Math.Round(cd, 3) : null,
            summaryDeltas, allocImp, allocReg, allocImp, allocReg, DateTimeOffset.UtcNow);
    }

    private AnalysisDiffResult BuildStackDiff(string baselineId, string candidateId, StackAnalysisReport b, StackAnalysisReport c,
        bool normalize, bool excludeIdle, bool excludeFramework, int top)
    {
        double? bDur = TryResolveCaptureDurationSeconds(b.CaptureId);
        double? cDur = TryResolveCaptureDurationSeconds(c.CaptureId);
        bool useRate = normalize && bDur is > 0.05 && cDur is > 0.05;

        var summaryDeltas = new List<MetricDeltaRow>
        {
            new("stacks.observed_samples", "samples", b.Evidence.ObservedSamples, c.Evidence.ObservedSamples,
                c.Evidence.ObservedSamples - b.Evidence.ObservedSamples,
                b.Evidence.ObservedSamples > 0 ? Math.Round((c.Evidence.ObservedSamples - b.Evidence.ObservedSamples) * 100.0 / b.Evidence.ObservedSamples, 2) : null)
        };

        // Filter & aggregate CPU/sample methods by Name (since frame IDs hash artifact Hash!)
        Dictionary<string, double> ExtractMethods(StackAnalysisReport r)
        {
            long active = excludeIdle
                ? Math.Max(1, r.Evidence.ObservedSamples - r.Evidence.Methods.Where(m => StackFrameClassifier.IsIdleFrame(m.Frame)).Sum(m => m.SelfCount))
                : Math.Max(1, r.Evidence.ObservedSamples);
            var map = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var m in r.Evidence.Methods)
            {
                if (excludeIdle && StackFrameClassifier.IsIdleFrame(m.Frame)) continue;
                if (excludeFramework && StackFrameClassifier.IsFrameworkFrame(m.Frame)) continue;
                string key = m.Frame.Name ?? $"unresolved!0x{m.Frame.Address:x}";
                double val = useRate ? m.SelfCount : (double)m.SelfCount * 100.0 / active; // % of active samples if not rate-normalized
                map[key] = map.GetValueOrDefault(key) + val;
            }
            return map;
        }

        var bMap = ExtractMethods(b);
        var cMap = ExtractMethods(c);
        var (cpuImp, cpuReg) = RankKeyedDiffs(bMap, cMap, useRate ? bDur!.Value : 1.0, useRate ? cDur!.Value : 1.0, useRate ? "samples/s" : "self_percent", top);

        IReadOnlyList<RankedDiffItem>? allocImp = null;
        IReadOnlyList<RankedDiffItem>? allocReg = null;
        if (b.AllocationEvidence is not null || c.AllocationEvidence is not null)
        {
            long bBytes = b.AllocationEvidence?.TotalSampledBytes ?? 0;
            long cBytes = c.AllocationEvidence?.TotalSampledBytes ?? 0;
            summaryDeltas.Add(new MetricDeltaRow("allocation_stacks.sampled_bytes", "bytes", bBytes, cBytes, cBytes - bBytes,
                bBytes > 0 ? Math.Round((cBytes - bBytes) * 100.0 / bBytes, 2) : null,
                useRate ? Math.Round(bBytes / bDur!.Value, 2) : null,
                useRate ? Math.Round(cBytes / cDur!.Value, 2) : null));

            var bAllocMap = (b.AllocationEvidence?.Types ?? []).ToDictionary(t => t.TypeName, t => (double)t.SampledBytes, StringComparer.Ordinal);
            var cAllocMap = (c.AllocationEvidence?.Types ?? []).ToDictionary(t => t.TypeName, t => (double)t.SampledBytes, StringComparer.Ordinal);
            (allocImp, allocReg) = RankKeyedDiffs(bAllocMap, cAllocMap, useRate ? bDur!.Value : 1.0, useRate ? cDur!.Value : 1.0, useRate ? "bytes/s" : "bytes", top);
        }

        return new AnalysisDiffResult(
            Wire.Id("analysis-diff"), baselineId, candidateId, "stack_analysis", useRate,
            bDur is double bd ? Math.Round(bd, 3) : null, cDur is double cd ? Math.Round(cd, 3) : null,
            summaryDeltas, cpuImp, cpuReg, allocImp, allocReg, DateTimeOffset.UtcNow);
    }

    private double? TryResolveCaptureDurationSeconds(string captureId)
    {
        try
        {
            string? traceId = FindLatestRecordForCapture("analysis", captureId);
            if (traceId is null) return null;
            var summary = AnalysisAsync(traceId).GetAwaiter().GetResult();
            return TraceDurationSeconds(summary);
        }
        catch { return null; }
    }

    private static (IReadOnlyList<RankedDiffItem> Improvements, IReadOnlyList<RankedDiffItem> Regressions) RankKeyedDiffs(
        Dictionary<string, double> baselineMap, Dictionary<string, double> candidateMap,
        double baselineDivisor, double candidateDivisor, string unit, int top)
    {
        var allKeys = baselineMap.Keys.Union(candidateMap.Keys, StringComparer.Ordinal);
        var improvements = new List<RankedDiffItem>();
        var regressions = new List<RankedDiffItem>();

        foreach (string key in allKeys)
        {
            double bv = baselineMap.GetValueOrDefault(key) / baselineDivisor;
            double cv = candidateMap.GetValueOrDefault(key) / candidateDivisor;
            double delta = cv - bv;
            if (Math.Abs(delta) < 1e-9) continue;
            double? pct = bv > 0 ? Math.Round(delta * 100.0 / bv, 2) : null;
            string dir = bv > 0 && cv == 0 ? "vanished"
                : bv == 0 && cv > 0 ? "new"
                : delta < 0 ? "improved" : "regressed";
            var item = new RankedDiffItem(key, dir, Math.Round(bv, 3), Math.Round(cv, 3), Math.Round(delta, 3), pct, unit);
            if (delta < 0) improvements.Add(item);
            else regressions.Add(item);
        }

        return (
            improvements.OrderBy(i => i.Delta).ThenBy(i => i.Key, StringComparer.Ordinal).Take(top).ToArray(),
            regressions.OrderByDescending(i => i.Delta).ThenBy(i => i.Key, StringComparer.Ordinal).Take(top).ToArray());
    }
}

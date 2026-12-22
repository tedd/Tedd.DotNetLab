using System.Text.Json;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public sealed partial class LabService
{
    private static void ValidateLoadMode(BenchmarkLoadMode expectedLoad, bool allowConcurrent)
    {
        if (!Enum.IsDefined(expectedLoad))
            throw new LabException("invalid_request", "expected_load must be 'quiet' or 'under_load'.");
        if (allowConcurrent && expectedLoad != BenchmarkLoadMode.UnderLoad)
            throw new LabException("invalid_request",
                "allow_concurrent=true requires expected_load='under_load' so quiet measurements remain exclusively serialized.");
    }

    private async Task<ParserMeasurementGate.Lease> AcquireCoordinatedMeasurementAsync(
        string operationId,
        string operationKind,
        BenchmarkLoadMode expectedLoad,
        bool allowConcurrent,
        CancellationToken cancellation)
    {
        if (allowConcurrent)
            return await activityScheduler.EnterConcurrentMeasurementAsync(operationId, operationKind, cancellation);

        using var queueTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        int queueSeconds = Math.Clamp(Limits.MaximumDurationSeconds, 30, 300);
        queueTimeout.CancelAfter(TimeSpan.FromSeconds(queueSeconds));
        try
        {
            return await activityScheduler.EnterMeasurementAsync(operationId, operationKind, expectedLoad, queueTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LabException("measurement_queue_timeout",
                $"Timed out after {queueSeconds}s waiting for the machine-wide measurement lock to become available.",
                "Inspect active runs with lab.discover action='lock_status' and retry once the host lock is free.");
        }
    }

    private HostNoiseCapture? BeginHostNoiseCapture(int? targetProcessId = null)
    {
        if (!collectHostNoise) return null;
        try { return hostNoiseMonitor.Begin(targetProcessId, captureProcessBaseline: true); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    private void RecordHostNoiseInterval(HostNoiseCapture? capture)
    {
        if (capture is null || !collectHostNoise) return;
        try { hostNoiseMonitor.RecordInterval(capture); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    private BenchmarkQualitySummary? FinalizeBenchmarkQuality(
        string operationId,
        string? resultId,
        string operationKind,
        BenchmarkLoadMode expectedLoad,
        ParserMeasurementGate.Lease permit,
        HostNoiseCapture? hostCapture,
        TimingNoiseMetrics timing,
        ExternalProcessTreeAccounting? processTreeOverride = null,
        bool isIndividualLatency = false,
        QuietGateEvidence? quietGate = null)
    {
        try
        {
            bool overlap = permit.Concurrent
                ? activityScheduler.ActiveConcurrentRuns > 1 || MachineMutex.TryProbeHeld(MachineMutex.MeasurementName)
                : activityScheduler.Ledger.DetectedConcurrentOverlapSince(permit.AcquiredUtcTicks, permit.OperationId);

            var coordination = new CoordinationEvidence(
                Mode: permit.Mode,
                MutexName: MachineMutex.MeasurementName,
                QueueWaitMilliseconds: permit.QueueWaitMilliseconds,
                Contended: permit.Contended,
                ConcurrentDotNetLabOverlap: overlap,
                WaitedForHolder: permit.WaitedForHolder);

            HostNoiseResult noiseResult;
            if (!collectHostNoise || hostCapture is null)
            {
                var uncollected = new HostResourceDelta(
                    Availability.NotCollected, 0, Math.Max(1, Environment.ProcessorCount),
                    null, null, null, null, null, null, null, null, null, null, null, null,
                    null, null, null, null, null, null, null, null, null, null, null, null,
                    null, null, null, null, null, null, null, null, false,
                    collectHostNoise ? "host_capture_missing" : "host_noise_collection_disabled");
                noiseResult = new HostNoiseResult(uncollected, [], new MonitorOverheadEvidence(0, 0, 0, 0));
            }
            else
            {
                noiseResult = hostNoiseMonitor.End(
                    hostCapture,
                    expectedLoad,
                    forceProcessAttribution: overlap,
                    processTreeOverride: processTreeOverride);
            }

            var report = BenchmarkQualityEvaluator.Evaluate(
                operationId,
                resultId,
                operationKind,
                expectedLoad,
                noiseResult.Host,
                timing,
                coordination,
                noiseResult.TopExternalProcesses,
                noiseResult.Overhead,
                isIndividualLatency: isIndividualLatency,
                quietGate: quietGate);

            var summary = report.ToSummary();
            Catalog.Put(report.Id, "benchmark_quality", report);
            Catalog.Put(operationId + "-quality-summary", "benchmark_quality_summary", summary);
            if (!string.IsNullOrEmpty(resultId))
                Catalog.Put(resultId + "-quality-link", "benchmark_quality_link", new { report_id = report.Id, operation_id = operationId });
            return summary;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Diagnostics must never break benchmark completion or taint semantics.
            return null;
        }
    }

    public BenchmarkQualityReport GetBenchmarkQuality(string? operationId = null, string? resultId = null, string? reportId = null)
    {
        int provided = (string.IsNullOrWhiteSpace(operationId) ? 0 : 1)
            + (string.IsNullOrWhiteSpace(resultId) ? 0 : 1)
            + (string.IsNullOrWhiteSpace(reportId) ? 0 : 1);
        if (provided != 1)
            throw new LabException("invalid_request", "Provide exactly one of operation_id, result_id, or report_id.");

        if (!string.IsNullOrWhiteSpace(reportId))
            return Record<BenchmarkQualityReport>(reportId, "benchmark_quality");

        if (!string.IsNullOrWhiteSpace(operationId))
        {
            var summary = Record<BenchmarkQualitySummary>(operationId + "-quality-summary", "benchmark_quality_summary");
            return Record<BenchmarkQualityReport>(summary.ReportId, "benchmark_quality");
        }

        string id = resultId!;
        try
        {
            var link = Catalog.Get<JsonElement>(id + "-quality-link");
            if (link.TryGetProperty("report_id", out var rep) && rep.GetString() is { } rid)
                return Record<BenchmarkQualityReport>(rid, "benchmark_quality");
        }
        catch (LabException e) when (e.Code == "record_not_found") { }

        // Resolve via known result record types (including Comparison and ObjectiveVectorIndex).
        var rec = Catalog.Get(id);
        string? resolvedReportId = null;
        if (rec.Kind == "benchmark_quality")
            return Wire.Deserialize<BenchmarkQualityReport>(rec.Json);
        using (var doc = JsonDocument.Parse(rec.Json))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("benchmark_quality", out var bq) && bq.ValueKind == JsonValueKind.Object &&
                bq.TryGetProperty("report_id", out var rid))
                resolvedReportId = rid.GetString();
            else if (root.TryGetProperty("execution_id", out var execId) && execId.GetString() is { } eid)
                return GetBenchmarkQuality(resultId: eid);
            else if (root.TryGetProperty("operation_id", out var opId) && opId.GetString() is { } oid)
                return GetBenchmarkQuality(operationId: oid);
            else if (rec.Kind == "comparison" && root.TryGetProperty("run_ids", out var runIds) &&
                runIds.ValueKind == JsonValueKind.Array && runIds.GetArrayLength() > 0 &&
                runIds[0].GetString() is { } firstRunId)
            {
                var run = Catalog.Get<RunRecord>(firstRunId);
                return GetBenchmarkQuality(resultId: run.ExecutionId);
            }
        }
        if (resolvedReportId is not null)
            return Record<BenchmarkQualityReport>(resolvedReportId, "benchmark_quality");

        throw new LabException("record_not_found", $"No benchmark quality report is linked to '{id}'.");
    }

    public async Task<HostStatusSnapshot> HostStatusAsync(int sampleMilliseconds = 150, CancellationToken cancellation = default)
    {
        if (sampleMilliseconds is < 50 or > 1000)
            throw new LabException("invalid_request", "sample_milliseconds must be within [50, 1000].");
        var capture = hostNoiseMonitor.Begin(targetProcessId: null, captureProcessBaseline: true);
        await Task.Delay(sampleMilliseconds, cancellation);
        var result = hostNoiseMonitor.End(capture, BenchmarkLoadMode.Quiet, forceProcessAttribution: true);
        var lockStatus = ProbeMeasurementLock(0, false);
        return BenchmarkQualityEvaluator.BuildHostStatus(result, sampleMilliseconds, lockStatus, CpuTopology.Current.Summary);
    }
}

using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public enum BenchmarkLoadMode { Quiet, UnderLoad }

public record BenchmarkQualitySummary(
    string ReportId,
    int Score,
    string Rating,
    bool RerunRecommended,
    BenchmarkLoadMode ExpectedLoad,
    string Coordination,
    long QueueWaitMilliseconds,
    string Summary,
    IReadOnlyList<string> TopCauses);

public record NoiseCause(
    string Code,
    string Severity,
    int PenaltyPoints,
    string Measured,
    string? Threshold,
    string Explanation,
    string Recommendation);

public record ExternalProcessLoad(
    string Name,
    int ProcessId,
    double CpuPercentOfHost,
    double BusyCores,
    double CpuMilliseconds,
    double WorkingSetMegabytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PageFaultsDelta = null);

public record HostResourceDelta(
    Availability Availability,
    double WallElapsedMilliseconds,
    int LogicalProcessorCount,
    double? SystemCpuPercent,
    double? SystemKernelCpuPercent,
    double? SystemIoWaitPercent,
    double? SystemStealPercent,
    double? TargetCpuPercent,
    double? TargetBusyCores,
    double? ControllerCpuPercent,
    double? ExternalCpuPercent,
    double? ExternalBusyCores,
    double? PeakExternalCpuPercent,
    double? PeakCoreCpuPercent,
    double? DpcAndInterruptCpuPercent,
    double? ContextSwitchesPerSecond,
    double? InterruptsPerSecond,
    double? MemoryLoadPercent,
    double? AvailableMemoryMegabytes,
    double? CommitLoadPercent,
    long? HardPageFaultsDelta,
    long? TargetPageFaultsDelta,
    double? SystemIoMegabytesPerSecond,
    double? TargetIoMegabytesPerSecond,
    double? PsiCpuStallPercent,
    double? PsiMemoryStallPercent,
    double? PsiIoStallPercent,
    int? CpuMaxMhz,
    int? CpuCurrentMhz,
    int? CpuLimitMhz,
    bool? CpuThrottled,
    bool? OnBattery,
    bool? PowerSaverActive,
    int? ProcessCountDelta,
    int? ThreadCountDelta,
    bool TargetCpuAttributed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UnavailableReason = null);

public record TimingNoiseMetrics(
    int SampleCount,
    double? CoefficientOfVariation,
    double? CpuCycleCoefficientOfVariation,
    double? WallVsCycleCvGap,
    double? ThreadPreemptionRatio,
    int OutlierCount,
    double? OutlierFraction,
    double? DriftRatio,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int ThreadMigrations,
    double? TimerFloorFraction,
    bool? WarmupConverged);

public record CoordinationHolder(
    int ProcessId,
    long ProcessStartUtcTicks,
    string? OperationId,
    string? OperationKind,
    BenchmarkLoadMode ExpectedLoad,
    string Mode,
    DateTimeOffset AcquiredAt);

public record CoordinationEvidence(
    string Mode,
    string MutexName,
    long QueueWaitMilliseconds,
    bool Contended,
    bool ConcurrentDotNetLabOverlap,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoordinationHolder? WaitedForHolder = null);

public record MonitorOverheadEvidence(
    double BeforeMicroseconds,
    double AfterMicroseconds,
    int IntervalSamples,
    double IntervalTotalMicroseconds,
    double InTimedWindowMicroseconds = 0,
    bool ProcessAttributionSampled = false);

public record BenchmarkQualityReport(
    string Id,
    string OperationId,
    string? ResultId,
    string OperationKind,
    DateTimeOffset CreatedAt,
    int Score,
    string Rating,
    bool RerunRecommended,
    BenchmarkLoadMode ExpectedLoad,
    string Summary,
    CoordinationEvidence Coordination,
    IReadOnlyList<NoiseCause> Causes,
    HostResourceDelta Host,
    TimingNoiseMetrics Timing,
    IReadOnlyList<ExternalProcessLoad> TopExternalProcesses,
    MonitorOverheadEvidence MonitorOverhead,
    string Meaning = "Non-invasive outside-window host resource deltas and timing-dispersion diagnostics; raw benchmark measurements are never modified or noise-subtracted.")
{
    public BenchmarkQualitySummary ToSummary() => new(
        Id,
        Score,
        Rating,
        RerunRecommended,
        ExpectedLoad,
        Coordination.Mode,
        Coordination.QueueWaitMilliseconds,
        Summary,
        Causes.Where(c => c.PenaltyPoints > 0 || c.Severity == "info").Take(4).Select(c => c.Code).ToArray());
}

public record HostStatusSnapshot(
    DateTimeOffset SampledAt,
    int SampleMilliseconds,
    bool QuietHostRecommended,
    string HostLoadLevel,
    HostResourceDelta Host,
    IReadOnlyList<ExternalProcessLoad> TopExternalProcesses,
    IReadOnlyList<string> Advisories,
    CoordinationHolder? ActiveMeasurementHolder,
    int ActiveConcurrentRuns,
    bool MeasurementMutexHeld);

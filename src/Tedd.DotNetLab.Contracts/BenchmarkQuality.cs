using System.Globalization;
using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public enum BenchmarkLoadMode { Quiet, UnderLoad }

public enum CpuAffinityMode { None, PhysicalCores, SingleCcdPhysical, SingleCore, ExplicitMask }

public record CpuTopologySummary(
    int LogicalProcessors,
    int PhysicalCores,
    bool SmtEnabled,
    int LlcDomains,
    string RecommendedPhysicalMask,
    string RecommendedSingleCcdMask,
    string RecommendedSingleCoreMask,
    string ProcessAffinityMask);

public record QuietGatePolicy(
    bool Enabled = false,
    double MaxExternalCpuPercent = 15.0,
    double MaxBlockExternalCpuPercent = 20.0,
    int SampleMilliseconds = 200,
    int MaxWaitSeconds = 30,
    int MaxRetriesPerBlock = 2,
    int MaxTotalRetries = 10,
    CpuAffinityMode AffinityMode = CpuAffinityMode.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AffinityMask = null)
{
    public void Validate()
    {
        if (!double.IsFinite(MaxExternalCpuPercent) || MaxExternalCpuPercent is <= 0 or > 100)
            throw new LabException("invalid_plan", "quiet_gate.max_external_cpu_percent must be in (0, 100].");
        if (!double.IsFinite(MaxBlockExternalCpuPercent) || MaxBlockExternalCpuPercent is <= 0 or > 100)
            throw new LabException("invalid_plan", "quiet_gate.max_block_external_cpu_percent must be in (0, 100].");
        if (SampleMilliseconds is < 50 or > 2000)
            throw new LabException("invalid_plan", "quiet_gate.sample_milliseconds must be in [50, 2000].");
        if (MaxWaitSeconds is < 0 or > 300)
            throw new LabException("invalid_plan", "quiet_gate.max_wait_seconds must be in [0, 300].");
        if (MaxRetriesPerBlock is < 0 or > 10)
            throw new LabException("invalid_plan", "quiet_gate.max_retries_per_block must be in [0, 10].");
        if (MaxTotalRetries is < 0 or > 50)
            throw new LabException("invalid_plan", "quiet_gate.max_total_retries must be in [0, 50].");
        if (!Enum.IsDefined(AffinityMode))
            throw new LabException("invalid_plan", "quiet_gate.affinity_mode must be one of: none, physical_cores, single_ccd_physical, single_core, explicit_mask.");
        if (AffinityMode == CpuAffinityMode.ExplicitMask)
        {
            if (!TryParseAffinityMask(AffinityMask, out ulong mask) || mask == 0)
                throw new LabException("invalid_plan", "quiet_gate.affinity_mask must be a non-zero hex (e.g. '0x55550000') or decimal UInt64 mask when affinity_mode='explicit_mask'.");
        }
        else if (AffinityMask is not null && (!TryParseAffinityMask(AffinityMask, out ulong mask) || mask == 0))
        {
            throw new LabException("invalid_plan", "quiet_gate.affinity_mask must be a non-zero hex (e.g. '0x55550000') or decimal UInt64 mask.");
        }
    }

    public static bool TryParseAffinityMask(string? raw, out ulong mask)
    {
        mask = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mask);
        return ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out mask);
    }
}

public record QuietGateContentionEvent(
    int BlockOrdinal,
    int Attempt,
    double? ExternalCpuPercent,
    double? AffinityDomainCpuPercent,
    string Reason);

public record QuietGateEvidence(
    bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppliedAffinityMask,
    int WaitedBlocks,
    long TotalGateWaitMilliseconds,
    int GateTimeouts,
    int RetriedBlocks,
    int TotalRetries,
    IReadOnlyList<QuietGateContentionEvent> ContentionEvents);

public record BenchmarkQualitySummary(
    string ReportId,
    int Score,
    string Rating,
    bool RerunRecommended,
    BenchmarkLoadMode ExpectedLoad,
    string Coordination,
    long QueueWaitMilliseconds,
    string Summary,
    IReadOnlyList<string> TopCauses,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HostQuietnessScore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TimingStabilityScore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SignalToNoiseRatio = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? EffectResolvedAboveNoise = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResolutionNote = null);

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UnavailableReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? GpuBusyPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DiskQueueLength = null);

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
    string Meaning = "Non-invasive outside-window host resource deltas and timing-dispersion diagnostics; raw benchmark measurements are never modified or noise-subtracted.",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HostQuietnessScore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TimingStabilityScore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuietGateEvidence? QuietGate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SignalToNoiseRatio = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? EffectResolvedAboveNoise = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResolutionNote = null)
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
        Causes.Where(c => c.PenaltyPoints > 0 || c.Severity == "info").Take(4).Select(c => c.Code).ToArray(),
        HostQuietnessScore,
        TimingStabilityScore,
        SignalToNoiseRatio,
        EffectResolvedAboveNoise,
        ResolutionNote);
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
    bool MeasurementMutexHeld,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CpuTopologySummary? CpuTopology = null);

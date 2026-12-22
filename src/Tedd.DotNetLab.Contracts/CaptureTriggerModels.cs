using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public enum CaptureTriggerMode { Immediate, Delay, StdoutRegex, EventSourceMarker, Spike }

public record CaptureTriggerPolicy(
    CaptureTriggerMode Mode = CaptureTriggerMode.Immediate,
    int DelayMilliseconds = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StdoutRegex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EventName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? GcPauseThresholdMilliseconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AllocationBytesPerSecondThreshold = null,
    int PostTriggerSeconds = 5,
    int MaximumWaitSeconds = 60)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
            throw new LabException("invalid_request", "trigger.mode must be one of: immediate, delay, stdout_regex, event_source_marker, spike.");
        if (DelayMilliseconds is < 0 or > 300_000)
            throw new LabException("invalid_request", "trigger.delay_milliseconds must be in [0, 300000].");
        if (PostTriggerSeconds is < 1 or > 300)
            throw new LabException("invalid_request", "trigger.post_trigger_seconds must be in [1, 300].");
        if (MaximumWaitSeconds is < 1 or > 300)
            throw new LabException("invalid_request", "trigger.maximum_wait_seconds must be in [1, 300].");
        if (Mode == CaptureTriggerMode.StdoutRegex && string.IsNullOrWhiteSpace(StdoutRegex))
            throw new LabException("invalid_request", "trigger.stdout_regex is required when trigger.mode='stdout_regex'.");
        if (Mode == CaptureTriggerMode.EventSourceMarker && string.IsNullOrWhiteSpace(ProviderName))
            throw new LabException("invalid_request", "trigger.provider_name is required when trigger.mode='event_source_marker'.");
        if (Mode == CaptureTriggerMode.Spike && GcPauseThresholdMilliseconds is null && AllocationBytesPerSecondThreshold is null)
            throw new LabException("invalid_request", "trigger.mode='spike' requires gc_pause_threshold_milliseconds and/or allocation_bytes_per_second_threshold.");
        if (GcPauseThresholdMilliseconds is <= 0 or > 60_000)
            throw new LabException("invalid_request", "trigger.gc_pause_threshold_milliseconds must be in (0, 60000].");
        if (AllocationBytesPerSecondThreshold is <= 0)
            throw new LabException("invalid_request", "trigger.allocation_bytes_per_second_threshold must be positive.");
    }
}

public record LaunchCaptureResult(
    string Id,
    string OperationId,
    string CaptureId,
    CaptureState CaptureState,
    string Coverage,
    bool TriggerFired,
    string TriggerMode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TriggerDetail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TriggerTimeMilliseconds,
    int ProcessId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ProcessExitCode,
    bool ProcessExitedEarly,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArtifactId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StdoutArtifactId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AnalysisId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BenchmarkQualitySummary? BenchmarkQuality,
    DateTimeOffset CreatedAt);

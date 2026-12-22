using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public enum BuildComparisonMode { Screen, Confirmatory }

public record BuildTargetSpec(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BuildId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Directory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExecutablePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryAssembly = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Variant = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CommandArgs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkingDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Environment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputFormat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputRegex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null);

public record ScenarioComparisonRow(
    string ScenarioId,
    EffectClass EffectClass,
    string Quality,
    int IndependentBlocks,
    double BaselineMeanNs,
    double CandidateMeanNs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Ratio,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ChangePercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SpeedupRatio,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DifferenceP,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Interval? DifferenceIntervalRatio,
    bool ZeroOverlap,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CycleComparisonSummary? ThreadCycles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BaselineAllocatedBytesPerOp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CandidateAllocatedBytesPerOp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AllocationDeltaBytesPerOp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ReferenceMeanNs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? BaselineVsReferenceRatio = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CandidateVsReferenceRatio = null,
    IReadOnlyList<string>? ReasonCodes = null);

public record BuildComparisonResult(
    string Id,
    string OperationId,
    BuildComparisonMode Mode,
    string TargetKind,
    string BaselineIdentity,
    string CandidateIdentity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReferenceIdentity,
    int RequestedBlocks,
    int CompletedBlocks,
    int ScenarioCount,
    int ImprovedCount,
    int RegressedCount,
    int EquivalentCount,
    int InconclusiveCount,
    bool PromotionEligible,
    string ArtifactId,
    IReadOnlyList<ScenarioComparisonRow> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BenchmarkQualitySummary? BenchmarkQuality,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuietGateEvidence? QuietGate,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Repository = null);

public record ScreenResult(
    string Id,
    string OperationId,
    string Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScenarioId,
    int CompletedBlocks,
    int OperationsPerRun,
    bool PromotionEligible,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ComparisonResultId,
    IReadOnlyList<ScenarioComparisonRow> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BenchmarkQualitySummary? BenchmarkQuality,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuietGateEvidence? QuietGate,
    string ArtifactId,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Repository = null);

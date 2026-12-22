namespace Tedd.DotNetLab.Contracts;

public record LiveBenchmarkPolicy(int InitialOperations = 1, int? OperationsPerIteration = null,
    int MaximumOperationsPerIteration = 1_000_000, long MaximumTotalOperations = 100_000_000,
    int TargetIterationMilliseconds = 20, int MeasurementIterations = 15,
    int MinimumWarmupIterations = 6, int MaximumWarmupIterations = 40,
    double WarmupTolerance = .05, double MaximumCoefficientOfVariation = .10, double MaximumDrift = .05,
    int OverheadIterations = 9, int MinimumWarmupMilliseconds = 0, bool RequireJitQuiescence = false)
{
    public void Validate()
    {
        if (InitialOperations < 1)
            throw new LabException("invalid_plan", $"policy.initial_operations must be >= 1, got {InitialOperations}.");
        if (MaximumOperationsPerIteration is < 1 or > 100_000_000)
            throw new LabException("invalid_plan", $"policy.maximum_operations_per_iteration must be in [1, 100000000], got {MaximumOperationsPerIteration}.");
        if (InitialOperations > MaximumOperationsPerIteration)
            throw new LabException("invalid_plan", $"policy.initial_operations ({InitialOperations}) must be <= policy.maximum_operations_per_iteration ({MaximumOperationsPerIteration}).");
        if (OperationsPerIteration is < 1)
            throw new LabException("invalid_plan", $"policy.operations_per_iteration must be >= 1, got {OperationsPerIteration}.");
        if (OperationsPerIteration > MaximumOperationsPerIteration)
            throw new LabException("invalid_plan", $"policy.operations_per_iteration ({OperationsPerIteration}) must be <= policy.maximum_operations_per_iteration ({MaximumOperationsPerIteration}).");
        if (MaximumTotalOperations is < 1 or > 1_000_000_000)
            throw new LabException("invalid_plan", $"policy.maximum_total_operations must be in [1, 1000000000], got {MaximumTotalOperations}.");
        if (TargetIterationMilliseconds is < 1 or > 1000)
            throw new LabException("invalid_plan", $"policy.target_iteration_milliseconds must be in [1, 1000], got {TargetIterationMilliseconds}.");
        if (MeasurementIterations is < 6 or > 100)
            throw new LabException("invalid_plan", $"policy.measurement_iterations must be in [6, 100], got {MeasurementIterations}.");
        if (MinimumWarmupIterations is < 6 or > 100)
            throw new LabException("invalid_plan", $"policy.minimum_warmup_iterations must be in [6, 100], got {MinimumWarmupIterations}.");
        if (MaximumWarmupIterations < MinimumWarmupIterations || MaximumWarmupIterations > 100)
            throw new LabException("invalid_plan", $"policy.maximum_warmup_iterations must be in [{MinimumWarmupIterations}, 100], got {MaximumWarmupIterations}.");
        if (OverheadIterations is < 5 or > 31)
            throw new LabException("invalid_plan", $"policy.overhead_iterations must be in [5, 31], got {OverheadIterations}.");
        if (!Fraction(WarmupTolerance))
            throw new LabException("invalid_plan", $"policy.warmup_tolerance must be in (0, 1], got {WarmupTolerance}.");
        if (!Fraction(MaximumCoefficientOfVariation))
            throw new LabException("invalid_plan", $"policy.maximum_coefficient_of_variation must be in (0, 1], got {MaximumCoefficientOfVariation}.");
        if (!Fraction(MaximumDrift))
            throw new LabException("invalid_plan", $"policy.maximum_drift must be in (0, 1], got {MaximumDrift}.");
        if (MinimumWarmupMilliseconds is < 0 or > 30000)
            throw new LabException("invalid_plan", $"policy.minimum_warmup_milliseconds must be in [0, 30000], got {MinimumWarmupMilliseconds}.");
    }
    private static bool Fraction(double value) => double.IsFinite(value) && value > 0 && value <= 1;
}

public record LiveBenchmarkIteration(string Phase, int Ordinal, Measurement Measurement);
public record LiveBenchmarkSession(string Protocol, string PolicyHash, int OperationsPerIteration,
    bool WarmupConverged, bool Correct, bool Quiescent, string? Failure, IReadOnlyList<LiveBenchmarkIteration> Iterations,
    string OverheadScope = "Empty batch delegate and timer floor; excludes workload-owned loops; raw measurements are not overhead-subtracted.",
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WarmupSettlementEvidence? WarmupSettlement = null);

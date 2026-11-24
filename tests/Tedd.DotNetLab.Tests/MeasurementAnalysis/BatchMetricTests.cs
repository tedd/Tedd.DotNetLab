using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Xunit;

namespace Tedd.DotNetLab.Tests.MeasurementAnalysis;

public sealed class BatchMetricTests
{
    private static readonly Measurement Batch = new("execution", "run", "block", "baseline",
        StartTicks: 100, EndTicks: 105, Frequency: 1000, CompletedOperations: 4,
        ProcessAllocationBytes: 30, ThreadAllocationBytes: 9, StartThreadId: 3, EndThreadId: 3,
        Correct: true, Failure: null, InputHash: "input", ScenarioVersion: "1",
        Telemetry: new(2, 3, 5, 101, 17, 131, 7, ThreadCpuCycles: 31, ThreadCpuNanoseconds: 55,
            InstructionsRetired: 81, HardwareCpuCycles: 97, BranchMisses: 11, CacheMisses: 13));

    [Theory, Case("UT-MET-BATCH", "FR-025,FR-033", "M6", "Unit")]
    [InlineData("scenario.elapsed_ns", 5_000_000, "ns", "registered_batch")]
    [InlineData("scenario.ns_per_operation", 1_250_000, "ns/operation", "registered_batch")]
    [InlineData("scenario.operations_per_second", 800, "operations/second", "registered_batch")]
    [InlineData("scenario.throughput_ops_s", 800, "operations/second", "registered_batch")]
    [InlineData("allocation.process_bytes", 30, "bytes", "process")]
    [InlineData("allocation.thread_bytes", 9, "bytes", "current_thread")]
    [InlineData("scenario.process_allocation_bytes_per_operation", 7.5, "bytes/operation", "process")]
    [InlineData("scenario.thread_allocation_bytes_per_operation", 2.25, "bytes/operation", "current_thread")]
    [InlineData("cpu.thread_cycles_per_operation", 7.75, "cycles/operation", "current_thread")]
    [InlineData("cpu.thread_ns_per_operation", 13.75, "ns/operation", "current_thread")]
    [InlineData("pmu.instructions_per_operation", 20.25, "instructions/operation", "current_thread")]
    [InlineData("pmu.hardware_cycles_per_operation", 24.25, "cycles/operation", "current_thread")]
    [InlineData("pmu.branch_misses_per_operation", 2.75, "misses/operation", "current_thread")]
    [InlineData("pmu.cache_misses_per_operation", 3.25, "misses/operation", "current_thread")]
    [InlineData("gc.gen0_collections", 2, "collections", "process")]
    [InlineData("gc.gen1_collections", 3, "collections", "process")]
    [InlineData("gc.gen2_collections", 5, "collections", "process")]
    [InlineData("gc.heap_size_bytes", 101, "bytes", "process")]
    [InlineData("gc.fragmented_bytes", 17, "bytes", "process")]
    [InlineData("gc.committed_bytes", 131, "bytes", "process")]
    [InlineData("gc.pinned_objects", 7, "objects", "process")]
    public void ReadsTheExpectedQuantityInItsDeclaredUnitAndScope(string metric, double expected, string unit, string scope)
    {
        var result = Metrics.Read(metric, Batch);
        Assert.Equal(Availability.Available, result.Status);
        Assert.Equal(expected, result.Value);
        Assert.Equal(unit, result.Unit);
        Assert.Equal(scope, result.Scope);
    }

    [Theory, Case("UT-MET-THREAD-SCOPE", "FR-025,FR-033", "M6", "Unit")]
    [InlineData("allocation.thread_bytes")]
    [InlineData("scenario.thread_allocation_bytes_per_operation")]
    [InlineData("cpu.thread_cycles_per_operation")]
    [InlineData("pmu.cache_misses_per_operation")]
    public void ThreadMigrationDisqualifiesThreadCountersAndPreservesProcessCounts(string metric)
    {
        var migrated = Batch with { EndThreadId = 4 };
        var thread = Metrics.Read(metric, migrated);
        Assert.Equal(Availability.NotApplicable, thread.Status);
        Assert.Null(thread.Value);
        Assert.Equal(Metrics.Read("gc.gen2_collections", Batch), Metrics.Read("gc.gen2_collections", migrated));
    }

    [Theory, Case("UT-MET-BATCH-BOUNDARIES", "FR-025,FR-033", "M6", "Unit")]
    [InlineData(0L, 0L, Availability.Invalid, Availability.Available)]
    [InlineData(-1L, -1L, Availability.Invalid, Availability.Invalid)]
    [InlineData(null, null, Availability.NotSupported, Availability.NotSupported)]
    public void HardwareCounterAvailabilityRespectsItsEffectScale(long? cycles, long? misses,
        Availability cycleStatus, Availability missStatus)
    {
        var batch = Batch with { Telemetry = Batch.Telemetry! with { ThreadCpuCycles = cycles, CacheMisses = misses } };
        var cycleMetric = Metrics.Read("cpu.thread_cycles_per_operation", batch);
        var missMetric = Metrics.Read("pmu.cache_misses_per_operation", batch);
        Assert.Equal(cycleStatus, cycleMetric.Status);
        Assert.Null(cycleMetric.Value);
        Assert.Equal(missStatus, missMetric.Status);
        Assert.Equal(missStatus == Availability.Available ? (double?)0 : null, missMetric.Value);
    }

    [Theory, Case("UT-MET-BATCH-CLOCK", "FR-021,FR-033", "M6", "Unit")]
    [InlineData(100, 1000, 4)]
    [InlineData(99, 1000, 4)]
    [InlineData(105, 0, 4)]
    [InlineData(105, 1000, 0)]
    public void InvalidBatchCannotSupplyThroughputOrHardwareEvidence(long end, long frequency, long operations)
    {
        var invalid = Batch with { EndTicks = end, Frequency = frequency, CompletedOperations = operations };
        foreach (string metric in new[] { "scenario.throughput_ops_s", "pmu.instructions_per_operation" })
        {
            var result = Metrics.Read(metric, invalid);
            Assert.Equal(Availability.Invalid, result.Status);
            Assert.Null(result.Value);
        }
    }

    [Fact, Case("UT-MET-BATCH-MISSING", "FR-021,FR-025", "M6", "Unit")]
    public void OlderMeasurementWithoutTelemetryStillSuppliesElapsedTime()
    {
        var older = Batch with { Telemetry = null };
        var missing = Metrics.Read("gc.heap_size_bytes", older);
        Assert.Equal(Availability.NotCollected, missing.Status);
        Assert.Null(missing.Value);
        Assert.Equal(5_000_000, Metrics.Read("scenario.elapsed_ns", older).Value);
    }
}

using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests.MeasurementAnalysis;

public sealed class TraceTimingTests
{
    [Fact, Case("UT-TIME-UNION-ORACLE", "FR-012,FR-022", "M1", "Property")]
    public void UnionOverlapMatchesOccupiedTicksAcrossEverySubwindow()
    {
        // Integer endpoints make the count of occupied unit cells an exact duration oracle.
        TimeInterval[] pauses = [new(9, 12), new(-2, 2), new(3, 7), new(2, 4), new(5, 6), new(3, 7), new(8, 8)];
        for (int start = -3; start <= 13; start++)
        for (int end = start; end <= 13; end++)
        {
            int occupied = Enumerable.Range(start, end - start)
                .Count(tick => pauses.Any(pause => pause.Start <= tick && tick < pause.End));
            Assert.Equal(occupied, Intervals.UnionOverlap(pauses, start, end));
        }
    }

    [Theory, Case("UT-TIME-PRECISE-CLOCK", "FR-012,FR-013", "M1", "Unit")]
    [InlineData(0L)]
    [InlineData(9_007_199_254_740_992L)]
    [InlineData(long.MaxValue - 16)]
    public void ClockFitPreservesSingleTickDifferencesAcrossLargeAbsoluteTimestamps(long origin)
    {
        ClockPoint[] points = [new(origin + 8, 4), new(origin, 2), new(origin + 1, 2.25), new(origin + 4, 3)];
        var fit = Intervals.Fit(points, 0.001, out var diagnostic);
        Assert.Null(diagnostic);
        Assert.Equal(0.25, fit.MillisecondsPerTick, 12);
        Assert.Equal(0, fit.MaximumResidualMilliseconds, 12);
        Assert.Equal(2.75, fit.Map(origin + 3), 12);
    }

    [Fact, Case("UT-GC-MISSING-ENDPOINTS", "FR-013,FR-022", "M1", "Unit")]
    public void SuspensionsWithMissingEndpointsCannotPairAcrossRuntimeInstances()
    {
        SuspensionObservation[] events =
        [
            new(2, 12, false), new(1, 14, true, "SuspendForDebugger"), new(1, 10, true, "SuspendForGC"),
            new(1, 17, false), new(3, 18, true, "SuspendForGCPrep")
        ];
        var result = TemporalReconstruction.Reconstruct([], events);
        Assert.Equal(new SuspensionInterval[]
        {
            new(1, 10, null, "SuspendForGC", "overlapping_start_missing_end"),
            new(2, null, 12, "unknown", "missing_start"),
            new(1, 14, 17, "SuspendForDebugger", "complete"),
            new(3, 18, null, "SuspendForGCPrep", "missing_end")
        }, result.Suspensions);
        Assert.Equal(new[] { true, false, false, true }, result.Suspensions.Select(row => row.IsGc));
        Assert.Contains("overlapping_runtime_suspension", result.Warnings);
        Assert.Contains("unmatched_suspension_start", result.Warnings);
        Assert.Contains("unmatched_suspension_end", result.Warnings);
    }

    [Fact, Case("UT-GC-RECORD-IDENTITY", "FR-013,FR-022", "M1", "Unit")]
    public void ExactRetransmissionsCollapseWhileConflictingRecordsRetainTheirEvidence()
    {
        var start = new GcObservation(1, 7, 2, "induced", "background", 10, true, "start");
        var conflict = start with { Number = 8, Time = 12 };
        var end = start with { Time = 20, Start = false, RecordIdentity = "end" };
        var result = TemporalReconstruction.Reconstruct([end, start, start, conflict, end], []);

        Assert.Equal(new GcCycle[]
        {
            new(1, 7, 2, "induced", "background", 10, 20),
            new(1, 8, 2, "induced", "background", 12, null)
        }, result.GcCycles);
        Assert.Contains("known_duplicate_record", result.Warnings);
        Assert.Contains("conflicting_record_identity", result.Warnings);
        Assert.Contains("unmatched_gc_start", result.Warnings);
        Assert.DoesNotContain("unmatched_gc_end", result.Warnings);
    }

    [Fact, Case("UT-GC-TIED-ENDPOINTS", "FR-012,FR-022", "M1", "Unit")]
    public void SimultaneousStartAndEndProduceCompleteZeroDurationIntervals()
    {
        var gc = new GcObservation(1, 2, 0, "induced", "blocking", 20, true);
        var pause = new SuspensionObservation(1, 20, true, "SuspendForGC");
        var result = TemporalReconstruction.Reconstruct([gc with { Start = false }, gc], [pause with { Start = false }, pause]);
        var cycle = Assert.Single(result.GcCycles);
        Assert.Equal(cycle.StartMilliseconds, cycle.EndMilliseconds);
        Assert.Equal(new SuspensionInterval(1, 20, 20, "SuspendForGC", "complete"), Assert.Single(result.Suspensions));
        Assert.Empty(result.Warnings);
    }

    [Theory, Case("UT-TIME-INVALID-OBSERVATIONS", "FR-012,FR-022", "M1", "Unit")]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidTimestampInEitherEventStreamRejectsReconstruction(double timestamp)
    {
        var gc = new GcObservation(1, 1, 0, "induced", "blocking", timestamp, true);
        var pause = new SuspensionObservation(1, timestamp, true);
        Assert.Equal("invalid_interval", Assert.Throws<LabException>(() => TemporalReconstruction.Reconstruct([gc], [])).Code);
        Assert.Equal("invalid_interval", Assert.Throws<LabException>(() => TemporalReconstruction.Reconstruct([], [pause])).Code);
    }
}

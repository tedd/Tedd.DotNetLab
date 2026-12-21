using System.Diagnostics;
using System.Text.Json.Serialization;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record MeasurementLockStatus(
    bool Available,
    bool Busy,
    string MutexName,
    bool MachineMutexHeld,
    bool HeldByThisController,
    int ActiveMeasurements,
    bool ParserActive,
    int QueuedActivities,
    int UncertainMeasurements,
    int ActiveOperations,
    long WaitedMilliseconds=0,
    bool TimedOut=false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CoordinationHolder? ActiveHolder=null,
    int ActiveConcurrentRuns=0);

public sealed partial class LabService
{
    public async Task<MeasurementLockStatus> MeasurementLockStatusAsync(
        bool wait = false,
        int timeoutSeconds = 0,
        CancellationToken cancellation = default)
    {
        if (timeoutSeconds is < 0 or > 300)
            throw new LabException("invalid_request", "timeout_seconds must be within [0, 300].");
        int effectiveTimeoutSeconds = wait ? (timeoutSeconds == 0 ? 30 : timeoutSeconds) : 0;

        var stopwatch = Stopwatch.StartNew();
        MeasurementLockStatus snapshot = ProbeMeasurementLock(0, false);
        if (!wait || snapshot.Available) return snapshot;

        var deadline = TimeSpan.FromSeconds(effectiveTimeoutSeconds);
        while (snapshot.Busy && stopwatch.Elapsed < deadline)
        {
            var remaining = deadline - stopwatch.Elapsed;
            var delay = remaining < TimeSpan.FromMilliseconds(200) ? remaining : TimeSpan.FromMilliseconds(200);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            snapshot = ProbeMeasurementLock(stopwatch.ElapsedMilliseconds, false);
        }

        bool timedOut = snapshot.Busy;
        return snapshot with { WaitedMilliseconds = stopwatch.ElapsedMilliseconds, TimedOut = timedOut };
    }

    private MeasurementLockStatus ProbeMeasurementLock(long waitedMs, bool timedOut)
    {
        var state = activityScheduler.State;
        bool heldByThis = state.ActiveMeasurements > 0 || state.ParserActive;
        bool mutexHeld = heldByThis || MachineMutex.TryProbeHeld(MachineMutex.MeasurementName);
        bool busy = mutexHeld || heldByThis;
        var holder = busy ? activityScheduler.ActiveHolder : null;
        int concurrentRuns = activityScheduler.ActiveConcurrentRuns;
        return new MeasurementLockStatus(
            Available: !busy,
            Busy: busy,
            MutexName: MachineMutex.MeasurementName,
            MachineMutexHeld: mutexHeld,
            HeldByThisController: heldByThis,
            ActiveMeasurements: state.ActiveMeasurements,
            ParserActive: state.ParserActive,
            QueuedActivities: state.Queued,
            UncertainMeasurements: state.UncertainMeasurements,
            ActiveOperations: jobs.Count,
            WaitedMilliseconds: waitedMs,
            TimedOut: timedOut,
            ActiveHolder: holder,
            ActiveConcurrentRuns: concurrentRuns);
    }

    private async Task<Measurement> ExecuteMeasuredAsync(Tedd.DotNetLab.Contracts.RunRequest request,CancellationToken cancellation,
        ParserMeasurementGate.Lease? existingPermit=null)
    {
        using var owned=existingPermit is null?await activityScheduler.EnterMeasurementAsync(cancellation):null;
        var permit=existingPermit??owned!;
        try
        {
            var measured=await harness.ExecuteAsync(request,cancellation);
            if(!measured.Quiescent) permit.RetainForUncertainTarget(request.Target);
            return measured;
        }
        catch
        {
            // Missing acknowledgement cannot establish that target-side timed work has stopped.
            permit.RetainForUncertainTarget(request.Target); throw;
        }
    }
}

using System.Diagnostics;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public sealed record HostQuietSample(
    double? ExternalCpuPercent,
    double? AffinityDomainCpuPercent,
    double? SystemCpuPercent,
    bool Available);

public sealed class BlockNoiseProbe
{
    internal int? TargetProcessId { get; init; }
    internal ulong? AffinityMask { get; init; }
    internal RawHostSnapshot? Before { get; init; }
    internal object? CustomState { get; init; }
}

public sealed record BlockNoiseDelta(
    double? ExternalCpuPercent,
    double? AffinityDomainCpuPercent,
    double? SystemCpuPercent,
    bool Available);

public sealed class QuietGateTracker
{
    private readonly QuietGatePolicy policy;
    private readonly ulong? appliedAffinityMask;
    private readonly List<QuietGateContentionEvent> events = [];
    private readonly HashSet<int> retriedBlockSet = [];
    private int waitedBlocks;
    private long totalWaitMs;
    private int gateTimeouts;
    private int totalRetries;

    public QuietGateTracker(QuietGatePolicy? policy, ulong? appliedAffinityMask)
    {
        this.policy = policy ?? new QuietGatePolicy();
        this.appliedAffinityMask = appliedAffinityMask;
    }

    public bool Enabled => policy.Enabled;
    public ulong? AppliedAffinityMask => appliedAffinityMask;
    public int TotalRetries => totalRetries;

    public async Task<bool> WaitUntilQuietAsync(
        IHostNoiseMonitor monitor,
        int? targetProcessId,
        CancellationToken cancellation)
    {
        if (!policy.Enabled) return true;
        var sw = Stopwatch.StartNew();
        var maxWait = TimeSpan.FromSeconds(policy.MaxWaitSeconds);
        bool waited = false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var sample = await monitor.SampleQuietnessAsync(targetProcessId, appliedAffinityMask, policy.SampleMilliseconds, cancellation);
            if (!sample.Available) return true;

            double observedHost = sample.ExternalCpuPercent ?? sample.SystemCpuPercent ?? 0.0;
            bool hostQuiet = observedHost <= policy.MaxExternalCpuPercent;
            bool domainQuiet = !sample.AffinityDomainCpuPercent.HasValue || sample.AffinityDomainCpuPercent.Value <= policy.MaxExternalCpuPercent;
            if (hostQuiet && domainQuiet)
            {
                if (waited)
                {
                    waitedBlocks++;
                    totalWaitMs += sw.ElapsedMilliseconds;
                }
                return true;
            }

            if (sw.Elapsed >= maxWait)
            {
                waitedBlocks++;
                totalWaitMs += sw.ElapsedMilliseconds;
                gateTimeouts++;
                return false;
            }

            waited = true;
            var remaining = maxWait - sw.Elapsed;
            var delay = remaining < TimeSpan.FromMilliseconds(150) ? remaining : TimeSpan.FromMilliseconds(150);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
        }
    }

    public bool EvaluateBlockContention(
        int blockOrdinal,
        int attempt,
        BlockNoiseDelta delta,
        out bool shouldRetry)
    {
        shouldRetry = false;
        if (!policy.Enabled || !delta.Available) return false;

        double? ext = delta.ExternalCpuPercent;
        double? dom = delta.AffinityDomainCpuPercent;
        bool extHot = ext.HasValue && ext.Value > policy.MaxBlockExternalCpuPercent;
        bool domHot = dom.HasValue && dom.Value > policy.MaxBlockExternalCpuPercent;
        if (!extHot && !domHot) return false;

        string reason = extHot && domHot
            ? $"host_contention (external={ext!.Value:F1}%, domain={dom!.Value:F1}% > {policy.MaxBlockExternalCpuPercent:F1}%)"
            : extHot
                ? $"host_contention (external={ext!.Value:F1}% > {policy.MaxBlockExternalCpuPercent:F1}%)"
                : $"affinity_domain_contention (domain={dom!.Value:F1}% > {policy.MaxBlockExternalCpuPercent:F1}%)";

        events.Add(new QuietGateContentionEvent(blockOrdinal, attempt, ext, dom, reason));
        if (attempt < policy.MaxRetriesPerBlock && totalRetries < policy.MaxTotalRetries)
        {
            shouldRetry = true;
            retriedBlockSet.Add(blockOrdinal);
            totalRetries++;
        }
        return true;
    }

    public QuietGateEvidence BuildEvidence() => new(
        Enabled: policy.Enabled,
        AppliedAffinityMask: appliedAffinityMask is > 0 ? CpuTopology.FormatMask(appliedAffinityMask.Value) : null,
        WaitedBlocks: waitedBlocks,
        TotalGateWaitMilliseconds: totalWaitMs,
        GateTimeouts: gateTimeouts,
        RetriedBlocks: retriedBlockSet.Count,
        TotalRetries: totalRetries,
        ContentionEvents: events.ToArray());
}

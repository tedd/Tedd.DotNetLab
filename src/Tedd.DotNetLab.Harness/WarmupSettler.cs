using System.Diagnostics;
using System.Runtime;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Harness;

internal static class WarmupSettler
{
    public static WarmupSettlementEvidence SettleSync(ISynchronousScenario scenario, int operationCount, WarmupPolicy policy, CancellationToken token)
    {
        policy.Validate();
        long jitStartMethods = JitInfo.GetCompiledMethodCount();
        TimeSpan jitStartTime = JitInfo.GetCompilationTime(false);
        long lastJitMethods = jitStartMethods;
        long wallStart = Stopwatch.GetTimestamp();

        var samples = new List<double>(Math.Min(policy.MaximumWarmupBatches, 64));
        int quietStreak = 0;
        double? finalDrift = null;
        bool settled = false;
        string reason = "maximum_warmup_batches_reached";

        for (int batch = 1; batch <= policy.MaximumWarmupBatches; batch++)
        {
            token.ThrowIfCancellationRequested();

            bool hasCyclesBefore = BatchTelemetrySession.TryQueryCurrentThreadCycles(out ulong cycBefore);
            long t0 = Stopwatch.GetTimestamp();
            long completed = scenario.ExecuteBatch(operationCount);
            long t1 = Stopwatch.GetTimestamp();
            ulong cycAfter = 0;
            bool hasCyclesAfter = hasCyclesBefore && BatchTelemetrySession.TryQueryCurrentThreadCycles(out cycAfter) && cycAfter > cycBefore;

            double denom = Math.Max(1L, completed);
            double batchWallMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            double metric = hasCyclesAfter
                ? (double)(cycAfter - cycBefore) / denom
                : ((double)(t1 - t0) * 1e9 / Stopwatch.Frequency) / denom;
            samples.Add(metric);

            long jitNow = JitInfo.GetCompiledMethodCount();
            if (jitNow == lastJitMethods)
                quietStreak++;
            else
            {
                quietStreak = 0;
                lastJitMethods = jitNow;
            }

            double elapsedMs = (Stopwatch.GetTimestamp() - wallStart) * 1000.0 / Stopwatch.Frequency;
            finalDrift = ComputeRollingDrift(samples);

            bool minBatchesOk = batch >= policy.MinimumWarmupBatches;
            bool minTimeOk = elapsedMs >= policy.MinimumWarmupMilliseconds;
            bool jitQuietOk = !policy.RequireJitQuiescence || quietStreak >= policy.SettleQuietBatches;
            bool driftOk = finalDrift is null || finalDrift.Value <= policy.ConvergenceTolerance;

            if (minBatchesOk && minTimeOk && jitQuietOk && driftOk)
            {
                settled = true;
                reason = "settled";
                break;
            }

            if (minBatchesOk && elapsedMs >= policy.MaximumWarmupMilliseconds)
            {
                reason = !jitQuietOk ? "jit_still_compiling" : "drift_exceeded_tolerance";
                break;
            }

            // Allow background Tier-1 / Dynamic PGO compilation timer to fire on sub-millisecond workloads
            // without prematurely exhausting MaximumWarmupBatches.
            if (!minTimeOk && batchWallMs < 2.0 && batch >= Math.Max(2, policy.MaximumWarmupBatches / 2))
            {
                int remainingMs = (int)Math.Ceiling(policy.MinimumWarmupMilliseconds - elapsedMs);
                int pauseMs = Math.Clamp(Math.Min(remainingMs, 25), 1, 25);
                if (token.WaitHandle.WaitOne(pauseMs))
                    token.ThrowIfCancellationRequested();
            }
            else if (batch == policy.MaximumWarmupBatches)
            {
                reason = !minTimeOk
                    ? "minimum_warmup_time_not_reached"
                    : !jitQuietOk ? "jit_still_compiling" : "drift_exceeded_tolerance";
            }
        }

        double totalElapsedMs = (Stopwatch.GetTimestamp() - wallStart) * 1000.0 / Stopwatch.Frequency;
        long compiled = Math.Max(0L, JitInfo.GetCompiledMethodCount() - jitStartMethods);
        double jitMs = Math.Max(0.0, (JitInfo.GetCompilationTime(false) - jitStartTime).TotalMilliseconds);
        return new WarmupSettlementEvidence(
            settled,
            samples.Count,
            Math.Round(totalElapsedMs, 2),
            compiled,
            Math.Round(jitMs, 3),
            finalDrift is double d ? Math.Round(d, 5) : null,
            reason);
    }

    public static async Task<WarmupSettlementEvidence> SettleAsync(IAsynchronousScenario scenario, int operationCount, WarmupPolicy policy, CancellationToken token)
    {
        policy.Validate();
        long jitStartMethods = JitInfo.GetCompiledMethodCount();
        TimeSpan jitStartTime = JitInfo.GetCompilationTime(false);
        long lastJitMethods = jitStartMethods;
        long wallStart = Stopwatch.GetTimestamp();

        var samples = new List<double>(Math.Min(policy.MaximumWarmupBatches, 64));
        int quietStreak = 0;
        double? finalDrift = null;
        bool settled = false;
        string reason = "maximum_warmup_batches_reached";

        for (int batch = 1; batch <= policy.MaximumWarmupBatches; batch++)
        {
            token.ThrowIfCancellationRequested();

            long t0 = Stopwatch.GetTimestamp();
            long completed = await scenario.ExecuteBatchAsync(operationCount, token);
            long t1 = Stopwatch.GetTimestamp();

            double denom = Math.Max(1L, completed);
            double batchWallMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            double metric = ((double)(t1 - t0) * 1e9 / Stopwatch.Frequency) / denom;
            samples.Add(metric);

            long jitNow = JitInfo.GetCompiledMethodCount();
            if (jitNow == lastJitMethods)
                quietStreak++;
            else
            {
                quietStreak = 0;
                lastJitMethods = jitNow;
            }

            double elapsedMs = (Stopwatch.GetTimestamp() - wallStart) * 1000.0 / Stopwatch.Frequency;
            finalDrift = ComputeRollingDrift(samples);

            bool minBatchesOk = batch >= policy.MinimumWarmupBatches;
            bool minTimeOk = elapsedMs >= policy.MinimumWarmupMilliseconds;
            bool jitQuietOk = !policy.RequireJitQuiescence || quietStreak >= policy.SettleQuietBatches;
            bool driftOk = finalDrift is null || finalDrift.Value <= policy.ConvergenceTolerance;

            if (minBatchesOk && minTimeOk && jitQuietOk && driftOk)
            {
                settled = true;
                reason = "settled";
                break;
            }

            if (minBatchesOk && elapsedMs >= policy.MaximumWarmupMilliseconds)
            {
                reason = !jitQuietOk ? "jit_still_compiling" : "drift_exceeded_tolerance";
                break;
            }

            if (!minTimeOk && batchWallMs < 2.0 && batch >= Math.Max(2, policy.MaximumWarmupBatches / 2))
            {
                int remainingMs = (int)Math.Ceiling(policy.MinimumWarmupMilliseconds - elapsedMs);
                int pauseMs = Math.Clamp(Math.Min(remainingMs, 25), 1, 25);
                await Task.Delay(pauseMs, token);
            }
            else if (batch == policy.MaximumWarmupBatches)
            {
                reason = !minTimeOk
                    ? "minimum_warmup_time_not_reached"
                    : !jitQuietOk ? "jit_still_compiling" : "drift_exceeded_tolerance";
            }
        }

        double totalElapsedMs = (Stopwatch.GetTimestamp() - wallStart) * 1000.0 / Stopwatch.Frequency;
        long compiled = Math.Max(0L, JitInfo.GetCompiledMethodCount() - jitStartMethods);
        double jitMs = Math.Max(0.0, (JitInfo.GetCompilationTime(false) - jitStartTime).TotalMilliseconds);
        return new WarmupSettlementEvidence(
            settled,
            samples.Count,
            Math.Round(totalElapsedMs, 2),
            compiled,
            Math.Round(jitMs, 3),
            finalDrift is double d ? Math.Round(d, 5) : null,
            reason);
    }

    internal static double? ComputeRollingDrift(IReadOnlyList<double> samples)
    {
        if (samples.Count < 2) return null;
        double previous, current;
        if (samples.Count >= 6)
        {
            previous = Median(samples, samples.Count - 6, 3);
            current = Median(samples, samples.Count - 3, 3);
        }
        else
        {
            int half = samples.Count / 2;
            previous = Median(samples, 0, half);
            current = Median(samples, half, samples.Count - half);
        }
        return previous > 0 ? Math.Abs(current / previous - 1.0) : 0.0;
    }

    private static double Median(IReadOnlyList<double> values, int start, int count)
    {
        var copy = new double[count];
        for (int i = 0; i < count; i++) copy[i] = values[start + i];
        Array.Sort(copy);
        return copy[count / 2];
    }
}

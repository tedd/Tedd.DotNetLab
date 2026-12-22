using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public interface IHostNoiseMonitor
{
    HostNoiseCapture Begin(int? targetProcessId = null, bool captureProcessBaseline = true);
    void RecordInterval(HostNoiseCapture capture);
    HostNoiseResult End(
        HostNoiseCapture capture,
        BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet,
        bool forceProcessAttribution = false,
        ExternalProcessTreeAccounting? processTreeOverride = null);
    Task<HostQuietSample> SampleQuietnessAsync(
        int? targetProcessId,
        ulong? affinityMask,
        int sampleMilliseconds,
        CancellationToken cancellation) =>
        Task.FromResult(new HostQuietSample(null, null, null, Available: false));
    BlockNoiseProbe BeginBlockProbe(int? targetProcessId, ulong? affinityMask) =>
        new BlockNoiseProbe { TargetProcessId = targetProcessId, AffinityMask = affinityMask };
    BlockNoiseDelta EndBlockProbe(BlockNoiseProbe probe) =>
        new BlockNoiseDelta(null, null, null, Available: false);
}

public readonly record struct ExternalProcessTreeAccounting(
    long TotalCpuTicks100Ns,
    long TotalIoBytes,
    long TotalPageFaults,
    int? RootProcessId = null);

public sealed record HostNoiseResult(
    HostResourceDelta Host,
    IReadOnlyList<ExternalProcessLoad> TopExternalProcesses,
    MonitorOverheadEvidence Overhead);

public sealed class HostNoiseCapture
{
    internal long StartTimestamp { get; init; }
    internal int? TargetProcessId { get; init; }
    internal double BeforeMicroseconds { get; set; }
    internal int IntervalSamples { get; set; }
    internal double IntervalTotalMicroseconds { get; set; }
    internal double? PeakExternalCpuPercent { get; set; }
    internal RawHostSnapshot? Before { get; init; }
    internal RawHostSnapshot? LastInterval { get; set; }
    internal Dictionary<int, ProcessBaselineEntry>? ProcessBaseline { get; init; }
    internal string? UnavailableReason { get; init; }
}

internal readonly record struct ProcessBaselineEntry(long CreateTime, long CpuTicks, uint PageFaults);

internal sealed record RawHostSnapshot(
    long TimestampTicks,
    long SystemIdleTicks,
    long SystemKernelBusyTicks,
    long SystemUserTicks,
    long? SystemIoWaitTicks,
    long? SystemStealTicks,
    long? TargetCpuTicks,
    long? ControllerCpuTicks,
    long[]? PerCoreIdleTicks,
    long[]? PerCoreKernelBusyTicks,
    long[]? PerCoreUserTicks,
    long? DpcAndInterruptTicks,
    ulong? InterruptCount,
    ulong? ContextSwitches,
    double? MemoryLoadPercent,
    double? AvailableMemoryMegabytes,
    double? CommitLoadPercent,
    long? HardPageFaults,
    long? TargetPageFaults,
    long? SystemIoBytes,
    long? TargetIoBytes,
    long? PsiCpuTotalUs,
    long? PsiMemoryTotalUs,
    long? PsiIoTotalUs,
    int? CpuMaxMhz,
    int? CpuCurrentMhz,
    int? CpuLimitMhz,
    bool? OnBattery,
    bool? PowerSaverActive,
    int? ProcessCount,
    int? ThreadCount,
    double? GpuBusyPercent = null,
    double? DiskQueueLength = null);

/// <summary>
/// Ultra-low-overhead, non-invasive host resource &amp; noise monitor.
/// Takes cumulative kernel counter deltas strictly OUTSIDE timed benchmark windows (zero polling
/// threads, zero work during target execution). Only scans per-process deltas AFTER measurement
/// completes if elevated external load or memory pressure was detected.
/// </summary>
public sealed class HostNoiseMonitor : IHostNoiseMonitor
{
    public static HostNoiseMonitor Default { get; } = new();

    private const double ExternalCpuAttributionThresholdPercent = 5.0;
    private const double MemoryAttributionThresholdPercent = 85.0;

    public HostNoiseCapture Begin(int? targetProcessId = null, bool captureProcessBaseline = true)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var snap = WindowsNative.CaptureSnapshot(targetProcessId, includeDetailed: true);
                var procBaseline = captureProcessBaseline ? WindowsNative.CaptureProcessBaseline() : null;
                double overheadUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                return new HostNoiseCapture
                {
                    StartTimestamp = snap.TimestampTicks,
                    TargetProcessId = targetProcessId,
                    Before = snap,
                    LastInterval = snap,
                    ProcessBaseline = procBaseline,
                    BeforeMicroseconds = overheadUs
                };
            }
            if (OperatingSystem.IsLinux())
            {
                var snap = LinuxNative.CaptureSnapshot(targetProcessId, includeDetailed: true);
                var procBaseline = captureProcessBaseline ? LinuxNative.CaptureProcessBaseline() : null;
                double overheadUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                return new HostNoiseCapture
                {
                    StartTimestamp = snap.TimestampTicks,
                    TargetProcessId = targetProcessId,
                    Before = snap,
                    LastInterval = snap,
                    ProcessBaseline = procBaseline,
                    BeforeMicroseconds = overheadUs
                };
            }
            return new HostNoiseCapture
            {
                StartTimestamp = start,
                TargetProcessId = targetProcessId,
                UnavailableReason = "host_noise_monitor_unsupported_os",
                BeforeMicroseconds = Stopwatch.GetElapsedTime(start).TotalMicroseconds
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new HostNoiseCapture
            {
                StartTimestamp = start,
                TargetProcessId = targetProcessId,
                UnavailableReason = "host_snapshot_failed:" + e.GetType().Name,
                BeforeMicroseconds = Stopwatch.GetElapsedTime(start).TotalMicroseconds
            };
        }
    }

    /// <summary>
    /// Captures a minimal (~2-10us) interval sample strictly BETWEEN benchmark blocks/sessions
    /// so brief external CPU spikes are captured in peak_external_cpu_percent without any
    /// background polling thread.
    /// </summary>
    public void RecordInterval(HostNoiseCapture capture)
    {
        if (capture.Before is null || capture.LastInterval is null) return;
        long start = Stopwatch.GetTimestamp();
        try
        {
            RawHostSnapshot? current = OperatingSystem.IsWindows()
                ? WindowsNative.CaptureSnapshot(capture.TargetProcessId, includeDetailed: false)
                : OperatingSystem.IsLinux()
                    ? LinuxNative.CaptureSnapshot(capture.TargetProcessId, includeDetailed: false)
                    : null;
            if (current is null) return;
            var prev = capture.LastInterval;
            double? intervalExt = ComputeExternalCpuPercent(prev, current, null);
            if (intervalExt.HasValue)
            {
                capture.PeakExternalCpuPercent = capture.PeakExternalCpuPercent.HasValue
                    ? Math.Max(capture.PeakExternalCpuPercent.Value, intervalExt.Value)
                    : intervalExt.Value;
            }
            capture.LastInterval = current;
            capture.IntervalSamples++;
            capture.IntervalTotalMicroseconds += Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public HostNoiseResult End(
        HostNoiseCapture capture,
        BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet,
        bool forceProcessAttribution = false,
        ExternalProcessTreeAccounting? processTreeOverride = null)
    {
        long endMeasureStart = Stopwatch.GetTimestamp();
        int cores = Math.Max(1, Environment.ProcessorCount);
        double wallMs = Math.Max(0.001, Stopwatch.GetElapsedTime(capture.StartTimestamp, endMeasureStart).TotalMilliseconds);

        if (capture.Before is null)
        {
            var unavailable = CreateUnavailableDelta(wallMs, cores, capture.UnavailableReason ?? "before_snapshot_unavailable");
            return new(unavailable, [], new(capture.BeforeMicroseconds, Stopwatch.GetElapsedTime(endMeasureStart).TotalMicroseconds, capture.IntervalSamples, capture.IntervalTotalMicroseconds));
        }

        try
        {
            RawHostSnapshot? after = OperatingSystem.IsWindows()
                ? WindowsNative.CaptureSnapshot(capture.TargetProcessId, includeDetailed: true)
                : OperatingSystem.IsLinux()
                    ? LinuxNative.CaptureSnapshot(capture.TargetProcessId, includeDetailed: true)
                    : null;

            if (after is null)
            {
                var unavailable = CreateUnavailableDelta(wallMs, cores, "after_snapshot_unavailable");
                return new(unavailable, [], new(capture.BeforeMicroseconds, Stopwatch.GetElapsedTime(endMeasureStart).TotalMicroseconds, capture.IntervalSamples, capture.IntervalTotalMicroseconds));
            }

            if (capture.LastInterval is not null && !ReferenceEquals(capture.LastInterval, capture.Before))
            {
                double? tailExt = ComputeExternalCpuPercent(capture.LastInterval, after, null);
                if (tailExt.HasValue)
                {
                    capture.PeakExternalCpuPercent = capture.PeakExternalCpuPercent.HasValue
                        ? Math.Max(capture.PeakExternalCpuPercent.Value, tailExt.Value)
                        : tailExt.Value;
                }
            }

            var delta = ComputeDelta(capture.Before, after, cores, capture.PeakExternalCpuPercent, processTreeOverride);

            bool shouldAttribute = forceProcessAttribution ||
                expectedLoad == BenchmarkLoadMode.UnderLoad ||
                (delta.ExternalCpuPercent ?? delta.SystemCpuPercent ?? 0) >= ExternalCpuAttributionThresholdPercent ||
                (delta.MemoryLoadPercent ?? 0) >= MemoryAttributionThresholdPercent;

            IReadOnlyList<ExternalProcessLoad> culprits = [];
            bool attributed = false;
            if (shouldAttribute && capture.ProcessBaseline is not null)
            {
                attributed = true;
                int? excludeTarget = processTreeOverride?.RootProcessId ?? capture.TargetProcessId;
                long totalCapacityTicks = Math.Max(1L,
                    (after.SystemIdleTicks - capture.Before.SystemIdleTicks) +
                    (after.SystemKernelBusyTicks - capture.Before.SystemKernelBusyTicks) +
                    (after.SystemUserTicks - capture.Before.SystemUserTicks) +
                    ((after.SystemIoWaitTicks ?? 0) - (capture.Before.SystemIoWaitTicks ?? 0)) +
                    ((after.SystemStealTicks ?? 0) - (capture.Before.SystemStealTicks ?? 0)));
                double wallSec = Math.Max(0.001, delta.WallElapsedMilliseconds / 1000.0);

                culprits = OperatingSystem.IsWindows()
                    ? WindowsNative.ComputeTopExternalProcesses(capture.ProcessBaseline, totalCapacityTicks, wallSec, cores, excludeTarget)
                    : OperatingSystem.IsLinux()
                        ? LinuxNative.ComputeTopExternalProcesses(capture.ProcessBaseline, totalCapacityTicks, wallSec, cores, excludeTarget)
                        : [];
            }

            double afterUs = Stopwatch.GetElapsedTime(endMeasureStart).TotalMicroseconds;
            return new(delta, culprits, new(
                Math.Round(capture.BeforeMicroseconds, 1),
                Math.Round(afterUs, 1),
                capture.IntervalSamples,
                Math.Round(capture.IntervalTotalMicroseconds, 1),
                InTimedWindowMicroseconds: 0,
                ProcessAttributionSampled: attributed));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var unavailable = CreateUnavailableDelta(wallMs, cores, "host_delta_failed:" + e.GetType().Name);
            return new(unavailable, [], new(capture.BeforeMicroseconds, Stopwatch.GetElapsedTime(endMeasureStart).TotalMicroseconds, capture.IntervalSamples, capture.IntervalTotalMicroseconds));
        }
    }

    public async Task<HostQuietSample> SampleQuietnessAsync(
        int? targetProcessId,
        ulong? affinityMask,
        int sampleMilliseconds,
        CancellationToken cancellation)
    {
        try
        {
            bool needPerCore = affinityMask is > 0;
            RawHostSnapshot? before = CaptureLightweightSnapshot(targetProcessId, needPerCore);
            if (before is null) return new HostQuietSample(null, null, null, Available: false);
            await Task.Delay(Math.Clamp(sampleMilliseconds, 50, 2000), cancellation);
            RawHostSnapshot? after = CaptureLightweightSnapshot(targetProcessId, needPerCore);
            if (after is null) return new HostQuietSample(null, null, null, Available: false);
            return ComputeQuietSample(before, after, affinityMask);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new HostQuietSample(null, null, null, Available: false);
        }
    }

    public BlockNoiseProbe BeginBlockProbe(int? targetProcessId, ulong? affinityMask)
    {
        try
        {
            bool needPerCore = affinityMask is > 0;
            return new BlockNoiseProbe
            {
                TargetProcessId = targetProcessId,
                AffinityMask = affinityMask,
                Before = CaptureLightweightSnapshot(targetProcessId, needPerCore)
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new BlockNoiseProbe { TargetProcessId = targetProcessId, AffinityMask = affinityMask };
        }
    }

    public BlockNoiseDelta EndBlockProbe(BlockNoiseProbe probe)
    {
        if (probe.Before is null) return new BlockNoiseDelta(null, null, null, Available: false);
        try
        {
            bool needPerCore = probe.AffinityMask is > 0;
            RawHostSnapshot? after = CaptureLightweightSnapshot(probe.TargetProcessId, needPerCore);
            if (after is null) return new BlockNoiseDelta(null, null, null, Available: false);
            var sample = ComputeQuietSample(probe.Before, after, probe.AffinityMask);
            return new BlockNoiseDelta(sample.ExternalCpuPercent, sample.AffinityDomainCpuPercent, sample.SystemCpuPercent, sample.Available);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new BlockNoiseDelta(null, null, null, Available: false);
        }
    }

    private static RawHostSnapshot? CaptureLightweightSnapshot(int? targetProcessId, bool includePerCore)
    {
        if (OperatingSystem.IsWindows())
            return WindowsNative.CaptureSnapshot(targetProcessId, includeDetailed: includePerCore);
        if (OperatingSystem.IsLinux())
            return LinuxNative.CaptureSnapshot(targetProcessId, includeDetailed: includePerCore);
        return null;
    }

    private static HostQuietSample ComputeQuietSample(RawHostSnapshot before, RawHostSnapshot after, ulong? affinityMask)
    {
        long dIdle = Math.Max(0L, after.SystemIdleTicks - before.SystemIdleTicks);
        long dKernel = Math.Max(0L, after.SystemKernelBusyTicks - before.SystemKernelBusyTicks);
        long dUser = Math.Max(0L, after.SystemUserTicks - before.SystemUserTicks);
        long dIoWait = Math.Max(0L, (after.SystemIoWaitTicks ?? 0) - (before.SystemIoWaitTicks ?? 0));
        long dSteal = Math.Max(0L, (after.SystemStealTicks ?? 0) - (before.SystemStealTicks ?? 0));
        long total = dIdle + dKernel + dUser + dIoWait + dSteal;
        if (total <= 0) return new HostQuietSample(null, null, null, Available: false);

        double sysCpu = Math.Clamp((dKernel + dUser) * 100.0 / total, 0.0, 100.0);
        double? extCpu = ComputeExternalCpuPercent(before, after, null);
        double? domainCpu = affinityMask is > 0 ? ComputeDomainCpuPercent(before, after, affinityMask.Value) : null;
        return new HostQuietSample(Round2(extCpu), Round2(domainCpu), Round2(sysCpu), Available: true);
    }

    private static double? ComputeDomainCpuPercent(RawHostSnapshot before, RawHostSnapshot after, ulong affinityMask)
    {
        if (before.PerCoreIdleTicks is null || after.PerCoreIdleTicks is null ||
            before.PerCoreKernelBusyTicks is null || after.PerCoreKernelBusyTicks is null ||
            before.PerCoreUserTicks is null || after.PerCoreUserTicks is null)
            return null;
        int len = Math.Min(64, Math.Min(before.PerCoreIdleTicks.Length, after.PerCoreIdleTicks.Length));
        long totalTicks = 0, busyTicks = 0;
        for (int cpu = 0; cpu < len; cpu++)
        {
            if ((affinityMask & (1UL << cpu)) == 0) continue;
            long ci = Math.Max(0L, after.PerCoreIdleTicks[cpu] - before.PerCoreIdleTicks[cpu]);
            long ck = Math.Max(0L, after.PerCoreKernelBusyTicks[cpu] - before.PerCoreKernelBusyTicks[cpu]);
            long cu = Math.Max(0L, after.PerCoreUserTicks[cpu] - before.PerCoreUserTicks[cpu]);
            long ct = ci + ck + cu;
            if (ct <= 0) continue;
            totalTicks += ct;
            busyTicks += ck + cu;
        }
        return totalTicks > 0 ? Math.Clamp(busyTicks * 100.0 / totalTicks, 0.0, 100.0) : null;
    }

    private static double? ComputeExternalCpuPercent(RawHostSnapshot before, RawHostSnapshot after, ExternalProcessTreeAccounting? treeOverride)
    {
        long dIdle = Math.Max(0L, after.SystemIdleTicks - before.SystemIdleTicks);
        long dKernel = Math.Max(0L, after.SystemKernelBusyTicks - before.SystemKernelBusyTicks);
        long dUser = Math.Max(0L, after.SystemUserTicks - before.SystemUserTicks);
        long dIoWait = Math.Max(0L, (after.SystemIoWaitTicks ?? 0) - (before.SystemIoWaitTicks ?? 0));
        long dSteal = Math.Max(0L, (after.SystemStealTicks ?? 0) - (before.SystemStealTicks ?? 0));
        long total = dIdle + dKernel + dUser + dIoWait + dSteal;
        if (total <= 0) return null;

        long busy = dKernel + dUser;
        long? targetCpu = treeOverride.HasValue
            ? Math.Max(0L, treeOverride.Value.TotalCpuTicks100Ns)
            : before.TargetCpuTicks.HasValue && after.TargetCpuTicks.HasValue && after.TargetCpuTicks.Value >= before.TargetCpuTicks.Value
                ? after.TargetCpuTicks.Value - before.TargetCpuTicks.Value
                : null;
        if (!targetCpu.HasValue) return null;

        long controllerCpu = before.ControllerCpuTicks.HasValue && after.ControllerCpuTicks.HasValue && after.ControllerCpuTicks.Value >= before.ControllerCpuTicks.Value
            ? after.ControllerCpuTicks.Value - before.ControllerCpuTicks.Value
            : 0L;
        long external = Math.Max(0L, busy - targetCpu.Value - controllerCpu);
        return Math.Clamp(external * 100.0 / total, 0.0, 100.0);
    }

    private static HostResourceDelta ComputeDelta(
        RawHostSnapshot before,
        RawHostSnapshot after,
        int cores,
        double? peakExternalCpu,
        ExternalProcessTreeAccounting? treeOverride)
    {
        double wallMs = Math.Max(0.001, Stopwatch.GetElapsedTime(before.TimestampTicks, after.TimestampTicks).TotalMilliseconds);
        double wallSeconds = wallMs / 1000.0;

        long dIdle = Math.Max(0L, after.SystemIdleTicks - before.SystemIdleTicks);
        long dKernel = Math.Max(0L, after.SystemKernelBusyTicks - before.SystemKernelBusyTicks);
        long dUser = Math.Max(0L, after.SystemUserTicks - before.SystemUserTicks);
        long dIoWait = Math.Max(0L, (after.SystemIoWaitTicks ?? 0) - (before.SystemIoWaitTicks ?? 0));
        long dSteal = Math.Max(0L, (after.SystemStealTicks ?? 0) - (before.SystemStealTicks ?? 0));
        long totalCapacity = dIdle + dKernel + dUser + dIoWait + dSteal;

        double? sysCpuPct = totalCapacity > 0 ? Math.Clamp((dKernel + dUser) * 100.0 / totalCapacity, 0.0, 100.0) : null;
        double? sysKernelPct = totalCapacity > 0 ? Math.Clamp(dKernel * 100.0 / totalCapacity, 0.0, 100.0) : null;
        double? sysIoWaitPct = totalCapacity > 0 && before.SystemIoWaitTicks.HasValue && after.SystemIoWaitTicks.HasValue
            ? Math.Clamp(dIoWait * 100.0 / totalCapacity, 0.0, 100.0) : null;
        double? sysStealPct = totalCapacity > 0 && before.SystemStealTicks.HasValue && after.SystemStealTicks.HasValue
            ? Math.Clamp(dSteal * 100.0 / totalCapacity, 0.0, 100.0) : null;

        long? targetCpuTicks = treeOverride.HasValue
            ? Math.Max(0L, treeOverride.Value.TotalCpuTicks100Ns)
            : before.TargetCpuTicks.HasValue && after.TargetCpuTicks.HasValue && after.TargetCpuTicks.Value >= before.TargetCpuTicks.Value
                ? after.TargetCpuTicks.Value - before.TargetCpuTicks.Value
                : null;
        long? controllerCpuTicks = before.ControllerCpuTicks.HasValue && after.ControllerCpuTicks.HasValue && after.ControllerCpuTicks.Value >= before.ControllerCpuTicks.Value
            ? after.ControllerCpuTicks.Value - before.ControllerCpuTicks.Value
            : null;

        bool targetAttributed = targetCpuTicks.HasValue && totalCapacity > 0;
        double? targetCpuPct = targetAttributed ? Math.Clamp(targetCpuTicks!.Value * 100.0 / totalCapacity, 0.0, 100.0) : null;
        double? targetBusyCores = targetCpuPct.HasValue ? targetCpuPct.Value * cores / 100.0 : null;
        double? controllerCpuPct = controllerCpuTicks.HasValue && totalCapacity > 0
            ? Math.Clamp(controllerCpuTicks.Value * 100.0 / totalCapacity, 0.0, 100.0) : null;

        double? externalCpuPct = null;
        double? externalBusyCores = null;
        if (targetAttributed)
        {
            long extTicks = Math.Max(0L, (dKernel + dUser) - targetCpuTicks!.Value - (controllerCpuTicks ?? 0L));
            externalCpuPct = Math.Clamp(extTicks * 100.0 / totalCapacity, 0.0, 100.0);
            externalBusyCores = externalCpuPct.Value * cores / 100.0;
        }

        double? effectivePeakExt = externalCpuPct.HasValue
            ? peakExternalCpu.HasValue ? Math.Max(externalCpuPct.Value, peakExternalCpu.Value) : externalCpuPct.Value
            : peakExternalCpu;

        double? peakCorePct = null;
        if (before.PerCoreIdleTicks is not null && after.PerCoreIdleTicks is not null &&
            before.PerCoreKernelBusyTicks is not null && after.PerCoreKernelBusyTicks is not null &&
            before.PerCoreUserTicks is not null && after.PerCoreUserTicks is not null &&
            before.PerCoreIdleTicks.Length == after.PerCoreIdleTicks.Length)
        {
            double maxCore = 0;
            bool anyCore = false;
            for (int i = 0; i < before.PerCoreIdleTicks.Length; i++)
            {
                long ci = Math.Max(0L, after.PerCoreIdleTicks[i] - before.PerCoreIdleTicks[i]);
                long ck = Math.Max(0L, after.PerCoreKernelBusyTicks[i] - before.PerCoreKernelBusyTicks[i]);
                long cu = Math.Max(0L, after.PerCoreUserTicks[i] - before.PerCoreUserTicks[i]);
                long ct = ci + ck + cu;
                if (ct <= 0) continue;
                anyCore = true;
                double busyPct = Math.Clamp((ck + cu) * 100.0 / ct, 0.0, 100.0);
                if (busyPct > maxCore) maxCore = busyPct;
            }
            if (anyCore) peakCorePct = maxCore;
        }

        double? dpcInterruptPct = totalCapacity > 0 && before.DpcAndInterruptTicks.HasValue && after.DpcAndInterruptTicks.HasValue &&
            after.DpcAndInterruptTicks.Value >= before.DpcAndInterruptTicks.Value
            ? Math.Clamp((after.DpcAndInterruptTicks.Value - before.DpcAndInterruptTicks.Value) * 100.0 / totalCapacity, 0.0, 100.0)
            : null;

        double? ctxtPerSec = before.ContextSwitches.HasValue && after.ContextSwitches.HasValue && after.ContextSwitches.Value >= before.ContextSwitches.Value
            ? (after.ContextSwitches.Value - before.ContextSwitches.Value) / wallSeconds
            : null;

        double? intrPerSec = before.InterruptCount.HasValue && after.InterruptCount.HasValue && after.InterruptCount.Value >= before.InterruptCount.Value
            ? (after.InterruptCount.Value - before.InterruptCount.Value) / wallSeconds
            : null;

        double? memLoad = MaxNullable(before.MemoryLoadPercent, after.MemoryLoadPercent);
        double? availMemMb = MinNullable(before.AvailableMemoryMegabytes, after.AvailableMemoryMegabytes);
        double? commitLoad = MaxNullable(before.CommitLoadPercent, after.CommitLoadPercent);

        long? hardFaults = before.HardPageFaults.HasValue && after.HardPageFaults.HasValue && after.HardPageFaults.Value >= before.HardPageFaults.Value
            ? after.HardPageFaults.Value - before.HardPageFaults.Value
            : null;

        long? targetFaults = treeOverride.HasValue
            ? Math.Max(0L, treeOverride.Value.TotalPageFaults)
            : before.TargetPageFaults.HasValue && after.TargetPageFaults.HasValue && after.TargetPageFaults.Value >= before.TargetPageFaults.Value
                ? after.TargetPageFaults.Value - before.TargetPageFaults.Value
                : null;

        double? sysIoMbSec = before.SystemIoBytes.HasValue && after.SystemIoBytes.HasValue && after.SystemIoBytes.Value >= before.SystemIoBytes.Value
            ? (after.SystemIoBytes.Value - before.SystemIoBytes.Value) / (1024.0 * 1024.0) / wallSeconds
            : null;

        double? targetIoMbSec = treeOverride.HasValue
            ? Math.Max(0L, treeOverride.Value.TotalIoBytes) / (1024.0 * 1024.0) / wallSeconds
            : before.TargetIoBytes.HasValue && after.TargetIoBytes.HasValue && after.TargetIoBytes.Value >= before.TargetIoBytes.Value
                ? (after.TargetIoBytes.Value - before.TargetIoBytes.Value) / (1024.0 * 1024.0) / wallSeconds
                : null;

        double wallUs = wallMs * 1000.0;
        double? psiCpu = ComputePsiPercent(before.PsiCpuTotalUs, after.PsiCpuTotalUs, wallUs);
        double? psiMem = ComputePsiPercent(before.PsiMemoryTotalUs, after.PsiMemoryTotalUs, wallUs);
        double? psiIo = ComputePsiPercent(before.PsiIoTotalUs, after.PsiIoTotalUs, wallUs);

        int? maxMhz = after.CpuMaxMhz ?? before.CpuMaxMhz;
        int? curMhz = after.CpuCurrentMhz ?? before.CpuCurrentMhz;
        int? limMhz = MinNullableInt(before.CpuLimitMhz, after.CpuLimitMhz);
        bool? onBattery = (before.OnBattery == true || after.OnBattery == true)
            ? true
            : (before.OnBattery.HasValue || after.OnBattery.HasValue) ? false : null;
        bool? powerSaver = (before.PowerSaverActive == true || after.PowerSaverActive == true)
            ? true
            : (before.PowerSaverActive.HasValue || after.PowerSaverActive.HasValue) ? false : null;

        bool? throttled = null;
        if (maxMhz is > 0 && limMhz is > 0)
            throttled = limMhz.Value < maxMhz.Value * 0.90;
        else if (powerSaver.HasValue)
            throttled = powerSaver.Value;
        if (powerSaver == true) throttled = true;

        int? procDelta = before.ProcessCount.HasValue && after.ProcessCount.HasValue
            ? after.ProcessCount.Value - before.ProcessCount.Value : null;
        int? threadDelta = before.ThreadCount.HasValue && after.ThreadCount.HasValue
            ? after.ThreadCount.Value - before.ThreadCount.Value : null;

        Availability availability = sysCpuPct.HasValue ? Availability.Available : Availability.Partial;

        return new HostResourceDelta(
            Availability: availability,
            WallElapsedMilliseconds: Round2(wallMs),
            LogicalProcessorCount: cores,
            SystemCpuPercent: Round2(sysCpuPct),
            SystemKernelCpuPercent: Round2(sysKernelPct),
            SystemIoWaitPercent: Round2(sysIoWaitPct),
            SystemStealPercent: Round2(sysStealPct),
            TargetCpuPercent: Round2(targetCpuPct),
            TargetBusyCores: Round2(targetBusyCores),
            ControllerCpuPercent: Round2(controllerCpuPct),
            ExternalCpuPercent: Round2(externalCpuPct),
            ExternalBusyCores: Round2(externalBusyCores),
            PeakExternalCpuPercent: Round2(effectivePeakExt),
            PeakCoreCpuPercent: Round2(peakCorePct),
            DpcAndInterruptCpuPercent: Round2(dpcInterruptPct),
            ContextSwitchesPerSecond: Round1(ctxtPerSec),
            InterruptsPerSecond: Round1(intrPerSec),
            MemoryLoadPercent: Round1(memLoad),
            AvailableMemoryMegabytes: Round1(availMemMb),
            CommitLoadPercent: Round1(commitLoad),
            HardPageFaultsDelta: hardFaults,
            TargetPageFaultsDelta: targetFaults,
            SystemIoMegabytesPerSecond: Round2(sysIoMbSec),
            TargetIoMegabytesPerSecond: Round2(targetIoMbSec),
            PsiCpuStallPercent: Round2(psiCpu),
            PsiMemoryStallPercent: Round2(psiMem),
            PsiIoStallPercent: Round2(psiIo),
            CpuMaxMhz: maxMhz,
            CpuCurrentMhz: curMhz,
            CpuLimitMhz: limMhz,
            CpuThrottled: throttled,
            OnBattery: onBattery,
            PowerSaverActive: powerSaver,
            ProcessCountDelta: procDelta,
            ThreadCountDelta: threadDelta,
            TargetCpuAttributed: targetAttributed,
            GpuBusyPercent: Round1(MaxNullable(before.GpuBusyPercent, after.GpuBusyPercent)),
            DiskQueueLength: Round2(MaxNullable(before.DiskQueueLength, after.DiskQueueLength)));
    }

    private static double? ComputePsiPercent(long? beforeUs, long? afterUs, double wallUs)
    {
        if (!beforeUs.HasValue || !afterUs.HasValue || afterUs.Value < beforeUs.Value || wallUs <= 0) return null;
        return Math.Clamp((afterUs.Value - beforeUs.Value) * 100.0 / wallUs, 0.0, 100.0);
    }

    private static HostResourceDelta CreateUnavailableDelta(double wallMs, int cores, string reason) => new(
        Availability.NotCollected, Round2(wallMs), cores,
        null, null, null, null, null, null, null, null, null, null, null, null,
        null, null, null, null, null, null, null, null, null, null, null, null,
        null, null, null, null, null, null, null, null, false, reason);

    private static double Round2(double value) => Math.Round(value, 2);
    private static double? Round2(double? value) => value.HasValue && double.IsFinite(value.Value) ? Math.Round(value.Value, 2) : null;
    private static double? Round1(double? value) => value.HasValue && double.IsFinite(value.Value) ? Math.Round(value.Value, 1) : null;
    private static double? MaxNullable(double? a, double? b) => a.HasValue && b.HasValue ? Math.Max(a.Value, b.Value) : a ?? b;
    private static double? MinNullable(double? a, double? b) => a.HasValue && b.HasValue ? Math.Min(a.Value, b.Value) : a ?? b;
    private static int? MinNullableInt(int? a, int? b) => a.HasValue && b.HasValue ? Math.Min(a.Value, b.Value) : a ?? b;

    // -------------------------------------------------------------------------
    // Windows Native Implementation (zero polling, direct Win32/NT syscalls)
    // -------------------------------------------------------------------------
    [SupportedOSPlatform("windows")]
    private static class WindowsNative
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const int SystemPerformanceInformationClass = 2;
        private const int SystemProcessInformationClass = 5;
        private const int SystemProcessorPerformanceInformationClass = 8;
        private const int PowerProcessorInformationLevel = 11;
        private const uint StatusInfoLengthMismatch = 0xC0000004;

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PerformanceInformation
        {
            public uint Cb;
            public nuint CommitTotal;
            public nuint CommitLimit;
            public nuint CommitPeak;
            public nuint PhysicalTotal;
            public nuint PhysicalAvailable;
            public nuint SystemCache;
            public nuint KernelTotal;
            public nuint KernelPaged;
            public nuint KernelNonpaged;
            public nuint PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessorPowerInformation
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Cb;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize;
            public nuint WorkingSetSize;
            public nuint QuotaPeakPagedPoolUsage;
            public nuint QuotaPagedPoolUsage;
            public nuint QuotaPeakNonPagedPoolUsage;
            public nuint QuotaNonPagedPoolUsage;
            public nuint PagefileUsage;
            public nuint PeakPagefileUsage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemProcessorPerformanceInformation
        {
            public long IdleTime;
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public uint InterruptCount;
            public uint Padding;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool K32GetPerformanceInfo(out PerformanceInformation info, uint size);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern int CallNtPowerInformation(
            int informationLevel, nint inputBuffer, uint inputBufferLength,
            nint outputBuffer, uint outputBufferLength);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(nint processHandle, out ulong creation, out ulong exit, out ulong kernel, out ulong user);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessIoCounters(nint processHandle, out IoCounters counters);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool K32GetProcessMemoryInfo(nint processHandle, out ProcessMemoryCounters counters, uint cb);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint NtQuerySystemInformation(int infoClass, nint buffer, uint length, out uint returnLength);

        public static RawHostSnapshot CaptureSnapshot(int? targetPid, bool includeDetailed)
        {
            long ts = Stopwatch.GetTimestamp();
            long idle = 0, kernelBusy = 0, user = 0;
            if (GetSystemTimes(out ulong rawIdle, out ulong rawKernel, out ulong rawUser))
            {
                idle = (long)Math.Min(rawIdle, (ulong)long.MaxValue);
                ulong kb = rawKernel >= rawIdle ? rawKernel - rawIdle : 0;
                kernelBusy = (long)Math.Min(kb, (ulong)long.MaxValue);
                user = (long)Math.Min(rawUser, (ulong)long.MaxValue);
            }

            long? controllerCpu = ReadProcessCpuTicks((nint)(-1));
            long? targetCpu = null;
            long? targetFaults = null;
            long? targetIo = null;
            if (targetPid is > 0)
            {
                ReadTargetProcessCounters(targetPid.Value, includeDetailed, out targetCpu, out targetFaults, out targetIo);
            }

            double? memLoad = null, availMemMb = null, commitLoad = null;
            int? procCount = null, threadCount = null;
            ulong k32CommitLimit = 0;

            var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem))
            {
                memLoad = mem.MemoryLoad;
                availMemMb = mem.AvailPhys / (1024.0 * 1024.0);
                if (mem.TotalPageFile > 0)
                    commitLoad = Math.Clamp((mem.TotalPageFile - mem.AvailPageFile) * 100.0 / mem.TotalPageFile, 0.0, 100.0);
            }

            if (!includeDetailed)
            {
                return new RawHostSnapshot(
                    ts, idle, kernelBusy, user, null, null, targetCpu, controllerCpu,
                    null, null, null, null, null, null,
                    memLoad, availMemMb, commitLoad, null, targetFaults, null, targetIo,
                    null, null, null, null, null, null, null, null, null, null);
            }

            if (K32GetPerformanceInfo(out var perfInfo, (uint)Marshal.SizeOf<PerformanceInformation>()))
            {
                procCount = (int)perfInfo.ProcessCount;
                threadCount = (int)perfInfo.ThreadCount;
                k32CommitLimit = perfInfo.CommitLimit;
                if (perfInfo.CommitLimit > 0)
                    commitLoad = Math.Clamp((double)perfInfo.CommitTotal * 100.0 / perfInfo.CommitLimit, 0.0, 100.0);
            }

            bool? onBattery = null, powerSaver = null;
            if (GetSystemPowerStatus(out var powerStatus))
            {
                if (powerStatus.ACLineStatus is 0 or 1) onBattery = powerStatus.ACLineStatus == 0;
                powerSaver = (powerStatus.SystemStatusFlag & 1) != 0;
            }

            ReadCpuPowerMhz(out int? maxMhz, out int? curMhz, out int? limMhz);
            ReadPerCoreAndInterrupts(out long[]? coreIdle, out long[]? coreKernelBusy, out long[]? coreUser, out long? dpcIntTicks, out ulong? intCount);
            ReadSystemPerformanceCounters(k32CommitLimit, out long? sysIoBytes, out long? hardFaults, out ulong? contextSwitches);

            return new RawHostSnapshot(
                ts, idle, kernelBusy, user, null, null, targetCpu, controllerCpu,
                coreIdle, coreKernelBusy, coreUser, dpcIntTicks, intCount, contextSwitches,
                memLoad, availMemMb, commitLoad, hardFaults, targetFaults, sysIoBytes, targetIo,
                null, null, null, maxMhz, curMhz, limMhz, onBattery, powerSaver, procCount, threadCount);
        }

        private static long? ReadProcessCpuTicks(nint handle)
        {
            if (!GetProcessTimes(handle, out _, out _, out ulong k, out ulong u)) return null;
            return (long)Math.Min(k + u, (ulong)long.MaxValue);
        }

        private static void ReadTargetProcessCounters(int pid, bool includeDetailed, out long? cpuTicks, out long? pageFaults, out long? ioBytes)
        {
            cpuTicks = null; pageFaults = null; ioBytes = null;
            nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == 0) return;
            try
            {
                cpuTicks = ReadProcessCpuTicks(handle);
                if (!includeDetailed) return;
                if (GetProcessIoCounters(handle, out var io))
                    ioBytes = (long)Math.Min(io.ReadTransferCount + io.WriteTransferCount, (ulong)long.MaxValue);
                if (K32GetProcessMemoryInfo(handle, out var mem, (uint)Marshal.SizeOf<ProcessMemoryCounters>()))
                    pageFaults = mem.PageFaultCount;
            }
            finally { CloseHandle(handle); }
        }

        private static void ReadCpuPowerMhz(out int? maxMhz, out int? curMhz, out int? limMhz)
        {
            maxMhz = null; curMhz = null; limMhz = null;
            int count = Math.Clamp(Environment.ProcessorCount, 1, 512);
            int elemSize = Marshal.SizeOf<ProcessorPowerInformation>();
            int totalBytes = count * elemSize;
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                var pin = GCHandle.Alloc(rented, GCHandleType.Pinned);
                try
                {
                    if (CallNtPowerInformation(PowerProcessorInformationLevel, 0, 0, pin.AddrOfPinnedObject(), (uint)totalBytes) != 0)
                        return;
                    uint sumMax = 0, sumCur = 0, minLim = uint.MaxValue;
                    int valid = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var info = MemoryMarshal.Read<ProcessorPowerInformation>(rented.AsSpan(i * elemSize, elemSize));
                        if (info.MaxMhz == 0) continue;
                        sumMax += info.MaxMhz;
                        sumCur += info.CurrentMhz;
                        if (info.MhzLimit > 0 && info.MhzLimit < minLim) minLim = info.MhzLimit;
                        valid++;
                    }
                    if (valid > 0)
                    {
                        maxMhz = (int)(sumMax / valid);
                        curMhz = (int)(sumCur / valid);
                        limMhz = minLim == uint.MaxValue ? null : (int)minLim;
                    }
                }
                finally { pin.Free(); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        private static void ReadPerCoreAndInterrupts(
            out long[]? coreIdle, out long[]? coreKernelBusy, out long[]? coreUser,
            out long? dpcAndInterruptTicks, out ulong? interruptCount)
        {
            coreIdle = null; coreKernelBusy = null; coreUser = null; dpcAndInterruptTicks = null; interruptCount = null;
            int count = Math.Clamp(Environment.ProcessorCount, 1, 512);
            int elemSize = Marshal.SizeOf<SystemProcessorPerformanceInformation>();
            int totalBytes = count * elemSize;
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                var pin = GCHandle.Alloc(rented, GCHandleType.Pinned);
                try
                {
                    uint status = NtQuerySystemInformation(SystemProcessorPerformanceInformationClass, pin.AddrOfPinnedObject(), (uint)totalBytes, out uint returned);
                    if (status != 0 || returned < elemSize) return;
                    int actual = Math.Min(count, (int)(returned / (uint)elemSize));
                    coreIdle = new long[actual];
                    coreKernelBusy = new long[actual];
                    coreUser = new long[actual];
                    long dpcInt = 0;
                    ulong interrupts = 0;
                    for (int i = 0; i < actual; i++)
                    {
                        var row = MemoryMarshal.Read<SystemProcessorPerformanceInformation>(rented.AsSpan(i * elemSize, elemSize));
                        coreIdle[i] = Math.Max(0L, row.IdleTime);
                        coreKernelBusy[i] = Math.Max(0L, row.KernelTime - row.IdleTime);
                        coreUser[i] = Math.Max(0L, row.UserTime);
                        dpcInt += Math.Max(0L, row.DpcTime) + Math.Max(0L, row.InterruptTime);
                        interrupts += row.InterruptCount;
                    }
                    dpcAndInterruptTicks = dpcInt;
                    interruptCount = interrupts;
                }
                finally { pin.Free(); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        private static void ReadSystemPerformanceCounters(
            ulong expectedCommitLimitPages,
            out long? systemIoBytes, out long? hardPageFaults, out ulong? contextSwitches)
        {
            systemIoBytes = null; hardPageFaults = null; contextSwitches = null;
            byte[] rented = ArrayPool<byte>.Shared.Rent(512);
            try
            {
                var pin = GCHandle.Alloc(rented, GCHandleType.Pinned);
                try
                {
                    uint status = NtQuerySystemInformation(SystemPerformanceInformationClass, pin.AddrOfPinnedObject(), 512, out uint returned);
                    if (status != 0 || returned < 304) return;
                    ReadOnlySpan<byte> buf = rented.AsSpan(0, (int)returned);
                    // Self-validate struct layout against documented K32GetPerformanceInfo.CommitLimit (offset 52).
                    uint commitLimitField = MemoryMarshal.Read<uint>(buf.Slice(52, 4));
                    if (expectedCommitLimitPages > 0 && expectedCommitLimitPages <= uint.MaxValue &&
                        Math.Abs((long)commitLimitField - (long)expectedCommitLimitPages) > 4096)
                    {
                        return;
                    }
                    long ioRead = MemoryMarshal.Read<long>(buf.Slice(8, 8));
                    long ioWrite = MemoryMarshal.Read<long>(buf.Slice(16, 8));
                    uint pageReads = MemoryMarshal.Read<uint>(buf.Slice(80, 4));
                    uint ctxt = MemoryMarshal.Read<uint>(buf.Slice(296, 4));
                    if (ioRead >= 0 && ioWrite >= 0) systemIoBytes = ioRead + ioWrite;
                    hardPageFaults = pageReads;
                    contextSwitches = ctxt;
                }
                finally { pin.Free(); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        public static Dictionary<int, ProcessBaselineEntry>? CaptureProcessBaseline()
        {
            if (!TryQueryProcessBuffer(out byte[]? rented, out int length)) return null;
            try
            {
                var map = new Dictionary<int, ProcessBaselineEntry>(256);
                ReadOnlySpan<byte> buf = rented!.AsSpan(0, length);
                int offset = 0;
                for (int guard = 0; guard < 16384 && offset + 152 <= length; guard++)
                {
                    uint next = MemoryMarshal.Read<uint>(buf.Slice(offset, 4));
                    int pid = (int)MemoryMarshal.Read<nint>(buf.Slice(offset + 0x50, IntPtr.Size));
                    if (pid > 0)
                    {
                        long createTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x20, 8));
                        long userTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x28, 8));
                        long kernelTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x30, 8));
                        uint pageFaults = MemoryMarshal.Read<uint>(buf.Slice(offset + 0x80, 4));
                        map[pid] = new ProcessBaselineEntry(createTime, Math.Max(0L, userTime) + Math.Max(0L, kernelTime), pageFaults);
                    }
                    if (next == 0) break;
                    int nextOffset = offset + (int)next;
                    if (nextOffset <= offset || nextOffset >= length) break;
                    offset = nextOffset;
                }
                return map;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
            finally { ArrayPool<byte>.Shared.Return(rented!); }
        }

        public static IReadOnlyList<ExternalProcessLoad> ComputeTopExternalProcesses(
            Dictionary<int, ProcessBaselineEntry> baseline,
            long totalCapacityTicks,
            double wallSeconds,
            int cores,
            int? excludeTargetPid)
        {
            if (!TryQueryProcessBuffer(out byte[]? rented, out int length)) return [];
            try
            {
                int selfPid = Environment.ProcessId;
                var candidates = new List<ExternalProcessLoad>(16);
                ReadOnlySpan<byte> buf = rented!.AsSpan(0, length);
                int offset = 0;
                for (int guard = 0; guard < 16384 && offset + 152 <= length; guard++)
                {
                    uint next = MemoryMarshal.Read<uint>(buf.Slice(offset, 4));
                    int pid = (int)MemoryMarshal.Read<nint>(buf.Slice(offset + 0x50, IntPtr.Size));
                    int parentPid = (int)MemoryMarshal.Read<nint>(buf.Slice(offset + 0x58, IntPtr.Size));
                    if (pid > 0 && pid != selfPid &&
                        (!excludeTargetPid.HasValue || (pid != excludeTargetPid.Value && parentPid != excludeTargetPid.Value)))
                    {
                        long createTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x20, 8));
                        long userTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x28, 8));
                        long kernelTime = MemoryMarshal.Read<long>(buf.Slice(offset + 0x30, 8));
                        long totalCpu = Math.Max(0L, userTime) + Math.Max(0L, kernelTime);
                        uint pageFaults = MemoryMarshal.Read<uint>(buf.Slice(offset + 0x80, 4));
                        nuint workingSet = MemoryMarshal.Read<nuint>(buf.Slice(offset + 0x90, IntPtr.Size));

                        long deltaCpu = 0;
                        long? deltaFaults = null;
                        if (baseline.TryGetValue(pid, out var prev) && prev.CreateTime == createTime)
                        {
                            deltaCpu = Math.Max(0L, totalCpu - prev.CpuTicks);
                            deltaFaults = pageFaults >= prev.PageFaults ? pageFaults - prev.PageFaults : null;
                        }
                        else if (totalCpu > 0)
                        {
                            // Process started during the benchmark window; cap at total capacity.
                            deltaCpu = Math.Min(totalCpu, totalCapacityTicks);
                            deltaFaults = pageFaults;
                        }

                        double cpuPct = totalCapacityTicks > 0 ? Math.Clamp(deltaCpu * 100.0 / totalCapacityTicks, 0.0, 100.0) : 0.0;
                        double wsMb = (double)workingSet / (1024.0 * 1024.0);
                        if (cpuPct >= 0.5 || wsMb >= 1024.0)
                        {
                            string name = ReadImageBaseName(buf, offset + 0x38);
                            double cpuMs = deltaCpu / 10_000.0;
                            double busyCores = wallSeconds > 0 ? (cpuMs / 1000.0) / wallSeconds : 0.0;
                            candidates.Add(new ExternalProcessLoad(
                                name,
                                pid,
                                Math.Round(cpuPct, 2),
                                Math.Round(Math.Min(busyCores, cores), 2),
                                Math.Round(cpuMs, 1),
                                Math.Round(wsMb, 1),
                                deltaFaults));
                        }
                    }
                    if (next == 0) break;
                    int nextOffset = offset + (int)next;
                    if (nextOffset <= offset || nextOffset >= length) break;
                    offset = nextOffset;
                }

                return candidates
                    .OrderByDescending(c => c.CpuPercentOfHost)
                    .ThenByDescending(c => c.WorkingSetMegabytes)
                    .ThenBy(c => c.ProcessId)
                    .Take(5)
                    .ToArray();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return []; }
            finally { ArrayPool<byte>.Shared.Return(rented!); }
        }

        private static string ReadImageBaseName(ReadOnlySpan<byte> buf, int unicodeStringOffset)
        {
            ushort byteLen = MemoryMarshal.Read<ushort>(buf.Slice(unicodeStringOffset, 2));
            nint ptr = MemoryMarshal.Read<nint>(buf.Slice(unicodeStringOffset + 8, IntPtr.Size));
            if (byteLen == 0 || ptr == 0) return "System";
            int chars = Math.Min(byteLen / 2, 260);
            string raw = Marshal.PtrToStringUni(ptr, chars);
            string file = Path.GetFileName(raw);
            if (string.IsNullOrWhiteSpace(file)) return "unknown";
            return file.Length <= 128 ? file : file[..128];
        }

        private static bool TryQueryProcessBuffer(out byte[]? rented, out int length)
        {
            rented = null;
            length = 0;
            int size = 512 * 1024;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
                var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    uint status = NtQuerySystemInformation(SystemProcessInformationClass, pin.AddrOfPinnedObject(), (uint)buffer.Length, out uint needed);
                    if (status == 0)
                    {
                        rented = buffer;
                        length = (int)Math.Min(needed == 0 ? (uint)buffer.Length : needed, (uint)buffer.Length);
                        return true;
                    }
                    if (status != StatusInfoLengthMismatch)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        return false;
                    }
                    int nextSize = (int)Math.Min(Math.Max((long)needed + 65536, (long)size * 2), 16 * 1024 * 1024);
                    ArrayPool<byte>.Shared.Return(buffer);
                    if (nextSize <= size) return false;
                    size = nextSize;
                }
                finally { pin.Free(); }
            }
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Linux Native Implementation (direct /proc virtual filesystem reads)
    // -------------------------------------------------------------------------
    [SupportedOSPlatform("linux")]
    private static class LinuxNative
    {
        private const int ScClkTck = 2;

        [DllImport("libc", EntryPoint = "sysconf")]
        private static extern long SysConf(int name);

        private static readonly long ClockTicksPerSecond = ResolveClockTicks();

        private static long ResolveClockTicks()
        {
            try
            {
                long hz = SysConf(ScClkTck);
                return hz is > 0 and <= 10000 ? hz : 100;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return 100; }
        }

        public static RawHostSnapshot CaptureSnapshot(int? targetPid, bool includeDetailed)
        {
            long ts = Stopwatch.GetTimestamp();
            ReadProcStat(includeDetailed, out long idle, out long kernelBusy, out long user, out long ioWait, out long steal, out ulong? ctxt, out ulong? intr,
                out long[]? coreIdle, out long[]? coreKernelBusy, out long[]? coreUser);

            long? controllerCpu = ReadProcPidStat(Environment.ProcessId, out _);
            long? targetCpu = null;
            long? targetFaults = null;
            if (targetPid is > 0)
                targetCpu = ReadProcPidStat(targetPid.Value, out targetFaults);

            ReadProcMemInfo(out double? memLoad, out double? availMb, out double? commitLoad);

            if (!includeDetailed)
            {
                return new RawHostSnapshot(
                    ts, idle, kernelBusy, user, ioWait, steal, targetCpu, controllerCpu,
                    coreIdle, coreKernelBusy, coreUser, null, intr, ctxt,
                    memLoad, availMb, commitLoad, null, targetFaults, null, null,
                    null, null, null, null, null, null, null, null, null, null);
            }

            long? hardFaults = ReadProcVmstatMajorFaults();
            long? psiCpu = ReadPsiTotalUs("/proc/pressure/cpu");
            long? psiMem = ReadPsiTotalUs("/proc/pressure/memory");
            long? psiIo = ReadPsiTotalUs("/proc/pressure/io");
            ReadCpuFreq(out int? maxMhz, out int? curMhz);
            int? threadCount = ReadLoadAvgThreadCount();
            double? gpuBusy = ReadLinuxGpuBusyPercent();
            double? diskQueue = ReadLinuxDiskQueueLength();

            return new RawHostSnapshot(
                ts, idle, kernelBusy, user, ioWait, steal, targetCpu, controllerCpu,
                coreIdle, coreKernelBusy, coreUser, null, intr, ctxt,
                memLoad, availMb, commitLoad, hardFaults, targetFaults, null, null,
                psiCpu, psiMem, psiIo, maxMhz, curMhz, null, null, null, null, threadCount,
                gpuBusy, diskQueue);
        }

        private static void ReadProcStat(
            bool includePerCore,
            out long idle, out long kernelBusy, out long user, out long ioWait, out long steal,
            out ulong? contextSwitches, out ulong? interrupts,
            out long[]? coreIdle, out long[]? coreKernelBusy, out long[]? coreUser)
        {
            idle = 0; kernelBusy = 0; user = 0; ioWait = 0; steal = 0;
            contextSwitches = null; interrupts = null;
            coreIdle = null; coreKernelBusy = null; coreUser = null;
            if (!File.Exists("/proc/stat")) return;
            List<long>? cIdle = includePerCore ? new List<long>(Environment.ProcessorCount) : null;
            List<long>? cKernel = includePerCore ? new List<long>(Environment.ProcessorCount) : null;
            List<long>? cUser = includePerCore ? new List<long>(Environment.ProcessorCount) : null;
            foreach (string line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5)
                    {
                        long u = ParseLong(parts, 1);
                        long nice = ParseLong(parts, 2);
                        long sys = ParseLong(parts, 3);
                        long idl = ParseLong(parts, 4);
                        long iow = ParseLong(parts, 5);
                        long irq = ParseLong(parts, 6);
                        long softirq = ParseLong(parts, 7);
                        long st = ParseLong(parts, 8);
                        user = u + nice;
                        kernelBusy = sys + irq + softirq;
                        idle = idl;
                        ioWait = iow;
                        steal = st;
                    }
                }
                else if (includePerCore && line.Length > 3 && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line[3]))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5 && int.TryParse(parts[0].AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int cpuIdx) && cpuIdx is >= 0 and < 512)
                    {
                        while (cIdle!.Count <= cpuIdx) { cIdle.Add(0); cKernel!.Add(0); cUser!.Add(0); }
                        long u = ParseLong(parts, 1) + ParseLong(parts, 2);
                        long k = ParseLong(parts, 3) + ParseLong(parts, 6) + ParseLong(parts, 7);
                        long idl = ParseLong(parts, 4);
                        cIdle[cpuIdx] = idl;
                        cKernel![cpuIdx] = k;
                        cUser![cpuIdx] = u;
                    }
                }
                else if (line.StartsWith("ctxt ", StringComparison.Ordinal))
                {
                    if (ulong.TryParse(line.AsSpan(5).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong v))
                        contextSwitches = v;
                }
                else if (line.StartsWith("intr ", StringComparison.Ordinal))
                {
                    int space = line.IndexOf(' ', 5);
                    ReadOnlySpan<char> token = space > 5 ? line.AsSpan(5, space - 5) : line.AsSpan(5);
                    if (ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong v))
                        interrupts = v;
                }
            }
            if (cIdle is { Count: > 0 })
            {
                coreIdle = cIdle.ToArray();
                coreKernelBusy = cKernel!.ToArray();
                coreUser = cUser!.ToArray();
            }
        }

        private static double? ReadLinuxGpuBusyPercent()
        {
            try
            {
                const string drm = "/sys/class/drm";
                if (!Directory.Exists(drm)) return null;
                double? maxBusy = null;
                foreach (string card in Directory.EnumerateDirectories(drm, "card*"))
                {
                    string busyPath = Path.Combine(card, "device", "gpu_busy_percent");
                    if (!File.Exists(busyPath)) continue;
                    if (double.TryParse(File.ReadAllText(busyPath).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) && double.IsFinite(pct))
                    {
                        double clamped = Math.Clamp(pct, 0.0, 100.0);
                        maxBusy = maxBusy.HasValue ? Math.Max(maxBusy.Value, clamped) : clamped;
                    }
                }
                return maxBusy;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        private static double? ReadLinuxDiskQueueLength()
        {
            try
            {
                if (!File.Exists("/proc/diskstats")) return null;
                long totalInFlight = 0;
                bool any = false;
                foreach (string line in File.ReadLines("/proc/diskstats"))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    // Field 2 is device name; field 11 (0-based) is I/Os currently in progress.
                    if (parts.Length < 12) continue;
                    string dev = parts[2];
                    if (dev.StartsWith("loop", StringComparison.Ordinal) || dev.StartsWith("ram", StringComparison.Ordinal)) continue;
                    if (long.TryParse(parts[11], NumberStyles.None, CultureInfo.InvariantCulture, out long inFlight))
                    {
                        totalInFlight += inFlight;
                        any = true;
                    }
                }
                return any ? totalInFlight : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        private static long? ReadProcPidStat(int pid, out long? majorFaults)
        {
            majorFaults = null;
            string path = $"/proc/{pid}/stat";
            if (!File.Exists(path)) return null;
            try
            {
                string content = File.ReadAllText(path);
                int closeParen = content.LastIndexOf(')');
                if (closeParen < 0 || closeParen + 2 >= content.Length) return null;
                var fields = content[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // After ') ': field 0=state, 9=majflt, 11=utime, 12=stime
                if (fields.Length < 13) return null;
                if (long.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out long mf))
                    majorFaults = mf;
                if (long.TryParse(fields[11], NumberStyles.None, CultureInfo.InvariantCulture, out long ut) &&
                    long.TryParse(fields[12], NumberStyles.None, CultureInfo.InvariantCulture, out long st))
                    return ut + st;
                return null;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        private static void ReadProcMemInfo(out double? memLoadPercent, out double? availMb, out double? swapUsedPercent)
        {
            memLoadPercent = null; availMb = null; swapUsedPercent = null;
            if (!File.Exists("/proc/meminfo")) return;
            long totalKb = -1, availKb = -1, swapTotalKb = -1, swapFreeKb = -1;
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) totalKb = ParseMemKb(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) availKb = ParseMemKb(line);
                else if (line.StartsWith("SwapTotal:", StringComparison.Ordinal)) swapTotalKb = ParseMemKb(line);
                else if (line.StartsWith("SwapFree:", StringComparison.Ordinal)) swapFreeKb = ParseMemKb(line);
                if (totalKb >= 0 && availKb >= 0 && swapTotalKb >= 0 && swapFreeKb >= 0) break;
            }
            if (totalKb > 0 && availKb >= 0)
            {
                availMb = availKb / 1024.0;
                memLoadPercent = Math.Clamp((totalKb - availKb) * 100.0 / totalKb, 0.0, 100.0);
            }
            if (swapTotalKb > 0 && swapFreeKb >= 0)
            {
                swapUsedPercent = Math.Clamp((swapTotalKb - swapFreeKb) * 100.0 / swapTotalKb, 0.0, 100.0);
            }
        }

        private static long ParseMemKb(string line)
        {
            int colon = line.IndexOf(':');
            if (colon < 0) return -1;
            var parts = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : -1;
        }

        private static long? ReadProcVmstatMajorFaults()
        {
            if (!File.Exists("/proc/vmstat")) return null;
            foreach (string line in File.ReadLines("/proc/vmstat"))
            {
                if (line.StartsWith("pgmajfault ", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(11).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long v))
                    return v;
            }
            return null;
        }

        private static long? ReadPsiTotalUs(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    if (!line.StartsWith("some ", StringComparison.Ordinal)) continue;
                    int idx = line.IndexOf("total=", StringComparison.Ordinal);
                    if (idx < 0) continue;
                    if (long.TryParse(line.AsSpan(idx + 6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long totalUs))
                        return totalUs;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            return null;
        }

        private static void ReadCpuFreq(out int? maxMhz, out int? curMhz)
        {
            maxMhz = ReadKhzAsMhz("/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq");
            curMhz = ReadKhzAsMhz("/sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq");
        }

        private static int? ReadKhzAsMhz(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                string raw = File.ReadAllText(path).Trim();
                return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long khz) && khz > 0
                    ? (int)(khz / 1000) : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        private static int? ReadLoadAvgThreadCount()
        {
            if (!File.Exists("/proc/loadavg")) return null;
            try
            {
                var parts = File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                {
                    int slash = parts[3].IndexOf('/');
                    if (slash > 0 && int.TryParse(parts[3].AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int threads))
                        return threads;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            return null;
        }

        public static Dictionary<int, ProcessBaselineEntry>? CaptureProcessBaseline()
        {
            try
            {
                var map = new Dictionary<int, ProcessBaselineEntry>(128);
                int scanned = 0;
                foreach (string dir in Directory.EnumerateDirectories("/proc"))
                {
                    string name = Path.GetFileName(dir);
                    if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;
                    if (++scanned > 512) break;
                    if (TryReadLinuxProcessRow(pid, out long startTicks, out long cpuTicks, out uint majflt, out _))
                        map[pid] = new ProcessBaselineEntry(startTicks, cpuTicks, majflt);
                }
                return map;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        public static IReadOnlyList<ExternalProcessLoad> ComputeTopExternalProcesses(
            Dictionary<int, ProcessBaselineEntry> baseline,
            long totalCapacityTicks,
            double wallSeconds,
            int cores,
            int? excludeTargetPid)
        {
            try
            {
                int selfPid = Environment.ProcessId;
                var candidates = new List<ExternalProcessLoad>(16);
                int scanned = 0;
                foreach (string dir in Directory.EnumerateDirectories("/proc"))
                {
                    string seg = Path.GetFileName(dir);
                    if (!int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;
                    if (++scanned > 512) break;
                    if (pid == selfPid || (excludeTargetPid.HasValue && pid == excludeTargetPid.Value)) continue;
                    if (!TryReadLinuxProcessRow(pid, out long startTicks, out long cpuTicks, out uint majflt, out long rssPages)) continue;
                    long deltaCpu = baseline.TryGetValue(pid, out var prev) && prev.CreateTime == startTicks
                        ? Math.Max(0L, cpuTicks - prev.CpuTicks)
                        : Math.Min(cpuTicks, totalCapacityTicks);
                    long? deltaFaults = baseline.TryGetValue(pid, out var prev2) && prev2.CreateTime == startTicks && majflt >= prev2.PageFaults
                        ? majflt - prev2.PageFaults : null;
                    double cpuPct = totalCapacityTicks > 0 ? Math.Clamp(deltaCpu * 100.0 / totalCapacityTicks, 0.0, 100.0) : 0.0;
                    double wsMb = rssPages * (Environment.SystemPageSize / (1024.0 * 1024.0));
                    if (cpuPct < 0.5 && wsMb < 1024.0) continue;
                    string procName = TryReadComm(pid);
                    double cpuMs = deltaCpu * 1000.0 / ClockTicksPerSecond;
                    double busyCores = wallSeconds > 0 ? (cpuMs / 1000.0) / wallSeconds : 0.0;
                    candidates.Add(new ExternalProcessLoad(
                        procName,
                        pid,
                        Math.Round(cpuPct, 2),
                        Math.Round(Math.Min(busyCores, cores), 2),
                        Math.Round(cpuMs, 1),
                        Math.Round(wsMb, 1),
                        deltaFaults));
                }
                return candidates
                    .OrderByDescending(c => c.CpuPercentOfHost)
                    .ThenByDescending(c => c.WorkingSetMegabytes)
                    .ThenBy(c => c.ProcessId)
                    .Take(5)
                    .ToArray();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return []; }
        }

        private static bool TryReadLinuxProcessRow(int pid, out long startTicks, out long cpuTicks, out uint majorFaults, out long rssPages)
        {
            startTicks = 0; cpuTicks = 0; majorFaults = 0; rssPages = 0;
            try
            {
                string content = File.ReadAllText($"/proc/{pid}/stat");
                int closeParen = content.LastIndexOf(')');
                if (closeParen < 0 || closeParen + 2 >= content.Length) return false;
                var fields = content[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // field 9=majflt, 11=utime, 12=stime, 19=starttime, 21=rss
                if (fields.Length < 22) return false;
                if (!long.TryParse(fields[11], NumberStyles.None, CultureInfo.InvariantCulture, out long ut)) return false;
                if (!long.TryParse(fields[12], NumberStyles.None, CultureInfo.InvariantCulture, out long st)) return false;
                if (!long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out startTicks)) return false;
                _ = uint.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out majorFaults);
                _ = long.TryParse(fields[21], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out rssPages);
                cpuTicks = ut + st;
                return true;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        }

        private static string TryReadComm(int pid)
        {
            try
            {
                string comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
                return string.IsNullOrWhiteSpace(comm) ? "unknown" : comm.Length <= 128 ? comm : comm[..128];
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return "unknown"; }
        }

        private static long ParseLong(string[] parts, int index) =>
            index < parts.Length && long.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : 0;
    }
}

/// <summary>
/// Non-restrictive Windows Job Object purely for zero-overhead CPU/IO/page-fault accounting across
/// multi-process benchmark runners (such as BenchmarkDotNet and its child build/worker launches).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class BenchmarkAccountingJob : IDisposable
{
    private const int JobObjectBasicAndIoAccountingInformationClass = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAndIoAccounting
    {
        public BasicAccounting Basic;
        public IoCounters Io;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out BasicAndIoAccounting data, uint length, nint returnLength);

    private readonly SafeFileHandle handle;
    private readonly int rootPid;

    private BenchmarkAccountingJob(SafeFileHandle handle, int rootPid)
    {
        this.handle = handle;
        this.rootPid = rootPid;
    }

    public static BenchmarkAccountingJob? TryAttach(Process process)
    {
        try
        {
            var job = CreateJobObject(0, null);
            if (job.IsInvalid) { job.Dispose(); return null; }
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }
            return new BenchmarkAccountingJob(job, process.Id);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public ExternalProcessTreeAccounting? ReadAccounting()
    {
        try
        {
            if (!QueryInformationJobObject(handle, JobObjectBasicAndIoAccountingInformationClass,
                out var info, (uint)Marshal.SizeOf<BasicAndIoAccounting>(), 0))
            {
                return null;
            }
            long cpuTicks = Math.Max(0L, info.Basic.TotalUserTime) + Math.Max(0L, info.Basic.TotalKernelTime);
            long ioBytes = (long)Math.Min(info.Io.ReadTransferCount + info.Io.WriteTransferCount, (ulong)long.MaxValue);
            return new ExternalProcessTreeAccounting(cpuTicks, ioBytes, info.Basic.TotalPageFaultCount, rootPid);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public void Dispose() => handle.Dispose();
}

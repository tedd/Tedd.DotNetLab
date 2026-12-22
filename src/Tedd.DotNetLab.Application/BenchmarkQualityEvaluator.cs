using System.Globalization;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public static class BenchmarkQualityEvaluator
{
    public const string Version = "benchmark-quality/v1";

    public static TimingNoiseMetrics ComputeTimingMetrics(
        IReadOnlyList<Measurement> measurements,
        bool isIndividualLatency = false)
    {
        if (measurements.Count == 0)
            return new TimingNoiseMetrics(0, null, null, null, null, 0, null, null, 0, 0, 0, 0, null, null);

        int gen0 = 0, gen1 = 0, gen2 = 0, migrations = 0;
        bool? warmupConverged = null;
        var preemptionRatios = new List<double>();
        foreach (var m in measurements)
        {
            if (m.WarmupSettlement is { } ws)
                warmupConverged = warmupConverged.HasValue ? (warmupConverged.Value && ws.Settled) : ws.Settled;
            if (m.Telemetry is { } t)
            {
                gen0 += Math.Max(0, t.Gen0Collections);
                gen1 += Math.Max(0, t.Gen1Collections);
                gen2 += Math.Max(0, t.Gen2Collections);
                if (t.ThreadCpuNanoseconds is >= 0 && m.ElapsedNanoseconds > 0 && m.StartThreadId == m.EndThreadId)
                {
                    double ratio = Math.Clamp(1.0 - (t.ThreadCpuNanoseconds.Value / m.ElapsedNanoseconds), 0.0, 1.0);
                    preemptionRatios.Add(ratio);
                }
            }
            if (m.StartThreadId != m.EndThreadId && m.ThreadAllocationBytes.HasValue)
                migrations++;
        }

        if (isIndividualLatency && measurements.Count == 1 && measurements[0].IndividualLatencies is { ElapsedTicks.Count: > 0 } vec)
        {
            double[] vals = new double[vec.ElapsedTicks.Count];
            double scale = 1e9 / Math.Max(1L, vec.Frequency);
            for (int i = 0; i < vals.Length; i++) vals[i] = vec.ElapsedTicks[i] * scale;
            ComputeSeriesStats(vals, out double? cv, out int outliers, out double? drift);
            return new TimingNoiseMetrics(
                vals.Length,
                Round4(cv),
                null,
                null,
                preemptionRatios.Count > 0 ? Round4(preemptionRatios.Average()) : null,
                outliers,
                vals.Length > 0 ? Round4((double)outliers / vals.Length) : null,
                Round4(drift),
                gen0, gen1, gen2, migrations, null, null);
        }

        // Group by variant so real baseline-vs-candidate speedups are never treated as timing noise.
        double? worstCv = null;
        double? worstCycleCv = null;
        double? worstGap = null;
        double? worstDrift = null;
        int totalOutliers = 0;
        int totalSamples = 0;

        foreach (var group in measurements.GroupBy(m => m.Variant, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            totalSamples += items.Length;
            double[] wall = items.Select(m => m.NanosecondsPerOperation).Where(v => double.IsFinite(v) && v > 0).ToArray();
            ComputeSeriesStats(wall, out double? cv, out int outliers, out double? drift);
            totalOutliers += outliers;
            if (cv.HasValue && (!worstCv.HasValue || cv.Value > worstCv.Value)) worstCv = cv;
            if (drift.HasValue && (!worstDrift.HasValue || Math.Abs(drift.Value - 1.0) > Math.Abs(worstDrift.Value - 1.0)))
                worstDrift = drift;

            double[] cycles = items
                .Where(m => m.Telemetry?.ThreadCpuCycles is > 0 && m.CompletedOperations > 0)
                .Select(m => (double)m.Telemetry!.ThreadCpuCycles!.Value / m.CompletedOperations)
                .ToArray();
            if (cycles.Length == wall.Length && cycles.Length >= 3)
            {
                ComputeSeriesStats(cycles, out double? cycleCv, out _, out _);
                if (cycleCv.HasValue)
                {
                    if (!worstCycleCv.HasValue || cycleCv.Value > worstCycleCv.Value) worstCycleCv = cycleCv;
                    if (cv.HasValue)
                    {
                        double gap = Math.Max(0.0, cv.Value - cycleCv.Value);
                        if (!worstGap.HasValue || gap > worstGap.Value) worstGap = gap;
                    }
                }
            }
        }

        return new TimingNoiseMetrics(
            totalSamples,
            Round4(worstCv),
            Round4(worstCycleCv),
            Round4(worstGap),
            preemptionRatios.Count > 0 ? Round4(preemptionRatios.Average()) : null,
            totalOutliers,
            totalSamples > 0 ? Round4((double)totalOutliers / totalSamples) : null,
            Round4(worstDrift),
            gen0, gen1, gen2, migrations, null, warmupConverged);
    }

    public static TimingNoiseMetrics ComputeTimingMetrics(
        LiveBenchmarkSession? session,
        LiveBenchmarkSummary? summary)
    {
        if (session is null)
            return new TimingNoiseMetrics(0, null, null, null, null, 0, null, null, 0, 0, 0, 0, null, null);

        var actual = session.Iterations.Where(i => i.Phase == "actual").Select(i => i.Measurement).ToArray();
        var baseMetrics = ComputeTimingMetrics(actual);
        int migrations = actual.Count(m => m.StartThreadId != m.EndThreadId);

        double? cv = summary?.CoefficientOfVariation ?? baseMetrics.CoefficientOfVariation;
        double? gap = cv.HasValue && baseMetrics.CpuCycleCoefficientOfVariation.HasValue
            ? Math.Max(0.0, cv.Value - baseMetrics.CpuCycleCoefficientOfVariation.Value)
            : baseMetrics.WallVsCycleCvGap;

        return baseMetrics with
        {
            CoefficientOfVariation = Round4(cv),
            WallVsCycleCvGap = Round4(gap),
            DriftRatio = Round4(summary?.DriftRatio ?? baseMetrics.DriftRatio),
            ThreadMigrations = migrations,
            TimerFloorFraction = Round4(summary?.TimerFloorFraction),
            WarmupConverged = session.WarmupConverged
        };
    }

    public static TimingNoiseMetrics ComputeTimingMetrics(
        IReadOnlyList<(LiveBenchmarkSession? Session, LiveBenchmarkSummary? Summary)> batch)
    {
        if (batch.Count == 0)
            return new TimingNoiseMetrics(0, null, null, null, null, 0, null, null, 0, 0, 0, 0, null, null);

        int totalSamples = 0, totalOutliers = 0, gen0 = 0, gen1 = 0, gen2 = 0, migrations = 0;
        double? worstCv = null, worstCycleCv = null, worstGap = null, worstPreemption = null, worstDrift = null, worstFloor = null;
        bool? allWarmupConverged = null;

        foreach (var (session, summary) in batch)
        {
            if (session is null) continue;
            var item = ComputeTimingMetrics(session, summary);
            totalSamples += item.SampleCount;
            totalOutliers += item.OutlierCount;
            gen0 += item.Gen0Collections;
            gen1 += item.Gen1Collections;
            gen2 += item.Gen2Collections;
            migrations += item.ThreadMigrations;
            if (item.CoefficientOfVariation.HasValue && (!worstCv.HasValue || item.CoefficientOfVariation > worstCv))
                worstCv = item.CoefficientOfVariation;
            if (item.CpuCycleCoefficientOfVariation.HasValue && (!worstCycleCv.HasValue || item.CpuCycleCoefficientOfVariation > worstCycleCv))
                worstCycleCv = item.CpuCycleCoefficientOfVariation;
            if (item.WallVsCycleCvGap.HasValue && (!worstGap.HasValue || item.WallVsCycleCvGap > worstGap))
                worstGap = item.WallVsCycleCvGap;
            if (item.ThreadPreemptionRatio.HasValue && (!worstPreemption.HasValue || item.ThreadPreemptionRatio > worstPreemption))
                worstPreemption = item.ThreadPreemptionRatio;
            if (item.DriftRatio.HasValue && (!worstDrift.HasValue || Math.Abs(item.DriftRatio.Value - 1.0) > Math.Abs(worstDrift.Value - 1.0)))
                worstDrift = item.DriftRatio;
            if (item.TimerFloorFraction.HasValue && (!worstFloor.HasValue || item.TimerFloorFraction > worstFloor))
                worstFloor = item.TimerFloorFraction;
            if (item.WarmupConverged.HasValue)
                allWarmupConverged = allWarmupConverged.HasValue ? (allWarmupConverged.Value && item.WarmupConverged.Value) : item.WarmupConverged.Value;
        }

        return new TimingNoiseMetrics(
            totalSamples,
            Round4(worstCv),
            Round4(worstCycleCv),
            Round4(worstGap),
            Round4(worstPreemption),
            totalOutliers,
            totalSamples > 0 ? Round4((double)totalOutliers / totalSamples) : null,
            Round4(worstDrift),
            gen0, gen1, gen2, migrations,
            Round4(worstFloor),
            allWarmupConverged);
    }

    public static TimingNoiseMetrics ComputeTimingMetrics(IReadOnlyList<BenchmarkDotNetReport> reports)
    {
        int totalSamples = 0, gen0 = 0, gen1 = 0, gen2 = 0;
        double? worstCv = null;
        foreach (var report in reports)
        {
            foreach (var row in report.Benchmarks)
            {
                totalSamples += row.Samples;
                gen0 += (int)Math.Min(int.MaxValue, Math.Max(0L, row.Gen0Collections ?? 0L));
                gen1 += (int)Math.Min(int.MaxValue, Math.Max(0L, row.Gen1Collections ?? 0L));
                gen2 += (int)Math.Min(int.MaxValue, Math.Max(0L, row.Gen2Collections ?? 0L));
                if (row.Samples >= 2 && row.MeanNanoseconds > 0 &&
                    double.IsFinite(row.StandardDeviationNanoseconds) && row.StandardDeviationNanoseconds >= 0)
                {
                    double cv = row.StandardDeviationNanoseconds / row.MeanNanoseconds;
                    if (!worstCv.HasValue || cv > worstCv.Value) worstCv = cv;
                }
            }
        }
        return new TimingNoiseMetrics(totalSamples, Round4(worstCv), null, null, null, 0, null, null, gen0, gen1, gen2, 0, null, null);
    }

    public static BenchmarkQualityReport Evaluate(
        string operationId,
        string? resultId,
        string operationKind,
        BenchmarkLoadMode expectedLoad,
        HostResourceDelta host,
        TimingNoiseMetrics timing,
        CoordinationEvidence coordination,
        IReadOnlyList<ExternalProcessLoad> topExternalProcesses,
        MonitorOverheadEvidence overhead,
        bool isIndividualLatency = false,
        QuietGateEvidence? quietGate = null)
    {
        var causes = new List<NoiseCause>();
        int hostPenalty = 0;
        int timingPenalty = 0;
        bool hasCritical = false;
        bool quiet = expectedLoad == BenchmarkLoadMode.Quiet;

        void AddCause(string code, string severity, int penalty, bool isHost, string measured, string? threshold, string explanation, string recommendation)
        {
            causes.Add(new NoiseCause(code, severity, penalty, measured, threshold, explanation, recommendation));
            if (isHost) hostPenalty += penalty;
            else timingPenalty += penalty;
            if (severity == "critical") hasCritical = true;
        }

        string topProcHint = topExternalProcesses.Count > 0
            ? $" Top external consumers: {string.Join(", ", topExternalProcesses.Take(3).Select(p => $"{p.Name} ({p.CpuPercentOfHost:F1}% host CPU / {p.BusyCores:F1} cores)")) }."
            : "";

        // 1. Concurrent DotNetLab overlap
        if (coordination.ConcurrentDotNetLabOverlap)
        {
            if (quiet)
            {
                AddCause(
                    "concurrent_dotnetlab_overlap", "critical", 40, isHost: true,
                    "Another uncoordinated DotNetLab run overlapped this quiet benchmark",
                    "0 concurrent DotNetLab runs",
                    "An explicit allow_concurrent DotNetLab run executed while this quiet benchmark was running, risking direct CPU/cache/memory cross-talk.",
                    "Re-run this benchmark after concurrent DotNetLab sessions complete.");
            }
            else
            {
                AddCause(
                    "concurrent_dotnetlab_activity", "info", 0, isHost: true,
                    "Concurrent DotNetLab run overlapped under_load execution",
                    null,
                    "Another DotNetLab run was active concurrently while expected_load=under_load.",
                    "Expected when intentionally testing concurrent workloads; verify this matches your test scenario.");
            }
        }
        else if (coordination.Mode == "concurrent")
        {
            AddCause(
                "coordination_concurrent_mode", "info", 0, isHost: true,
                "allow_concurrent=true (uncoordinated)",
                null,
                "This run opted out of exclusive machine-wide DotNetLab serialization.",
                "Use default exclusive coordination for clean isolated measurements.");
        }

        // 2. External Host CPU Load
        double? observedExtCpu = host.ExternalCpuPercent;
        double? observedPeakExt = host.PeakExternalCpuPercent ?? host.ExternalCpuPercent;
        double? effectiveExtCpu = null;
        if (observedExtCpu.HasValue)
        {
            effectiveExtCpu = observedPeakExt.HasValue
                ? Math.Max(observedExtCpu.Value, observedPeakExt.Value * 0.75)
                : observedExtCpu.Value;
        }
        else if (!host.TargetCpuAttributed && host.SystemCpuPercent.HasValue)
        {
            // Conservative allowance for 1 logical core belonging to an unattributed benchmark process.
            double singleCorePct = 100.0 / Math.Max(1, host.LogicalProcessorCount);
            double est = Math.Max(0.0, host.SystemCpuPercent.Value - singleCorePct * 1.15);
            if (est >= 12.0) effectiveExtCpu = est;
        }

        if (effectiveExtCpu.HasValue)
        {
            string extDesc = host.ExternalCpuPercent.HasValue
                ? $"{host.ExternalCpuPercent.Value:F1}% avg" +
                  (host.PeakExternalCpuPercent.HasValue && host.PeakExternalCpuPercent.Value > host.ExternalCpuPercent.Value + 5
                      ? $" / {host.PeakExternalCpuPercent.Value:F1}% peak" : "") +
                  (host.ExternalBusyCores.HasValue ? $" ({host.ExternalBusyCores.Value:F1}/{host.LogicalProcessorCount} cores)" : "")
                : $"{host.SystemCpuPercent!.Value:F1}% total host CPU (estimated >{effectiveExtCpu.Value:F1}% external)";

            if (quiet)
            {
                if (effectiveExtCpu.Value > 5.0)
                {
                    int penalty = effectiveExtCpu.Value switch
                    {
                        <= 15.0 => (int)Math.Round((effectiveExtCpu.Value - 5.0) * 1.0),
                        <= 35.0 => 10 + (int)Math.Round((effectiveExtCpu.Value - 15.0) * 0.9),
                        <= 65.0 => 28 + (int)Math.Round((effectiveExtCpu.Value - 35.0) * 0.56),
                        _ => 45 + (int)Math.Min(5, Math.Round((effectiveExtCpu.Value - 65.0) * 0.15))
                    };
                    string severity = effectiveExtCpu.Value >= 60.0 ? "critical"
                        : effectiveExtCpu.Value >= 30.0 ? "high"
                        : effectiveExtCpu.Value >= 15.0 ? "medium" : "low";
                    AddCause(
                        "external_cpu_load", severity, Math.Clamp(penalty, 1, 50), isHost: true,
                        extDesc, "<= 5% external host CPU",
                        $"Other processes consumed significant CPU during this quiet benchmark, contending for execution cores, shared LLC cache, and memory bandwidth.{topProcHint}",
                        "Wait for background CPU activity to subside (check lab.discover action=host_status) and re-run.");
                }
            }
            else
            {
                if (effectiveExtCpu.Value >= 5.0)
                {
                    AddCause(
                        "expected_host_load_observed", "info", 0, isHost: true,
                        extDesc, "expected_load=under_load",
                        $"Observed external host CPU load as expected for an under_load benchmark.{topProcHint}",
                        "Retain observed external CPU alongside timing metrics when comparing under-load runs.");
                }
                else if ((host.MemoryLoadPercent ?? 0) < 75.0 && (host.SystemIoMegabytesPerSecond ?? 0) < 20.0)
                {
                    AddCause(
                        "low_host_load_observed", "info", 0, isHost: true,
                        extDesc, "expected_load=under_load",
                        "Run was declared expected_load=under_load, but the host appeared mostly idle during measurement.",
                        "Verify your external load generator was running if you intended to benchmark under contention.");
                }
            }
        }

        // 3. Hypervisor / VM CPU steal (Linux VMs/WSL/CI)
        if (host.SystemStealPercent is > 2.0)
        {
            int penalty = quiet
                ? Math.Clamp((int)Math.Round(host.SystemStealPercent.Value * 2.5), 4, 30)
                : Math.Clamp((int)Math.Round(host.SystemStealPercent.Value * 0.8), 0, 12);
            string severity = host.SystemStealPercent.Value >= 15.0 ? "high" : host.SystemStealPercent.Value >= 5.0 ? "medium" : "low";
            AddCause(
                "vm_cpu_steal", severity, penalty, isHost: true,
                $"{host.SystemStealPercent.Value:F1}% hypervisor CPU steal", "<= 2%",
                "The hypervisor preempted virtual CPUs for other host guests during the benchmark.",
                "Re-run during lower host contention or use dedicated/bare-metal hardware for tight comparisons.");
        }

        // 4. CPU frequency throttling / Power Saver / Battery
        if (host.PowerSaverActive == true)
        {
            AddCause(
                "power_saver_active", "high", 20, isHost: true,
                "OS Power Saver / Battery Saver enabled", "AC / Balanced or High Performance",
                "Operating system power saver throttles CPU boost clocks and aggressive idle states, inflating and destabilizing timings.",
                "Disable Power Saver / plug into AC power and re-run.");
        }
        else if (host.OnBattery == true)
        {
            AddCause(
                "on_battery_power", "low", 8, isHost: true,
                "Running on battery power", "AC power",
                "Battery power plans commonly cap CPU turbo frequency and increase frequency-scaling variance.",
                "Connect AC power for repeatable benchmark comparisons.");
        }

        if (host.CpuThrottled == true && host.PowerSaverActive != true && host.CpuMaxMhz is > 0 && host.CpuLimitMhz is > 0)
        {
            double ratio = (double)host.CpuLimitMhz.Value / host.CpuMaxMhz.Value;
            int penalty = Math.Clamp((int)Math.Round((1.0 - ratio) * 60.0), 8, 25);
            string severity = ratio < 0.75 ? "high" : "medium";
            AddCause(
                "cpu_throttling", severity, penalty, isHost: true,
                $"CPU limit {host.CpuLimitMhz.Value} MHz vs max {host.CpuMaxMhz.Value} MHz ({ratio * 100:F0}%)", ">= 90% of max MHz",
                "CPU clock frequency limit was reduced below nominal maximum (thermal or power throttling).",
                "Allow the machine to cool or check power/thermal limits before re-running.");
        }

        // 5. Hard page faults (disk paging) & Memory pressure
        if (host.HardPageFaultsDelta is > 50)
        {
            int penalty = Math.Clamp((int)Math.Round(Math.Log10(host.HardPageFaultsDelta.Value) * 9.0), 8, 25);
            string severity = host.HardPageFaultsDelta.Value >= 1000 ? "high" : "medium";
            AddCause(
                "hard_page_faults", severity, penalty, isHost: true,
                $"{host.HardPageFaultsDelta.Value} system hard page faults", "<= 50 hard page faults",
                "Disk-backed page faults occurred during the benchmark, causing severe millisecond-scale latency stalls.",
                "Ensure working sets fit in RAM, warm data before timing, and close memory-heavy background apps.");
        }

        if (host.MemoryLoadPercent is >= 88.0 || host.AvailableMemoryMegabytes is < 512.0)
        {
            string memDesc = $"{host.MemoryLoadPercent?.ToString("F1", CultureInfo.InvariantCulture) ?? "?"}% RAM used" +
                (host.AvailableMemoryMegabytes.HasValue ? $" ({host.AvailableMemoryMegabytes.Value:F0} MiB free)" : "");
            if (quiet)
            {
                int penalty = host.MemoryLoadPercent is >= 95.0 || host.AvailableMemoryMegabytes is < 256.0 ? 15 : 8;
                AddCause(
                    "memory_pressure", penalty >= 15 ? "high" : "medium", penalty, isHost: true,
                    memDesc, "< 88% RAM used and >= 512 MiB free",
                    $"High host memory pressure increases OS page reclamation, file-cache eviction, and GC pauses.{topProcHint}",
                    "Free host memory before running clean benchmarks.");
            }
            else
            {
                AddCause(
                    "memory_pressure_under_load", "info", 0, isHost: true,
                    memDesc, "expected_load=under_load",
                    "High host memory pressure observed during under_load test.",
                    "Note memory pressure level when interpreting allocation and GC latency results.");
            }
        }

        // 6. DPC/Interrupt storm & Disk I/O contention
        if (host.DpcAndInterruptCpuPercent is > 5.0)
        {
            int penalty = Math.Clamp((int)Math.Round((host.DpcAndInterruptCpuPercent.Value - 5.0) * 1.5), 5, 20);
            AddCause(
                "dpc_interrupt_storm", host.DpcAndInterruptCpuPercent.Value >= 15.0 ? "high" : "medium", penalty, isHost: true,
                $"{host.DpcAndInterruptCpuPercent.Value:F1}% DPC/interrupt CPU", "<= 5%",
                "Elevated kernel DPC/hardware interrupt activity interrupted CPU execution.",
                "Check network/storage/driver activity and re-run when kernel interrupt overhead drops.");
        }

        double externalIoMbSec = host.SystemIoMegabytesPerSecond.HasValue
            ? Math.Max(0.0, host.SystemIoMegabytesPerSecond.Value - (host.TargetIoMegabytesPerSecond ?? 0.0))
            : 0.0;
        if (quiet && (externalIoMbSec > 100.0 || host.PsiIoStallPercent is > 10.0 || host.DiskQueueLength is > 4.0))
        {
            int penalty = externalIoMbSec > 300.0 || host.PsiIoStallPercent is > 25.0 || host.DiskQueueLength is > 12.0 ? 15 : 8;
            string ioMeasured = host.PsiIoStallPercent is > 10.0
                ? $"PSI I/O stall {host.PsiIoStallPercent.Value:F1}%"
                : host.DiskQueueLength is > 4.0
                    ? $"Disk queue depth {host.DiskQueueLength.Value:F1}"
                    : $"{externalIoMbSec:F1} MiB/s external system I/O";
            AddCause(
                "disk_io_contention", penalty >= 15 ? "medium" : "low", penalty, isHost: true,
                ioMeasured, "<= 100 MiB/s external I/O",
                "Heavy background disk/file I/O occurred during the run (e.g., AV scan, indexing, or builds).",
                "Wait for background disk activity to settle before re-running.");
        }

        if (quiet && host.GpuBusyPercent is > 50.0)
        {
            int penalty = host.GpuBusyPercent.Value >= 80.0 ? 12 : 6;
            AddCause(
                "gpu_contention", penalty >= 12 ? "medium" : "low", penalty, isHost: true,
                $"{host.GpuBusyPercent.Value:F1}% GPU utilization", "<= 50% GPU utilization",
                "Elevated GPU utilization was observed during a quiet run, which can perturb frame-pacing, Vulkan/DirectX, or shared thermal/power headroom.",
                "Close competing GPU workloads before running frame-pacing or graphics captures.");
        }

        // 7. Controller self-overhead
        if (host.ControllerCpuPercent is > 5.0)
        {
            int penalty = Math.Clamp((int)Math.Round((host.ControllerCpuPercent.Value - 5.0) * 1.0), 4, 15);
            AddCause(
                "controller_overhead", "medium", penalty, isHost: true,
                $"{host.ControllerCpuPercent.Value:F1}% host CPU used by DotNetLab controller", "<= 5%",
                "The DotNetLab controller process itself consumed elevated CPU during this operation (for example, concurrent workspace activity or heavy capture orchestration).",
                "Avoid overlapping controller queries/admin tasks during quiet measurements.");
        }

        // 8. Benchmark-internal timing variability (CV)
        if (!isIndividualLatency && timing.CoefficientOfVariation.HasValue && timing.SampleCount >= 3)
        {
            double cv = timing.CoefficientOfVariation.Value;
            double freeThreshold = quiet ? 0.03 : 0.12;
            if (cv > freeThreshold)
            {
                int penalty;
                if (quiet)
                {
                    penalty = cv switch
                    {
                        <= 0.08 => (int)Math.Round((cv - 0.03) * 200.0),
                        <= 0.20 => 10 + (int)Math.Round((cv - 0.08) * 125.0),
                        _ => 25 + (int)Math.Min(10, Math.Round((cv - 0.20) * 50.0))
                    };
                }
                else
                {
                    penalty = cv switch
                    {
                        <= 0.30 => (int)Math.Round((cv - 0.12) * 83.0),
                        _ => 15 + (int)Math.Min(10, Math.Round((cv - 0.30) * 35.0))
                    };
                }
                penalty = Math.Clamp(penalty, 1, quiet ? 35 : 25);
                string severity = (quiet && cv >= 0.25) || (!quiet && cv >= 0.45) ? "critical"
                    : (quiet && cv >= 0.12) || (!quiet && cv >= 0.25) ? "high"
                    : "medium";
                AddCause(
                    "high_timing_variability", severity, penalty, isHost: false,
                    $"CV {cv * 100:F1}% across {timing.SampleCount} samples",
                    quiet ? "<= 3% (acceptable <= 8%)" : "<= 12% under load",
                    "High iteration-to-iteration timing spread widens confidence intervals and can mask real speedups or regressions.",
                    "Increase warmup/operations_per_run or re-run when host contention is lower.");
            }
        }

        // 9. Thread CPU preemption / Wall-vs-Cycle CV gap (smoking gun of scheduler interference!)
        if (timing.ThreadPreemptionRatio is > 0.10)
        {
            double p = timing.ThreadPreemptionRatio.Value;
            int penalty = quiet ? Math.Clamp((int)Math.Round((p - 0.10) * 60.0), 5, 25) : 0;
            AddCause(
                "cpu_preemption", quiet ? (p >= 0.30 ? "high" : "medium") : "info", penalty, isHost: false,
                $"{p * 100:F1}% off-CPU/preempted wall time", "<= 10%",
                "Measured wall time substantially exceeded executing-thread CPU time, indicating OS thread preemption or blocking.",
                quiet ? "Re-run on a quieter host or inspect cpu.thread_ns_per_operation alongside wall time."
                      : "Expected under CPU saturation; compare both wall time and thread CPU time.");
        }
        else if (timing.WallVsCycleCvGap is > 0.05)
        {
            double gap = timing.WallVsCycleCvGap.Value;
            int penalty = quiet ? Math.Clamp((int)Math.Round((gap - 0.05) * 140.0), 4, 20) : 0;
            AddCause(
                "cpu_preemption_or_clock_jitter", quiet ? (gap >= 0.15 ? "high" : "medium") : "info", penalty, isHost: false,
                $"Wall CV exceeds CPU-cycle CV by {gap * 100:F1} pp (wall {timing.CoefficientOfVariation!.Value * 100:F1}% vs cycles {timing.CpuCycleCoefficientOfVariation!.Value * 100:F1}%)",
                "<= 5 pp gap",
                "Wall-clock jitter was much larger than executing-thread CPU cycle jitter, proving external OS scheduling preemption or CPU frequency scaling affected wall time.",
                quiet ? "Re-run when host is quieter; also consider cpu.thread_cycles_per_operation for pure CPU work."
                      : "Scheduler preemption observed under load; cpu.thread_cycles_per_operation isolates work from scheduling delay.");
        }

        // 10. Timing outliers (MAD modified Z-score > 3.5)
        if (!isIndividualLatency && timing.SampleCount >= 6 && timing.OutlierCount > 0 && (timing.OutlierFraction ?? 0) > 0.05)
        {
            int penalty = Math.Clamp(timing.OutlierCount * (quiet ? 5 : 3), 3, quiet ? 15 : 8);
            AddCause(
                "timing_outliers", penalty >= 10 ? "medium" : "low", penalty, isHost: false,
                $"{timing.OutlierCount} outlier sample(s) out of {timing.SampleCount} ({timing.OutlierFraction!.Value * 100:F1}%)",
                "<= 5% outliers",
                "Isolated extreme timing spikes skewed batch means, typically from transient background bursts, JIT tier-up, or GC pauses.",
                "Inspect median vs mean and re-run if small effect sizes are being evaluated.");
        }

        // 11. Monotonic drift
        if (!isIndividualLatency && timing.DriftRatio.HasValue && Math.Abs(timing.DriftRatio.Value - 1.0) > 0.05)
        {
            double diff = Math.Abs(timing.DriftRatio.Value - 1.0);
            int penalty = Math.Clamp((int)Math.Round((diff - 0.05) * 100.0), 4, 15);
            AddCause(
                "measurement_drift", diff >= 0.15 ? "high" : "medium", penalty, isHost: false,
                $"Drift ratio {timing.DriftRatio.Value:F3} ({(timing.DriftRatio.Value - 1.0) * 100:+0.0;-0.0}% second half vs first half)",
                "within +/- 5%",
                "Performance shifted monotonically during the run (common causes: incomplete JIT/Tiered PGO warmup, thermal throttling, or growing state/heap).",
                "Add warmup batches, verify Reset() restores state cleanly, or let thermal state stabilize before re-running.");
        }

        // 12. GC Gen2 interference
        if (timing.Gen2Collections > 0)
        {
            int penalty = Math.Clamp(timing.Gen2Collections * 8, 6, 15);
            AddCause(
                "gc_gen2_interference", "medium", penalty, isHost: false,
                $"{timing.Gen2Collections} Gen2 GC collection(s) during timed work (Gen0={timing.Gen0Collections}, Gen1={timing.Gen1Collections})",
                "0 unexpected Gen2 collections",
                "Full Gen2 garbage collections occurred inside timed iterations, adding multi-millisecond pauses and variance.",
                "Check whether allocations are intentional or if a stray Gen2 GC skewed only one arm/block.");
        }

        // 13. Warmup / Timer floor / Thread migration
        if (timing.WarmupConverged == false)
        {
            AddCause(
                "warmup_not_converged", "medium", 12, isHost: false,
                "Warmup iterations did not converge within policy tolerance", "converged warmup",
                "JIT tiering, caches, or host load had not stabilized before actual measurement iterations began.",
                "Increase maximum_warmup_iterations or re-run on a calmer host.");
        }

        if (timing.TimerFloorFraction is > 0.01)
        {
            AddCause(
                "timer_floor_significant", "medium", 15, isHost: false,
                $"Empty timer/delegate overhead is {timing.TimerFloorFraction.Value * 100:F2}% of iteration time", "<= 1%",
                "Iteration duration was close to the measurement timer/delegate floor, reducing timing accuracy.",
                "Increase operations_per_iteration or target_iteration_milliseconds.");
        }

        if (timing.ThreadMigrations > 0)
        {
            AddCause(
                "thread_migration", "low", 8, isHost: false,
                $"{timing.ThreadMigrations} synchronous batch(es) changed managed thread", "0 migrations",
                "Executing across managed threads disables per-thread allocation and CPU cycle attribution.",
                "Keep synchronous scenario ExecuteBatch on a single thread.");
        }

        int cappedHostPenalty = Math.Min(60, hostPenalty);
        int cappedTimingPenalty = Math.Min(50, timingPenalty);
        int hostQuietnessScore = Math.Clamp(100 - cappedHostPenalty, 0, 100);
        int timingStabilityScore = Math.Clamp(100 - cappedTimingPenalty, 0, 100);
        int score = Math.Clamp(100 - cappedHostPenalty - cappedTimingPenalty, 0, 100);
        string rating = score switch
        {
            >= 85 => "excellent",
            >= 70 => "good",
            >= 50 => "fair",
            >= 25 => "noisy",
            _ => "unreliable"
        };

        bool rerunRecommended = quiet
            ? score < 60 || hasCritical
            : score < 45 || causes.Any(c => c.Severity == "critical" && c.Code is not "external_cpu_load");

        var orderedCauses = causes
            .OrderByDescending(c => c.PenaltyPoints)
            .ThenByDescending(c => SeverityRank(c.Severity))
            .ThenBy(c => c.Code, StringComparer.Ordinal)
            .ToArray();

        string summary = BuildSummary(score, rating, rerunRecommended, expectedLoad, host, timing, orderedCauses);

        return new BenchmarkQualityReport(
            Id: Wire.Id("env"),
            OperationId: operationId,
            ResultId: resultId,
            OperationKind: operationKind,
            CreatedAt: DateTimeOffset.UtcNow,
            Score: score,
            Rating: rating,
            RerunRecommended: rerunRecommended,
            ExpectedLoad: expectedLoad,
            Summary: summary,
            Coordination: coordination,
            Causes: orderedCauses,
            Host: host,
            Timing: timing,
            TopExternalProcesses: topExternalProcesses,
            MonitorOverhead: overhead,
            HostQuietnessScore: hostQuietnessScore,
            TimingStabilityScore: timingStabilityScore,
            QuietGate: quietGate);
    }

    public static BenchmarkQualitySummary? AnnotateEffectResolution(
        BenchmarkQualitySummary? summary,
        Comparison comparison)
    {
        if (summary is null) return null;
        double? snr = null;
        if (comparison.StandardError is > 0 && comparison.Ratio is > 0)
        {
            double rawSnr = Math.Abs(Math.Log(comparison.Ratio.Value)) / comparison.StandardError.Value;
            if (double.IsFinite(rawSnr)) snr = Math.Round(rawSnr, 2);
        }
        else if (comparison.PrimaryEffect is { StandardError: > 0, Effect: { } eff } pe)
        {
            double numerator = pe.Policy.Scale == EffectScale.PositiveRatio && eff > 0
                ? Math.Abs(Math.Log(eff))
                : Math.Abs(eff);
            double rawSnr = numerator / pe.StandardError.Value;
            if (double.IsFinite(rawSnr)) snr = Math.Round(rawSnr, 2);
        }

        bool effectResolved = comparison.EffectClass is EffectClass.Improved or EffectClass.Regressed
            && snr is >= 5.0
            && comparison.DifferenceP is < 0.001;

        string? resolutionNote = null;
        bool effectiveRerun = summary.RerunRecommended;
        string updatedSummary = summary.Summary;
        if (effectResolved && summary.RerunRecommended)
        {
            double mag = comparison.SpeedupRatio ?? comparison.Ratio ?? 1.0;
            resolutionNote = $"Host environment had elevated noise (host quietness {summary.HostQuietnessScore ?? summary.Score}/100), so exact magnitude may vary; however, the paired effect ({mag:F2}x, SNR={snr!.Value:F1}, p={comparison.DifferenceP!.Value:G3}) is decisively resolved above host noise. Re-run on a quiet host only if precise magnitude is required.";
            updatedSummary = $"{summary.Summary} [Effect resolved above host noise: SNR={snr.Value:F1}, p={comparison.DifferenceP.Value:G3}.]";
        }
        else if (effectResolved)
        {
            resolutionNote = $"Paired effect is strongly resolved above timing noise (SNR={snr!.Value:F1}, p={comparison.DifferenceP!.Value:G3}).";
        }

        return summary with
        {
            SignalToNoiseRatio = snr,
            EffectResolvedAboveNoise = snr.HasValue ? effectResolved : null,
            ResolutionNote = resolutionNote,
            RerunRecommended = effectiveRerun,
            Summary = updatedSummary
        };
    }

    public static HostStatusSnapshot BuildHostStatus(
        HostNoiseResult sample,
        int sampleMs,
        MeasurementLockStatus lockStatus,
        CpuTopologySummary? topology = null)
    {
        var host = sample.Host;
        double sysCpu = host.SystemCpuPercent ?? 0;
        double memLoad = host.MemoryLoadPercent ?? 0;
        var advisories = new List<string>();
        if (lockStatus.Busy)
            advisories.Add("Another DotNetLab measurement or trace parser currently holds the machine-wide lock; new exclusive runs will queue automatically.");
        if (lockStatus.ActiveConcurrentRuns > 0)
            advisories.Add($"{lockStatus.ActiveConcurrentRuns} concurrent under_load DotNetLab run(s) active.");
        if (sysCpu >= 20)
            advisories.Add($"Elevated host CPU usage ({sysCpu:F1}%).");
        if (memLoad >= 88)
            advisories.Add($"High host memory pressure ({memLoad:F1}% used).");
        if (host.PowerSaverActive == true)
            advisories.Add("OS Power Saver is active (CPU clocks likely throttled).");
        else if (host.OnBattery == true)
            advisories.Add("System is running on battery power.");
        if (host.CpuThrottled == true)
            advisories.Add($"CPU frequency limit ({host.CpuLimitMhz} MHz) is below max ({host.CpuMaxMhz} MHz).");
        if (host.HardPageFaultsDelta is > 50)
            advisories.Add($"Active hard page faults observed ({host.HardPageFaultsDelta}).");

        string loadLevel = sysCpu >= 50 || memLoad >= 92 ? "heavy"
            : sysCpu >= 20 || memLoad >= 85 ? "moderate"
            : sysCpu >= 8 ? "light"
            : "quiet";
        bool quietRecommended = !lockStatus.Busy && lockStatus.ActiveConcurrentRuns == 0 &&
            sysCpu < 15 && memLoad < 88 && host.PowerSaverActive != true && host.CpuThrottled != true;

        return new HostStatusSnapshot(
            DateTimeOffset.UtcNow,
            sampleMs,
            quietRecommended,
            loadLevel,
            host,
            sample.TopExternalProcesses,
            advisories,
            lockStatus.ActiveHolder,
            lockStatus.ActiveConcurrentRuns,
            lockStatus.MachineMutexHeld,
            topology);
    }

    private static string BuildSummary(
        int score,
        string rating,
        bool rerunRecommended,
        BenchmarkLoadMode expectedLoad,
        HostResourceDelta host,
        TimingNoiseMetrics timing,
        NoiseCause[] orderedCauses)
    {
        var details = new List<string>(3);
        if (host.ExternalCpuPercent.HasValue)
            details.Add($"external CPU {host.ExternalCpuPercent.Value:F1}%");
        else if (host.SystemCpuPercent.HasValue)
            details.Add($"host CPU {host.SystemCpuPercent.Value:F1}%");
        if (timing.CoefficientOfVariation.HasValue)
            details.Add($"CV {timing.CoefficientOfVariation.Value * 100:F1}%");
        if (timing.OutlierCount > 0)
            details.Add($"{timing.OutlierCount} outlier(s)");

        string metricText = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";
        var penalizing = orderedCauses.Where(c => c.PenaltyPoints > 0).Take(2).Select(c => c.Code).ToArray();
        string causeText = penalizing.Length > 0 ? $" Top causes: {string.Join(", ", penalizing)}." : "";
        string actionText = rerunRecommended
            ? " Re-run recommended; query view='benchmark_quality' for cause breakdown."
            : "";

        if (expectedLoad == BenchmarkLoadMode.UnderLoad)
            return $"Under-load run scored {score}/100 ({rating}){metricText}.{causeText}{actionText}";
        return $"Benchmark quality {score}/100 ({rating}){metricText}.{causeText}{actionText}";
    }

    private static void ComputeSeriesStats(double[] values, out double? cv, out int outliers, out double? drift)
    {
        cv = null; outliers = 0; drift = null;
        if (values.Length < 2) return;

        double mean = StatisticalEngine.Mean(values);
        if (mean > 0)
        {
            double sumSq = 0;
            for (int i = 0; i < values.Length; i++)
            {
                double d = values[i] - mean;
                sumSq += d * d;
            }
            double sd = Math.Sqrt(sumSq / (values.Length - 1));
            cv = sd / mean;
        }

        if (values.Length >= 4)
        {
            int half = values.Length / 2;
            double first = Median(values.AsSpan(0, half));
            double second = Median(values.AsSpan(values.Length - half, half));
            if (first > 0) drift = second / first;
        }

        if (values.Length >= 6)
        {
            double median = Median(values);
            double[] absDevs = new double[values.Length];
            for (int i = 0; i < values.Length; i++) absDevs[i] = Math.Abs(values[i] - median);
            double mad = Median(absDevs);
            if (mad > 0)
            {
                double scale = 0.6745 / mad;
                for (int i = 0; i < values.Length; i++)
                {
                    if (absDevs[i] * scale > 3.5) outliers++;
                }
            }
            else if (median > 0)
            {
                // When >50% of values are identical (MAD == 0), flag extreme >25% spikes.
                for (int i = 0; i < values.Length; i++)
                {
                    if (absDevs[i] / median > 0.25) outliers++;
                }
            }
        }
    }

    private static double Median(ReadOnlySpan<double> values)
    {
        if (values.Length == 0) return 0;
        double[] copy = values.ToArray();
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return copy.Length % 2 == 0 ? (copy[mid - 1] + copy[mid]) * 0.5 : copy[mid];
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "critical" => 5,
        "high" => 4,
        "medium" => 3,
        "low" => 2,
        _ => 1
    };

    private static double? Round4(double? value) =>
        value.HasValue && double.IsFinite(value.Value) ? Math.Round(value.Value, 4) : null;
}

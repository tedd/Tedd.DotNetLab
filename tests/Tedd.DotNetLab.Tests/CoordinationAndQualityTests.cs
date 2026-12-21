using System.Diagnostics;
using System.Text.Json;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class CoordinationAndQualityTests
{
    private static HostResourceDelta MakeHost(
        double? systemCpu = 8.0,
        double? targetCpu = 6.25,
        double? externalCpu = 1.5,
        double? peakExternalCpu = null,
        double? controllerCpu = 0.2,
        double? memLoad = 42.0,
        double? availMemMb = 8192.0,
        long? hardFaults = 0,
        double? sysIoMbSec = 2.0,
        double? targetIoMbSec = 0.0,
        double? dpcIntCpu = 0.3,
        double? steal = null,
        int? maxMhz = 3600,
        int? curMhz = 3600,
        int? limMhz = 3600,
        bool? throttled = false,
        bool? onBattery = false,
        bool? powerSaver = false,
        int cores = 16,
        bool targetAttributed = true) => new(
            Availability.Available, 1000.0, cores,
            systemCpu, 1.0, null, steal,
            targetCpu, targetCpu.HasValue ? targetCpu.Value * cores / 100.0 : null,
            controllerCpu,
            externalCpu, externalCpu.HasValue ? externalCpu.Value * cores / 100.0 : null,
            peakExternalCpu ?? externalCpu,
            null, dpcIntCpu, 12000, 4000,
            memLoad, availMemMb, 45.0,
            hardFaults, 0, sysIoMbSec, targetIoMbSec,
            null, null, null,
            maxMhz, curMhz, limMhz, throttled, onBattery, powerSaver,
            0, 0, targetAttributed);

    private static TimingNoiseMetrics MakeTiming(
        int samples = 12,
        double? cv = 0.015,
        double? cycleCv = 0.012,
        double? wallCycleGap = 0.003,
        double? preemption = null,
        int outliers = 0,
        double? drift = 1.005,
        int gen0 = 0, int gen1 = 0, int gen2 = 0,
        int migrations = 0,
        double? timerFloor = 0.001,
        bool? warmupConverged = true) => new(
            samples, cv, cycleCv, wallCycleGap, preemption,
            outliers, samples > 0 ? (double)outliers / samples : null,
            drift, gen0, gen1, gen2, migrations, timerFloor, warmupConverged);

    private static CoordinationEvidence CleanCoord(string mode = "exclusive", long waitMs = 0, bool contended = false, bool overlap = false) =>
        new(mode, MachineMutex.MeasurementName, waitMs, contended, overlap);

    private static MonitorOverheadEvidence TinyOverhead() => new(12.5, 18.2, 0, 0, InTimedWindowMicroseconds: 0, ProcessAttributionSampled: false);

    private sealed class StubHostNoiseMonitor(HostResourceDelta delta, IReadOnlyList<ExternalProcessLoad>? culprits = null) : IHostNoiseMonitor
    {
        private readonly Dictionary<HostNoiseCapture, int> _intervals = new();
        public int BeginCount { get; private set; }
        public int IntervalCount { get; private set; }
        public int EndCount { get; private set; }
        public HostNoiseCapture Begin(int? targetProcessId = null, bool captureProcessBaseline = true)
        {
            BeginCount++;
            var capture = new HostNoiseCapture();
            _intervals[capture] = 0;
            return capture;
        }
        public void RecordInterval(HostNoiseCapture capture)
        {
            IntervalCount++;
            _intervals[capture] = _intervals.GetValueOrDefault(capture) + 1;
        }
        public HostNoiseResult End(HostNoiseCapture capture, BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet, bool forceProcessAttribution = false, ExternalProcessTreeAccounting? processTreeOverride = null)
        {
            EndCount++;
            int intervals = _intervals.GetValueOrDefault(capture);
            return new HostNoiseResult(delta, culprits ?? [], new MonitorOverheadEvidence(5.0, 7.0, intervals, intervals * 2.0, InTimedWindowMicroseconds: 0, ProcessAttributionSampled: (culprits?.Count ?? 0) > 0));
        }
    }

    [Fact, Case("UT-QUALITY-001", "FR-NOISE", "M8", "Unit")]
    public void Evaluator_CleanQuietRun_ScoresExcellentWithNoRerunRecommended()
    {
        var report = BenchmarkQualityEvaluator.Evaluate(
            "op-clean", "exec-clean", "execution", BenchmarkLoadMode.Quiet,
            MakeHost(), MakeTiming(), CleanCoord(), [], TinyOverhead());

        Assert.InRange(report.Score, 95, 100);
        Assert.Equal("excellent", report.Rating);
        Assert.False(report.RerunRecommended);
        Assert.DoesNotContain(report.Causes, c => c.PenaltyPoints > 0);
        Assert.Equal(0, report.MonitorOverhead.InTimedWindowMicroseconds);
        var summary = report.ToSummary();
        Assert.Equal(report.Id, summary.ReportId);
        Assert.Equal(report.Score, summary.Score);
        Assert.False(summary.RerunRecommended);
    }

    [Fact, Case("UT-QUALITY-002", "FR-NOISE", "M8", "Unit")]
    public void Evaluator_NoisyQuietRun_RanksCausesReportsCulpritsAndRecommendsRerun()
    {
        var culprits = new[]
        {
            new ExternalProcessLoad("MsMpEng.exe", 4242, 28.5, 4.56, 4560.0, 420.5, 12),
            new ExternalProcessLoad("devenv.exe", 8181, 14.2, 2.27, 2270.0, 2100.0, 5)
        };
        var report = BenchmarkQualityEvaluator.Evaluate(
            "op-noisy", "exec-noisy", "execution", BenchmarkLoadMode.Quiet,
            MakeHost(systemCpu: 55.0, externalCpu: 46.0, peakExternalCpu: 62.0, hardFaults: 250, powerSaver: true),
            MakeTiming(samples: 12, cv: 0.19, cycleCv: 0.03, wallCycleGap: 0.16, outliers: 2, drift: 1.12, gen2: 1),
            CleanCoord(waitMs: 1250, contended: true),
            culprits,
            TinyOverhead());

        Assert.True(report.Score < 45, $"Expected noisy score < 45, got {report.Score}");
        Assert.True(report.Rating is "noisy" or "unreliable");
        Assert.True(report.RerunRecommended);
        Assert.Contains(report.Causes, c => c.Code == "external_cpu_load" && c.PenaltyPoints >= 25);
        Assert.Contains(report.Causes, c => c.Code == "power_saver_active" && c.PenaltyPoints == 20);
        Assert.Contains(report.Causes, c => c.Code == "hard_page_faults" && c.PenaltyPoints > 0);
        Assert.Contains(report.Causes, c => c.Code == "high_timing_variability" && c.PenaltyPoints > 0);
        Assert.Contains(report.Causes, c => c.Code == "cpu_preemption_or_clock_jitter" && c.PenaltyPoints > 0);
        Assert.Contains(report.Causes, c => c.Code == "gc_gen2_interference" && c.PenaltyPoints > 0);
        Assert.Equal(2, report.TopExternalProcesses.Count);
        Assert.Equal("MsMpEng.exe", report.TopExternalProcesses[0].Name);

        // Causes must be sorted by penalty points descending
        for (int i = 1; i < report.Causes.Count; i++)
            Assert.True(report.Causes[i - 1].PenaltyPoints >= report.Causes[i].PenaltyPoints);

        var summary = report.ToSummary();
        Assert.True(summary.RerunRecommended);
        Assert.Equal(1250, summary.QueueWaitMilliseconds);
        Assert.NotEmpty(summary.TopCauses);
        Assert.Contains("Re-run recommended", summary.Summary);
    }

    [Fact, Case("UT-QUALITY-003", "FR-NOISE,FR-UNDERLOAD", "M8", "Unit")]
    public void Evaluator_UnderLoadMode_AcceptsExpectedHostLoadAndDetectsIdleHostOrIntegrityFailure()
    {
        // 1. Loaded system as expected with stable internal measurements -> high score, no false rerun nagging
        var underLoad = BenchmarkQualityEvaluator.Evaluate(
            "op-load", "exec-load", "execution", BenchmarkLoadMode.UnderLoad,
            MakeHost(systemCpu: 78.0, externalCpu: 68.0, memLoad: 91.0, availMemMb: 380.0),
            MakeTiming(samples: 12, cv: 0.06, cycleCv: 0.02, wallCycleGap: 0.04, outliers: 0, drift: 1.01),
            CleanCoord(),
            [new ExternalProcessLoad("loadgen.exe", 9001, 65.0, 10.4, 10400.0, 512.0)],
            TinyOverhead());

        Assert.InRange(underLoad.Score, 85, 100);
        Assert.Equal("excellent", underLoad.Rating);
        Assert.False(underLoad.RerunRecommended);
        Assert.Equal(BenchmarkLoadMode.UnderLoad, underLoad.ExpectedLoad);
        Assert.Contains(underLoad.Causes, c => c.Code == "expected_host_load_observed" && c.PenaltyPoints == 0 && c.Severity == "info");
        Assert.Equal(68.0, underLoad.Host.ExternalCpuPercent);

        // 2. Under-load declared on an unexpectedly idle host -> informational advisory
        var idleUnderLoad = BenchmarkQualityEvaluator.Evaluate(
            "op-load-idle", "exec-load-idle", "execution", BenchmarkLoadMode.UnderLoad,
            MakeHost(systemCpu: 7.0, externalCpu: 1.0, memLoad: 35.0),
            MakeTiming(),
            CleanCoord(), [], TinyOverhead());
        Assert.False(idleUnderLoad.RerunRecommended);
        Assert.Contains(idleUnderLoad.Causes, c => c.Code == "low_host_load_observed" && c.PenaltyPoints == 0);

        // 3. Under-load with severe measurement-integrity breakdown (50% CV + un-converged warmup + hard paging) -> still flags rerun
        var brokenUnderLoad = BenchmarkQualityEvaluator.Evaluate(
            "op-load-bad", "exec-load-bad", "execution", BenchmarkLoadMode.UnderLoad,
            MakeHost(systemCpu: 75.0, externalCpu: 65.0, hardFaults: 2000),
            MakeTiming(samples: 12, cv: 0.50, outliers: 4, drift: 1.30, warmupConverged: false, timerFloor: 0.05),
            CleanCoord(), [], TinyOverhead());
        Assert.True(brokenUnderLoad.RerunRecommended);
        Assert.True(brokenUnderLoad.Score < 45);
    }

    [Fact, Case("UT-QUALITY-004", "FR-NOISE,FR-COORD", "M8", "Unit")]
    public void Evaluator_ConcurrentDotNetLabOverlap_CriticallyPenalizesQuietRun()
    {
        var report = BenchmarkQualityEvaluator.Evaluate(
            "op-overlap", "exec-overlap", "execution", BenchmarkLoadMode.Quiet,
            MakeHost(), MakeTiming(), CleanCoord(overlap: true), [], TinyOverhead());

        Assert.True(report.RerunRecommended);
        Assert.Contains(report.Causes, c => c.Code == "concurrent_dotnetlab_overlap" && c.Severity == "critical" && c.PenaltyPoints == 40);
        Assert.True(report.Score <= 60);
    }

    [Fact, Case("UT-QUALITY-005", "FR-NOISE", "M8", "Unit")]
    public void TimingMetrics_GroupsByVariantSoRealSpeedupIsNeverClassifiedAsNoise()
    {
        // Baseline = ~100ns/op, Candidate = ~20ns/op (5x real speedup, <1% CV within each arm!)
        var measurements = new List<Measurement>();
        for (int b = 0; b < 10; b++)
        {
            long baseTicks = 100_000 + (b % 2) * 500;
            long candTicks = 20_000 + (b % 2) * 100;
            measurements.Add(new Measurement("exec", $"b-{b}", $"blk-{b}", "baseline", 0, baseTicks, 1_000_000_000, 1000, 0, 0, 1, 1, true, null, "h", "1"));
            measurements.Add(new Measurement("exec", $"c-{b}", $"blk-{b}", "candidate", 0, candTicks, 1_000_000_000, 1000, 0, 0, 1, 1, true, null, "h", "1"));
        }

        var timing = BenchmarkQualityEvaluator.ComputeTimingMetrics(measurements);
        Assert.Equal(20, timing.SampleCount);
        Assert.NotNull(timing.CoefficientOfVariation);
        Assert.True(timing.CoefficientOfVariation!.Value < 0.01, $"CV should be < 1%, got {timing.CoefficientOfVariation}");
        Assert.Equal(0, timing.OutlierCount);

        var report = BenchmarkQualityEvaluator.Evaluate(
            "op-speedup", "exec-speedup", "execution", BenchmarkLoadMode.Quiet,
            MakeHost(), timing, CleanCoord(), [], TinyOverhead());
        Assert.InRange(report.Score, 95, 100);
        Assert.False(report.RerunRecommended);
    }

    [Fact, Case("UT-NOISE-MONITOR-001", "FR-NOISE", "M8", "Unit")]
    public async Task LiveHostNoiseMonitor_CapturesRealKernelCountersWithZeroInWindowOverhead()
    {
        var monitor = HostNoiseMonitor.Default;
        var capture = monitor.Begin(targetProcessId: Environment.ProcessId, captureProcessBaseline: true);
        await Task.Delay(80);
        monitor.RecordInterval(capture);
        await Task.Delay(80);
        var result = monitor.End(capture, BenchmarkLoadMode.Quiet, forceProcessAttribution: true);

        Assert.Equal(Availability.Available, result.Host.Availability);
        Assert.True(result.Host.WallElapsedMilliseconds >= 100);
        Assert.True(result.Host.LogicalProcessorCount >= 1);
        Assert.NotNull(result.Host.SystemCpuPercent);
        Assert.InRange(result.Host.SystemCpuPercent!.Value, 0.0, 100.0);
        Assert.NotNull(result.Host.MemoryLoadPercent);
        Assert.InRange(result.Host.MemoryLoadPercent!.Value, 0.0, 100.0);
        Assert.NotNull(result.Host.AvailableMemoryMegabytes);
        Assert.True(result.Host.AvailableMemoryMegabytes!.Value > 0);
        Assert.True(result.Host.TargetCpuAttributed);
        Assert.NotNull(result.Host.ExternalCpuPercent);
        Assert.Equal(0, result.Overhead.InTimedWindowMicroseconds);
        Assert.Equal(1, result.Overhead.IntervalSamples);
        Assert.True(result.Overhead.ProcessAttributionSampled);

        if (OperatingSystem.IsWindows())
        {
            Assert.NotNull(result.Host.ContextSwitchesPerSecond);
            Assert.True(result.Host.ContextSwitchesPerSecond!.Value > 0, "Windows context switches/sec should be > 0.");
            Assert.NotNull(result.Host.InterruptsPerSecond);
            Assert.True(result.Host.InterruptsPerSecond!.Value > 0, "Windows interrupts/sec should be > 0.");
            Assert.NotNull(result.Host.PeakCoreCpuPercent);
        }

        // Process attribution must never expose directory paths or include current process PID
        Assert.All(result.TopExternalProcesses, p =>
        {
            Assert.NotEqual(Environment.ProcessId, p.ProcessId);
            Assert.DoesNotContain(Path.DirectorySeparatorChar, p.Name);
            Assert.DoesNotContain(Path.AltDirectorySeparatorChar, p.Name);
        });
    }

    [Fact, Case("UT-COORD-001", "FR-COORD", "M8", "Unit")]
    public async Task CoordinationLedger_TracksActiveHolderAndDetectsNestedConcurrentRuns()
    {
        using var workspace = new TestWorkspace();
        var ledger = new CoordinationLedger(Path.Combine(workspace.Root, "coord"));
        var startTicks = CoordinationLedger.TryCurrentProcessStartTicks();

        var holder = new CoordinationHolder(Environment.ProcessId, startTicks, "op-1", "execution", BenchmarkLoadMode.Quiet, "exclusive", DateTimeOffset.UtcNow);
        ledger.WriteActiveHolder(holder);
        var read = ledger.ReadActiveHolder();
        Assert.NotNull(read);
        Assert.Equal("op-1", read!.OperationId);
        Assert.Equal("execution", read.OperationKind);

        // Clearing with mismatched operationId must not wipe another owner
        ledger.ClearActiveHolder(Environment.ProcessId, startTicks, "op-other");
        Assert.NotNull(ledger.ReadActiveHolder());
        ledger.ClearActiveHolder(Environment.ProcessId, startTicks, "op-1");
        Assert.Null(ledger.ReadActiveHolder());

        // Short concurrent run wholly nested inside [quietStart, now] must still be detected!
        long quietStart = DateTimeOffset.UtcNow.UtcTicks;
        await Task.Delay(20);
        using (ledger.RegisterConcurrent("op-conc-1", "live_benchmark"))
        {
            Assert.Equal(1, ledger.CountActiveConcurrent());
        }
        Assert.Equal(0, ledger.CountActiveConcurrent());
        Assert.True(ledger.DetectedConcurrentOverlapSince(quietStart));
    }

    [Fact, Case("UT-COORD-002", "FR-COORD,FR-UNDERLOAD", "M8", "Unit")]
    public async Task ParserMeasurementGate_ReportsHolderQueueWaitAndAllowsExplicitConcurrentUnderLoad()
    {
        using var workspace = new TestWorkspace();
        var ledger = new CoordinationLedger(Path.Combine(workspace.Root, "coord"));
        var gate = new ParserMeasurementGate(ledger: ledger);
        await using var service = new LabService(workspace.Root, activityScheduler: gate);

        var first = await gate.EnterMeasurementAsync("op-holder", "execution", BenchmarkLoadMode.Quiet);
        try
        {
            var status = await service.MeasurementLockStatusAsync(wait: false);
            Assert.True(status.Busy);
            Assert.NotNull(status.ActiveHolder);
            Assert.Equal("op-holder", status.ActiveHolder!.OperationId);
            Assert.Equal("execution", status.ActiveHolder.OperationKind);

            // Concurrent under-load run can execute while exclusive lock is held, and is counted
            using (var concurrent = await gate.EnterConcurrentMeasurementAsync("op-load", "live_benchmark"))
            {
                Assert.True(concurrent.Concurrent);
                Assert.Equal("concurrent", concurrent.Mode);
                var statusWithConc = await service.MeasurementLockStatusAsync(wait: false);
                Assert.Equal(1, statusWithConc.ActiveConcurrentRuns);
                Assert.True(ledger.DetectedConcurrentOverlapSince(first.AcquiredUtcTicks, first.OperationId));
            }

            // Second exclusive waiter records Contended, WaitedForHolder, and QueueWaitMilliseconds
            var waiterTask = gate.EnterMeasurementAsync("op-waiter", "live_benchmark", BenchmarkLoadMode.Quiet);
            await Task.Delay(120);
            Assert.False(waiterTask.IsCompleted);
            first.Dispose();

            using var second = await waiterTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(second.Contended);
            Assert.True(second.QueueWaitMilliseconds >= 80);
            Assert.NotNull(second.WaitedForHolder);
            Assert.Equal("op-holder", second.WaitedForHolder!.OperationId);
        }
        finally { first.Dispose(); }
    }

    [Fact, Case("UT-COORD-003", "FR-COORD,FR-UNDERLOAD", "M8", "Unit")]
    public async Task AllowConcurrent_RequiresUnderLoadMode()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var tools = new LabTools(service);

        var err = await tools.Run(new StartBenchmarkDotNet("x", "bad-conc", ExpectedLoad: BenchmarkLoadMode.Quiet, AllowConcurrent: true));
        Assert.Equal("error", err.Status);
        Assert.Equal("invalid_request", err.Code);
        Assert.Contains("under_load", err.Message);
    }

    [Fact, Case("IT-QUALITY-E2E-001", "FR-NOISE,FR-COORD,FR-MCP", "M8", "Integration")]
    public async Task ExecutionAndCompare_AttachBenchmarkQualityPersistAcrossRestartAndExposeMcpViews()
    {
        using var workspace = new TestWorkspace();
        using var target = await CaptureTests.StartTarget(workspace.Root);
        var noisyStub = new StubHostNoiseMonitor(
            MakeHost(systemCpu: 52.0, externalCpu: 44.0, peakExternalCpu: 58.0, memLoad: 60.0),
            [new ExternalProcessLoad("HeavyIndexer.exe", 7777, 41.0, 6.56, 6560.0, 500.0)]);
        string opId, execId, cmpId, reportId;
        try
        {
            await using (var service = new LabService(workspace.Root, hostNoiseMonitor: noisyStub))
            {
                var tools = new LabTools(service);
                var identity = service.Discover().Single(t => t.Identity.ProcessId == target.Id).Identity;
                var handshake = await service.ScenariosAsync(identity.Id, CancellationToken.None);
                var scenario = handshake.Scenarios.Single(s => s.Id == "cpu-sum");

                var planResp = await tools.Experiment(new CreatePlan(
                    scenario.Id, scenario.Version, scenario.InputHash, scenario.Variants,
                    Blocks: 10, OperationsPerRun: 200, WarmupBatches: 1, Seed: "42",
                    Profile: "quiet-validation", IndependentBlocks: false, IndependenceJustification: "test",
                    Confirmatory: false, MaximumDurationSeconds: 30, ExpectedLoad: BenchmarkLoadMode.Quiet));
                Assert.Equal("ok", planResp.Status);
                string planId = planResp.Data!.Value.GetProperty("id").GetString()!;

                // Default lab.run auto-queues if a temporary target lease is held (without passing QueueTimeoutSeconds!)
                var blocker = service.Catalog.Accept("local", "temp-blocker", Wire.Hash("temp-blocker"), "capture", identity.Id);
                service.Catalog.AcquireLease(identity.Id, blocker.Id);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(250);
                    service.Catalog.ReleaseLease(identity.Id, blocker.Id, quiescent: true);
                });

                var runResp = await tools.Run(new StartExecution(identity.Id, "0", planId, "exec-noisy-test") { WaitMs = 25000 });
                Assert.Equal("ok", runResp.Status);
                var op = runResp.Data!.Value.Deserialize<Operation>(Wire.Json)!;
                Assert.Equal(OperationState.Completed, op.State);
                Assert.NotNull(op.BenchmarkQuality);
                Assert.True(op.BenchmarkQuality!.RerunRecommended);
                Assert.Contains("external_cpu_load", op.BenchmarkQuality.TopCauses);
                opId = op.Id;
                execId = op.ResultId!;
                reportId = op.BenchmarkQuality.ReportId;

                Assert.Equal(1, noisyStub.BeginCount);
                Assert.Equal(9, noisyStub.IntervalCount); // recorded between 10 blocks!
                Assert.Equal(1, noisyStub.EndCount);

                // ExecutionRecord and Comparison both carry BenchmarkQuality
                var exec = service.Catalog.Get<ExecutionRecord>(execId);
                Assert.NotNull(exec.BenchmarkQuality);
                Assert.Equal(reportId, exec.BenchmarkQuality!.ReportId);

                var cmpResp = await tools.Compare(new CompareRequest(execId));
                Assert.Equal("ok", cmpResp.Status);
                var cmp = Assert.Single(cmpResp.Data!.Value.Deserialize<Comparison[]>(Wire.Json)!);
                Assert.NotNull(cmp.BenchmarkQuality);
                Assert.Equal(reportId, cmp.BenchmarkQuality!.ReportId);
                cmpId = cmp.Id;

                var objResp = await tools.Compare(new CompareRequest(execId, IncludeObjectives: true));
                Assert.Equal("ok", objResp.Status);
                var objIndex = Assert.Single(objResp.Data!.Value.Deserialize<ObjectiveVectorIndex[]>(Wire.Json)!);
                Assert.NotNull(objIndex.BenchmarkQuality);
                Assert.Equal(reportId, objIndex.BenchmarkQuality!.ReportId);

                // Drill-down lab.query view='benchmark_quality' works by operation_id, result_id, comparison_id, and report_id
                foreach (var query in new[]
                {
                    new QueryBenchmarkQuality(OperationId: opId),
                    new QueryBenchmarkQuality(ResultId: execId),
                    new QueryBenchmarkQuality(ResultId: cmpId),
                    new QueryBenchmarkQuality(ReportId: reportId)
                })
                {
                    var qResp = await tools.Query(query);
                    Assert.Equal("ok", qResp.Status);
                    var full = qResp.Data!.Value.Deserialize<BenchmarkQualityReport>(Wire.Json)!;
                    Assert.Equal(reportId, full.Id);
                    Assert.True(full.RerunRecommended);
                    Assert.Contains(full.Causes, c => c.Code == "external_cpu_load");
                    Assert.Equal("HeavyIndexer.exe", Assert.Single(full.TopExternalProcesses).Name);
                    Assert.Equal(0, full.MonitorOverhead.InTimedWindowMicroseconds);
                }

                // Explicit queue_timeout_seconds=0 still fails fast on lease_conflict
                var fastBlocker = service.Catalog.Accept("local", "fast-blocker", Wire.Hash("fast-blocker"), "capture", identity.Id);
                service.Catalog.AcquireLease(identity.Id, fastBlocker.Id);
                try
                {
                    var failFast = await tools.Run(new StartExecution(identity.Id, "0", planId, "exec-fail-fast") { QueueTimeoutSeconds = 0 });
                    Assert.Equal("error", failFast.Status);
                    Assert.Equal("lease_conflict", failFast.Code);
                }
                finally { service.Catalog.ReleaseLease(identity.Id, fastBlocker.Id, quiescent: true); }

                // Discover host_status works cleanly via MCP
                var hostResp = await tools.Discover(new DiscoverHostStatus(SampleMilliseconds: 50));
                Assert.Equal("ok", hostResp.Status);
                var hostSnap = hostResp.Data!.Value.Deserialize<HostStatusSnapshot>(Wire.Json)!;
                Assert.Equal(50, hostSnap.SampleMilliseconds);
                Assert.False(hostSnap.QuietHostRecommended); // noisy stub reports 52% CPU
                Assert.Equal("heavy", hostSnap.HostLoadLevel);

                // History kind='benchmark_quality' lists persisted reports
                var histResp = await tools.Query(new QueryHistory("benchmark_quality"));
                Assert.Equal("ok", histResp.Status);
                Assert.Single(histResp.Data!.Value.GetProperty("rows").EnumerateArray());
            }

            // Survives controller restart
            await using var reopened = new LabService(workspace.Root);
            var persistedOp = reopened.Status(opId);
            Assert.NotNull(persistedOp.BenchmarkQuality);
            Assert.Equal(reportId, persistedOp.BenchmarkQuality!.ReportId);
            var persistedReport = reopened.GetBenchmarkQuality(operationId: opId);
            Assert.Equal(reportId, persistedReport.Id);
            Assert.Equal("HeavyIndexer.exe", Assert.Single(persistedReport.TopExternalProcesses).Name);
        }
        finally { if (!target.HasExited) { target.Kill(true); await target.WaitForExitAsync(); } }
    }

    [Fact, Case("IT-QUALITY-E2E-002", "FR-NOISE,FR-UNDERLOAD", "M8", "Integration")]
    public async Task LiveBenchmarkAndUnderLoad_AttachQualityAndHonorExpectedLoadMode()
    {
        using var workspace = new TestWorkspace();
        using var target = await CaptureTests.StartTarget(workspace.Root);
        var loadedHostStub = new StubHostNoiseMonitor(
            MakeHost(systemCpu: 72.0, externalCpu: 64.0, memLoad: 78.0),
            [new ExternalProcessLoad("StressWorker.exe", 5555, 62.0, 9.9, 9900.0, 320.0)]);
        try
        {
            await using var service = new LabService(workspace.Root, hostNoiseMonitor: loadedHostStub);
            var tools = new LabTools(service);
            var handshake = await service.ScenariosAsync(null, target.Id, CancellationToken.None);
            var policy = new LiveBenchmarkPolicy(
                MaximumOperationsPerIteration: 1024, TargetIterationMilliseconds: 1,
                MeasurementIterations: 6, MinimumWarmupIterations: 6,
                MaximumWarmupIterations: 8, OverheadIterations: 5);

            var plan = await service.CreateLiveBenchmarkPlanAsync(handshake.Target.Id, handshake.Target.Epoch, "cpu-sum", "baseline", policy);

            // 1. Run as quiet -> external 64% CPU triggers rerun_recommended=true
            var quietResp = await tools.Run(new StartLiveBenchmark(plan.Id, "live-quiet-1", BenchmarkLoadMode.Quiet) { WaitMs = 25000 });
            Assert.Equal("ok", quietResp.Status);
            var quietOp = quietResp.Data!.Value.Deserialize<Operation>(Wire.Json)!;
            Assert.Equal(OperationState.Completed, quietOp.State);
            Assert.NotNull(quietOp.BenchmarkQuality);
            Assert.True(quietOp.BenchmarkQuality!.RerunRecommended);
            Assert.Contains("external_cpu_load", quietOp.BenchmarkQuality.TopCauses);

            // 2. Run as under_load -> same 64% external CPU is accepted as expected context!
            var loadedResp = await tools.Run(new StartLiveBenchmark(plan.Id, "live-loaded-1", BenchmarkLoadMode.UnderLoad) { WaitMs = 25000 });
            Assert.Equal("ok", loadedResp.Status);
            var loadedOp = loadedResp.Data!.Value.Deserialize<Operation>(Wire.Json)!;
            Assert.Equal(OperationState.Completed, loadedOp.State);
            Assert.NotNull(loadedOp.BenchmarkQuality);
            Assert.Equal(BenchmarkLoadMode.UnderLoad, loadedOp.BenchmarkQuality!.ExpectedLoad);
            Assert.True(loadedOp.BenchmarkQuality.Score > quietOp.BenchmarkQuality.Score);

            var loadedReport = service.GetBenchmarkQuality(resultId: loadedOp.ResultId!);
            Assert.Contains(loadedReport.Causes, c => c.Code == "expected_host_load_observed" && c.PenaltyPoints == 0);
            Assert.Equal("StressWorker.exe", Assert.Single(loadedReport.TopExternalProcesses).Name);

            // Aggregating a noisy quiet run surfaces host_noise_rerun_recommended warning
            var agg = await service.AggregateLiveBenchmarksAsync([quietOp.ResultId!]);
            Assert.Contains("host_noise_rerun_recommended", Assert.Single(agg).Warnings);
        }
        finally { if (!target.HasExited) { target.Kill(true); await target.WaitForExitAsync(); } }
    }
}

using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class QuietGateAffinityAndQualityTests
{
    private sealed class ScriptedNoiseMonitor(double[] quietCpuSamples, double[] blockExternalCpuSamples) : IHostNoiseMonitor
    {
        private int quietIdx;
        private int blockIdx;

        public HostNoiseCapture Begin(int? targetProcessId = null, bool captureProcessBaseline = true) =>
            HostNoiseMonitor.Default.Begin(targetProcessId, captureProcessBaseline: false);

        public void RecordInterval(HostNoiseCapture capture) { }

        public HostNoiseResult End(HostNoiseCapture capture, BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet, bool forceProcessAttribution = false, ExternalProcessTreeAccounting? processTreeOverride = null) =>
            new(MakeHostDelta(externalCpu: 5.0), [], new(1, 0, 1, 1));

        public Task<HostQuietSample> SampleQuietnessAsync(int? targetProcessId, ulong? affinityMask, int sampleMilliseconds, CancellationToken cancellation)
        {
            double cpu = quietCpuSamples[Math.Min(quietIdx++, quietCpuSamples.Length - 1)];
            return Task.FromResult(new HostQuietSample(cpu, cpu, cpu, Available: true));
        }

        public BlockNoiseProbe BeginBlockProbe(int? targetProcessId, ulong? affinityMask) => new();

        public BlockNoiseDelta EndBlockProbe(BlockNoiseProbe probe)
        {
            double cpu = blockExternalCpuSamples[Math.Min(blockIdx++, blockExternalCpuSamples.Length - 1)];
            return new BlockNoiseDelta(cpu, cpu, cpu, Available: true);
        }
    }

    [Fact, Case("UT-AFFINITY-001", "FR-QUIET-GATE", "M1", "Unit")]
    public void CpuTopology_ComputesPhysicalAndSingleCcdMasksForDualCcdSmtLayout()
    {
        // Simulate 16-core / 32-thread dual-CCD Ryzen (2 threads/core, 8 cores per L3 cache).
        var cores = Enumerable.Range(0, 16).Select(c => (1UL << (2 * c)) | (1UL << (2 * c + 1))).ToArray();
        var llcs = new ulong[] { 0x0000FFFFUL, 0xFFFF0000UL };
        var topo = CpuTopology.FromLayout(new LogicalCpuLayout(32, cores, llcs, ProcessAffinityMask: 0xFFFFFFFFUL));

        Assert.Equal(32, topo.Summary.LogicalProcessors);
        Assert.Equal(16, topo.Summary.PhysicalCores);
        Assert.True(topo.Summary.SmtEnabled);
        Assert.Equal(2, topo.Summary.LlcDomains);
        Assert.Equal("0x55555555", topo.Summary.RecommendedPhysicalMask);
        Assert.Equal("0x55550000", topo.Summary.RecommendedSingleCcdMask);
        Assert.Equal(0x55555555UL, topo.ResolveMask(CpuAffinityMode.PhysicalCores, null));
        Assert.Equal(0x55550000UL, topo.ResolveMask(CpuAffinityMode.SingleCcdPhysical, null));
        Assert.Equal(0x00000005UL, topo.ResolveMask(CpuAffinityMode.ExplicitMask, "0x5"));
    }

    [Fact, Case("UT-QUIET-GATE-001", "FR-QUIET-GATE", "M1", "Unit")]
    public async Task QuietGateTracker_WaitsUntilCalmAndRetriesContendedBlocks()
    {
        // First quiet poll is busy (65%), second is calm (6%); first block has contention spike (55%), retry is calm (4%).
        var monitor = new ScriptedNoiseMonitor([65.0, 6.0, 5.0], [55.0, 4.0]);
        var policy = new QuietGatePolicy(Enabled: true, MaxExternalCpuPercent: 15.0, MaxBlockExternalCpuPercent: 20.0,
            SampleMilliseconds: 50, MaxWaitSeconds: 5, MaxRetriesPerBlock: 2, MaxTotalRetries: 5, AffinityMode: CpuAffinityMode.PhysicalCores);
        var tracker = new QuietGateTracker(policy, 0x5555UL);

        bool calm = await tracker.WaitUntilQuietAsync(monitor, null, CancellationToken.None);
        Assert.True(calm);

        var probe1 = monitor.BeginBlockProbe(null, 0x5555UL);
        bool spiked1 = tracker.EvaluateBlockContention(0, 0, monitor.EndBlockProbe(probe1), out bool retry1);
        Assert.True(spiked1);
        Assert.True(retry1);

        var probe2 = monitor.BeginBlockProbe(null, 0x5555UL);
        bool spiked2 = tracker.EvaluateBlockContention(0, 1, monitor.EndBlockProbe(probe2), out bool retry2);
        Assert.False(spiked2);
        Assert.False(retry2);

        var evidence = tracker.BuildEvidence();
        Assert.True(evidence.Enabled);
        Assert.Equal("0x5555", evidence.AppliedAffinityMask);
        Assert.Equal(1, evidence.WaitedBlocks);
        Assert.Equal(0, evidence.GateTimeouts);
        Assert.Equal(1, evidence.RetriedBlocks);
        Assert.Equal(1, evidence.TotalRetries);
        Assert.Single(evidence.ContentionEvents);
    }

    private static HostResourceDelta MakeHostDelta(double externalCpu, double? gpuBusy = null, double? diskQueue = null) =>
        new(Availability.Available, 2000, 16,
            SystemCpuPercent: externalCpu + 5.0, SystemKernelCpuPercent: 5.0, SystemIoWaitPercent: 0.0, SystemStealPercent: 0.0,
            TargetCpuPercent: 5.0, TargetBusyCores: 0.8, ControllerCpuPercent: 0.5,
            ExternalCpuPercent: externalCpu, ExternalBusyCores: externalCpu * 0.16, PeakExternalCpuPercent: externalCpu,
            PeakCoreCpuPercent: externalCpu, DpcAndInterruptCpuPercent: 0.5, ContextSwitchesPerSecond: 1000, InterruptsPerSecond: 500,
            MemoryLoadPercent: 40.0, AvailableMemoryMegabytes: 8192.0, CommitLoadPercent: 45.0,
            HardPageFaultsDelta: 0, TargetPageFaultsDelta: 0, SystemIoMegabytesPerSecond: 0, TargetIoMegabytesPerSecond: 0,
            PsiCpuStallPercent: null, PsiMemoryStallPercent: null, PsiIoStallPercent: null,
            CpuMaxMhz: 3800, CpuCurrentMhz: 3800, CpuLimitMhz: 3800,
            CpuThrottled: false, OnBattery: false, PowerSaverActive: false,
            ProcessCountDelta: 0, ThreadCountDelta: 0, TargetCpuAttributed: true,
            UnavailableReason: null, GpuBusyPercent: gpuBusy, DiskQueueLength: diskQueue);

    [Fact, Case("UT-QUALITY-SNR-001", "FR-QUALITY-SNR", "M1", "Unit")]
    public void BenchmarkQuality_DistinguishesHostQuietnessFromHighSnrResolvedEffect()
    {
        // High external host load (55% external CPU) + clean 50x speedup with tight SE.
        var noisyHost = MakeHostDelta(externalCpu: 55.0, gpuBusy: 60.0, diskQueue: 4.0);
        var timing = new TimingNoiseMetrics(10, 0.01, 0.01, 0.00, 0.005, 0, 0.0, 1.0, 0, 0, 0, 0, 0.0, WarmupConverged: true);
        var coord = new CoordinationEvidence("exclusive", "test", 0, false, false, null);

        var report = BenchmarkQualityEvaluator.Evaluate("op-1", "res-1", "execution", BenchmarkLoadMode.Quiet,
            noisyHost, timing, coord, [], new(1, 0, 1, 1));
        Assert.True(report.HostQuietnessScore < 60);
        Assert.True(report.TimingStabilityScore >= 90);

        // Simulate a 50x speedup (ratio = 0.02, log = -3.912, SE = 0.02 -> SNR ~ 195!)
        var bigWin = new Comparison("cmp-1", "paired-log-ratio/v2", EffectClass.Improved, "usable", 10,
            Ratio: 0.02, ChangePercent: -98.0, StandardError: 0.02, DegreesOfFreedom: 9,
            DifferenceIntervalRatio: new(0.019, 0.021, 0.95), EquivalenceIntervalRatio: null,
            DifferenceP: 1e-14, TostP: null, EquivalencePassed: false, AlphaLocal: 0.05, PromotionEligible: false,
            ReasonCodes: [], RunIds: []);

        var annotated = BenchmarkQualityEvaluator.AnnotateEffectResolution(report.ToSummary(), bigWin);
        Assert.NotNull(annotated);
        Assert.True(annotated!.EffectResolvedAboveNoise);
        Assert.True(annotated.SignalToNoiseRatio > 100);
        Assert.False(string.IsNullOrEmpty(annotated.ResolutionNote));
    }

    [Fact, Case("UT-HOST-TOPOLOGY-001", "FR-QUIET-GATE", "M1", "Unit")]
    public async Task HostStatusAndCompatibility_ExposeCpuTopology()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var status = await service.HostStatusAsync(50);
        Assert.NotNull(status.CpuTopology);
        Assert.True(status.CpuTopology!.LogicalProcessors >= 1);
        Assert.True(status.CpuTopology.PhysicalCores >= 1);

        var compat = service.Compatibility();
        Assert.NotNull(compat.CpuTopology);
    }
}

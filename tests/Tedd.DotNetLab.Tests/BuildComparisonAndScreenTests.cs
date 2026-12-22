using System.Text.Json;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class BuildComparisonAndScreenTests
{
    private static string LocateBuiltDll(string project, string dllName)
    {
        string local = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", project, "Release", "net10.0", dllName));
        if (File.Exists(local)) return local;
        return Path.Combine(TestWorkspace.TaskRoot, "bin", project, "Release", "net10.0", dllName);
    }

    [Fact, Case("UT-CLI-PARSER-001", "FR-COMPARE-BUILDS", "M1", "Unit")]
    public void CliBenchmarkParser_ParsesJsonlCsvRegexAndAutoFormatsWithUnitScalingAndReference()
    {
        // JSONL with us/op and native reference
        string jsonl = """
            {"scenario":"point-hit.n4096","ns_per_op":142.5,"cycles_per_op":510,"allocated_bytes_per_op":0,"native_ns_per_op":125.0}
            {"scenario":"insert-100","us_per_op":12.4,"bytes_per_op":64,"reference_us_per_op":10.0}
            """;
        var jRows = CliBenchmarkParser.Parse(jsonl, "jsonl");
        Assert.Equal(2, jRows.Count);
        Assert.Equal(142.5, jRows[0].MeanNsPerOp, 3);
        Assert.Equal(510.0, jRows[0].CyclesPerOp!.Value, 3);
        Assert.Equal(125.0, jRows[0].ReferenceMeanNsPerOp!.Value, 3);
        Assert.Equal(12_400.0, jRows[1].MeanNsPerOp, 3);
        Assert.Equal(10_000.0, jRows[1].ReferenceMeanNsPerOp!.Value, 3);

        // CSV with ms_per_op
        string csv = """
            scenario,ms_per_op,cycles_per_op,bytes_per_op
            prepare-join.n0,1.25,4500000,0
            """;
        var cRows = CliBenchmarkParser.Parse(csv, "csv");
        var c0 = Assert.Single(cRows);
        Assert.Equal("prepare-join.n0", c0.ScenarioId);
        Assert.Equal(1_250_000.0, c0.MeanNsPerOp, 3);
        Assert.Equal(4_500_000.0, c0.CyclesPerOp!.Value, 3);

        // Regex format
        string text = "BENCH query_scan = 88.2 us/op (ref 70.0)\nBENCH kv_put = 15.5 us/op (ref 14.0)\n";
        var rRows = CliBenchmarkParser.Parse(text, "regex", @"BENCH\s+(?<scenario>\S+)\s*=\s*(?<us>[0-9.]+)\s+us/op");
        Assert.Equal(2, rRows.Count);
        Assert.Equal("query_scan", rRows[0].ScenarioId);
        Assert.Equal(88_200.0, rRows[0].MeanNsPerOp, 3);

        // Auto heuristic
        string heuristic = "codec.write: 42.5 ns/op\ncodec.read: 0.5 us/op\n";
        var hRows = CliBenchmarkParser.Parse(heuristic, "auto");
        Assert.Equal(2, hRows.Count);
        Assert.Equal(42.5, hRows[0].MeanNsPerOp, 3);
        Assert.Equal(500.0, hRows[1].MeanNsPerOp, 3);
    }

    [Fact, Case("IT-COMPARE-BUILDS-001", "FR-COMPARE-BUILDS", "M7", "Integration")]
    public async Task CompareBuilds_HarnessMode_ComparesTwoBuildDirectoriesInOneStep()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        string baseDll = LocateBuiltDll("Tedd.DotNetLab.NormalBaseline", "Tedd.DotNetLab.NormalBaseline.dll");
        string candDll = LocateBuiltDll("Tedd.DotNetLab.NormalCandidate", "Tedd.DotNetLab.NormalCandidate.dll");
        if (!File.Exists(baseDll) || !File.Exists(candDll))
            return;

        var tools = new LabTools(service);
        var req = new StartCompareBuilds(
            Baseline: new BuildTargetSpec(ExecutablePath: baseDll, Variant: "baseline"),
            Candidate: new BuildTargetSpec(ExecutablePath: candDll, Variant: "candidate"),
            IdempotencyKey: "it-compare-builds-1",
            Mode: BuildComparisonMode.Screen,
            ScenarioFilter: "normal-sum",
            Blocks: 2,
            OperationsPerRun: 500,
            WarmupBatches: 2,
            QuietGate: new QuietGatePolicy(Enabled: false, AffinityMode: CpuAffinityMode.PhysicalCores),
            WarmupPolicy: new WarmupPolicy(Mode: WarmupMode.AutoSettle, MinimumWarmupMilliseconds: 50, MaximumWarmupMilliseconds: 1000, MinimumWarmupBatches: 2, MaximumWarmupBatches: 15, SettleQuietBatches: 1, ConvergenceTolerance: 0.5, RequireJitQuiescence: false),
            Repository: "dotnetlab-test");

        var accepted = await tools.Run(req);
        Assert.Equal("ok", accepted.Status);
        var op = accepted.Data!.Value.Deserialize<Operation>(Wire.Json)!;
        var completed = await ServiceTests.Wait(service, op.Id);
        Assert.True(completed.State == OperationState.Completed, $"CompareBuilds failed: state={completed.State}, code={completed.ErrorCode}, detail={completed.ErrorDetail}");
        Assert.NotNull(completed.ResultId);

        var qResp = await tools.Query(new QueryBuildComparison(completed.ResultId!));
        Assert.Equal("ok", qResp.Status);
        Assert.Equal("harness", qResp.Data!.Value.GetProperty("target_kind").GetString());
        Assert.Equal(2, qResp.Data!.Value.GetProperty("completed_blocks").GetInt32());
        Assert.True(qResp.Data!.Value.GetProperty("rows").GetArrayLength() >= 1);
    }

    [Fact, Case("IT-SCREEN-LIVE-001", "FR-SCREEN", "M7", "Integration")]
    public async Task Screen_LiveTarget_AutoCalibratesAndProducesCiteableEvidenceId()
    {
        using var workspace = new TestWorkspace();
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            await using var service = new LabService(workspace.Root);
            var tools = new LabTools(service);

            // Note: no prior lab.discover(scenarios) or create_plan needed — just pass process_id + scenario_id!
            var req = new StartScreen(
                IdempotencyKey: "it-screen-live-1",
                ProcessId: target.Id,
                ScenarioId: "cpu-sum",
                BaselineVariant: "baseline",
                CandidateVariant: "candidate",
                Blocks: 3,
                OperationsPerRun: null, // auto-calibrate!
                QuietGate: new QuietGatePolicy(Enabled: false),
                WarmupPolicy: new WarmupPolicy(Mode: WarmupMode.AutoSettle, MinimumWarmupMilliseconds: 50, MaximumWarmupMilliseconds: 1000, MinimumWarmupBatches: 2, MaximumWarmupBatches: 15, SettleQuietBatches: 1, ConvergenceTolerance: 0.5, RequireJitQuiescence: false),
                Repository: "dotnetlab-test");

            var accepted = await tools.Run(req);
            Assert.Equal("ok", accepted.Status);
            var op = accepted.Data!.Value.Deserialize<Operation>(Wire.Json)!;
            var completed = await ServiceTests.Wait(service, op.Id);
            Assert.True(completed.State == OperationState.Completed, $"Screen failed: state={completed.State}, code={completed.ErrorCode}, detail={completed.ErrorDetail}");
            Assert.NotNull(completed.ResultId);

            var screen = service.Catalog.Get<ScreenResult>(completed.ResultId!);
            Assert.Equal("live_target", screen.Mode);
            Assert.False(screen.PromotionEligible);
            Assert.True(screen.OperationsPerRun >= 16);
            Assert.Single(screen.Rows);

            // Verify screen_result ID is citeable directly in record_investigation!
            var invResp = await tools.Experiment(new RecordInvestigation("cpu-sum", "screen-pass", "in_progress", "Screened candidate.", EvidenceIds: [screen.Id], Repository: "dotnetlab-test"));
            Assert.Equal("ok", invResp.Status);
        }
        finally
        {
            if (!target.HasExited) target.Kill(true);
            await target.WaitForExitAsync();
        }
    }
}

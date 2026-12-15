using System.Diagnostics;
using System.Text.Json;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Collector.EventPipe;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Host;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class FeedbackImprovementsTests
{
    private static SampleFrame Frame(string id, string name, string module = "MyApp") =>
        new(id, name, module, "managed_rundown", 0x1000, 0x06000001);

    private static long Int64(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? long.Parse(element.GetString()!) : element.GetInt64();

    [Fact, Case("UT-STACK-EDGES-001", "FR-023", "M1", "Unit")]
    public void StackAccumulator_RecordsCallEdgesAndDeduplicatesRecursion()
    {
        var acc = new StackAccumulator();
        var leaf = Frame("f-memmove", "System.Buffer.MemmoveInternal(unsigned int8&,unsigned int8&,unsigned int)", "System.Private.CoreLib");
        var callerA = Frame("f-append", "MySql.Sqlite.FastMakeRecord(int32)");
        var callerB = Frame("f-insert", "MySql.Sqlite.TryInsertLeafCellDirect()");
        var root = Frame("f-main", "MySql.Sqlite.Step()");

        acc.Add([leaf, callerA, root]);
        acc.Add([leaf, callerA, callerA, root]);
        acc.Add([leaf, callerB, root]);

        var evidence = acc.Snapshot();
        Assert.NotNull(evidence.Edges);
        Assert.Contains(evidence.Edges, e => e.CallerId == "f-append" && e.CalleeId == "f-memmove" && e.Count == 2);
        Assert.Contains(evidence.Edges, e => e.CallerId == "f-insert" && e.CalleeId == "f-memmove" && e.Count == 1);
        Assert.Contains(evidence.Edges, e => e.CallerId == "f-main" && e.CalleeId == "f-append" && e.Count == 2);
    }

    [Fact, Case("UT-STACK-QUERY-001", "FR-023", "M1", "Unit")]
    public async Task SampledMethod_SupportsSubstringMatchingAndCallerCalleeAttribution()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        var acc = new StackAccumulator();
        var memmove = Frame("f-memmove", "System.Buffer.MemmoveInternal(unsigned int8&,unsigned int8&,unsigned int)", "System.Private.CoreLib");
        var callerA = Frame("f-fast", "MySql.Sqlite.FastMakeRecord(int32)");
        var callerB = Frame("f-copy", "MySql.Sqlite.CopyPayload(int32)");
        var idle = Frame("f-wait", "System.Threading.WaitHandle.WaitOneNoCheck(int32)", "System.Private.CoreLib");

        for (int i = 0; i < 6; i++) acc.Add([memmove, callerA]);
        for (int i = 0; i < 2; i++) acc.Add([memmove, callerB]);
        for (int i = 0; i < 12; i++) acc.Add([idle]);

        var reportId = await SeedStackReportAsync(service, acc.Snapshot());

        // Substring fallback in auto mode
        var q = await service.SampledMethodAsync(reportId, "MemmoveInternal");
        Assert.Equal("post_capture_substring_name", q.Filtering);
        Assert.Equal(Availability.Partial, q.Status);
        Assert.Single(q.Matches);
        Assert.Equal(8, q.SelectedSelfCount);
        Assert.Equal(8, q.SelectedInclusiveCount);
        Assert.NotNull(q.TopCallers);
        Assert.Equal(2, q.TopCallers.Count);
        Assert.Equal("f-fast", q.TopCallers[0].Frame.Id);
        Assert.Equal(6, q.TopCallers[0].SampleCount);
        Assert.Equal("f-copy", q.TopCallers[1].Frame.Id);
        Assert.Equal(2, q.TopCallers[1].SampleCount);

        // Callees of FastMakeRecord
        var callerQuery = await service.SampledMethodAsync(reportId, "FastMakeRecord");
        Assert.NotNull(callerQuery.TopCallees);
        var callee = Assert.Single(callerQuery.TopCallees);
        Assert.Equal("f-memmove", callee.Frame.Id);
        Assert.Equal(6, callee.SampleCount);

        // Multi-match substring returns Partial with null SelectedInclusiveCount
        var multi = await service.SampledMethodAsync(reportId, "MySql.Sqlite");
        Assert.Equal(Availability.Partial, multi.Status);
        Assert.Equal(2, multi.Matches.Count);
        Assert.Null(multi.SelectedInclusiveCount);
        Assert.NotNull(multi.TopCallees);
        Assert.Equal("f-memmove", multi.TopCallees[0].Frame.Id);
        Assert.Equal(8, multi.TopCallees[0].SampleCount);
    }

    [Fact, Case("UT-HOTSPOTS-FILTER-001", "FR-023", "M1", "Unit")]
    public async Task Hotspots_FiltersIdleFrameworkAndCustomPatternsCorrectly()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        var acc = new StackAccumulator();
        var app = Frame("f-app", "MySql.Sqlite.FastMakeRecord(int32)", "MySql");
        var helper = Frame("f-helper", "MySql.Sqlite.DebugHelper()", "MySql");
        var sys = Frame("f-sys", "System.Buffer.MemmoveInternal(unsigned int8&,unsigned int8&,unsigned int)", "System.Private.CoreLib");
        var idle = Frame("f-idle", "System.Threading.WaitHandle.WaitOneNoCheck(int32)", "System.Private.CoreLib");

        for (int i = 0; i < 4; i++) acc.Add([app]);
        for (int i = 0; i < 2; i++) acc.Add([helper]);
        for (int i = 0; i < 4; i++) acc.Add([sys]);
        for (int i = 0; i < 90; i++) acc.Add([idle]);

        var reportId = await SeedStackReportAsync(service, acc.Snapshot());
        var tools = new LabTools(service);

        // Default unfiltered: idle is 90%
        var raw = await tools.Query(new QueryHotspots(reportId, Limit: 10, Ranking: "self"));
        Assert.Equal("ok", raw.Status);
        var rawRows = raw.Data!.Value.GetProperty("rows");
        Assert.Equal("f-idle", rawRows[0].GetProperty("frame").GetProperty("id").GetString());

        // ExcludeIdle: active_samples = 10, app = 40%, sys = 40%, helper = 20%
        var active = await tools.Query(new QueryHotspots(reportId, Limit: 10, Ranking: "self", ExcludeIdle: true));
        Assert.Equal("ok", active.Status);
        Assert.Equal(100, Int64(active.Data!.Value.GetProperty("observed_samples")));
        Assert.Equal(10, Int64(active.Data!.Value.GetProperty("active_samples")));
        Assert.Equal(90, Int64(active.Data!.Value.GetProperty("excluded_idle_self_samples")));
        var activeRows = active.Data!.Value.GetProperty("rows");
        Assert.Equal(3, activeRows.GetArrayLength());
        Assert.Equal(0.4, activeRows[0].GetProperty("self_share").GetDouble(), 3);

        // ExcludeIdle + ExcludeFramework: sys is hidden, denominator remains 10 (app stays 40%, NOT 66.7%)
        var appOnly = await tools.Query(new QueryHotspots(reportId, Limit: 10, Ranking: "self", ExcludeIdle: true, ExcludeFramework: true));
        Assert.Equal("ok", appOnly.Status);
        Assert.Equal(10, Int64(appOnly.Data!.Value.GetProperty("active_samples")));
        Assert.Equal(1, appOnly.Data!.Value.GetProperty("excluded_framework_frames").GetInt32());
        var appRows = appOnly.Data!.Value.GetProperty("rows");
        Assert.Equal(2, appRows.GetArrayLength());
        Assert.Equal("f-app", appRows[0].GetProperty("frame").GetProperty("id").GetString());
        Assert.Equal(0.4, appRows[0].GetProperty("self_share").GetDouble(), 3);

        // Custom exclude pattern
        var custom = await tools.Query(new QueryHotspots(reportId, Limit: 10, Ranking: "self", ExcludeIdle: true, ExcludeFramework: true, ExcludePatterns: ["DebugHelper"]));
        Assert.Equal("ok", custom.Status);
        Assert.Equal(1, custom.Data!.Value.GetProperty("rows").GetArrayLength());
    }

    [Fact, Case("UT-ALLOC-VIEW-001", "FR-024", "M1", "Unit")]
    public async Task AllocationsQuery_AggregatesTypesAndSupportsTimeWindowsAndFilters()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        var summary = new TraceSummary(
            "analysis-alloc-1", "cap-1", "art-1", "prof-hash", TraceAnalyzer.Version,
            new EvidenceQuality("parsed_capture", "none_reported", TraceAnalyzer.Version, []),
            [], [],
            [
                new AllocationSample(10.0, 100_000, "System.Byte[]"),
                new AllocationSample(20.0, 200_000, "System.Byte[]"),
                new AllocationSample(25.0, 100_000, "MySql.Returning"),
                new AllocationSample(50.0, 300_000, "MySql.Trigger")
            ],
            [], [], 0, new Dictionary<string, long>());
        var art = await service.Artifacts.WriteJsonAsync("alloc-test", summary, TraceAnalyzer.Version);
        service.Catalog.Put(art.Id, "artifact", art);
        service.Catalog.Put(summary.Id, "analysis", new AnalysisIndex(summary.Id, summary.CaptureId, art.Id, summary.ParserVersion, summary.Quality));

        var tools = new LabTools(service);
        var full = await tools.Query(new QueryAllocations(summary.Id));
        Assert.Equal("ok", full.Status);
        Assert.Equal(700_000, Int64(full.Data!.Value.GetProperty("total_sampled_bytes")));
        Assert.Equal(3, full.Data!.Value.GetProperty("distinct_types").GetInt32());
        var rows = full.Data!.Value.GetProperty("page").GetProperty("rows");
        Assert.Equal("System.Byte[]", rows[0].GetProperty("type_name").GetString());
        Assert.Equal(300_000, Int64(rows[0].GetProperty("sampled_bytes")));
        Assert.Equal(2, Int64(rows[0].GetProperty("tick_count")));
        Assert.Equal("MySql.Trigger", rows[1].GetProperty("type_name").GetString());
        Assert.Equal(300_000, Int64(rows[1].GetProperty("sampled_bytes")));

        // Time window [0, 30) excludes MySql.Trigger at 50ms
        var windowed = await tools.Query(new QueryAllocations(summary.Id, StartMilliseconds: 0, EndMilliseconds: 30));
        Assert.Equal("ok", windowed.Status);
        Assert.Equal(400_000, Int64(windowed.Data!.Value.GetProperty("total_sampled_bytes")));
        Assert.Equal(2, windowed.Data!.Value.GetProperty("distinct_types").GetInt32());

        // Substring filter
        var filtered = await tools.Query(new QueryAllocations(summary.Id, Filter: "Returning"));
        Assert.Equal("ok", filtered.Status);
        var fRows = filtered.Data!.Value.GetProperty("page").GetProperty("rows");
        Assert.Equal(1, fRows.GetArrayLength());
        Assert.Equal("MySql.Returning", fRows[0].GetProperty("type_name").GetString());
    }

    [Fact, Case("IT-ALLOC-STACKS-001", "FR-024", "M1", "Integration")]
    public async Task AllocationDiagnosticCapture_AnalyzesTypesAndSymbolizedAllocationStacks()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            var identity = service.Discover().Single(t => t.Identity.ProcessId == target.Id).Identity;
            var handshake = await service.ScenariosAsync(identity.Id, CancellationToken.None);
            identity = handshake.Target;
            var scenario = handshake.Scenarios.Single(s => s.Id == "gc-window");

            // Single-variant diagnostic plan!
            var plan = service.Plan(new("", scenario.Id, scenario.Version, scenario.InputHash, [scenario.Variants[0]],
                1, 2048, 1, 42, "allocation-diagnostic", false, "", false, 60, new()));

            var execGrant = service.IssueGrant(identity.Id, Permission.ExecuteRegisteredScenario, 120, 2);
            var obsGrant = service.IssueGrant(identity.Id, Permission.Observe, 120, 1);

            var execOp = await ServiceTests.Wait(service,
                (await service.StartExecutionAsync(identity.Id, identity.Epoch, plan.Id, execGrant.Id, "single-var-alloc", CancellationToken.None, obsGrant.Id)).Id);
            Assert.Equal(OperationState.Completed, execOp.State);

            var execution = service.Catalog.Get<ExecutionRecord>(execOp.ResultId!);
            Assert.Single(execution.RunIds);
            Assert.NotNull(execution.CaptureId);
            Assert.NotNull(execution.AnalysisId);

            // Statistical comparison on 1-variant plan must reject with not_comparable
            var cmpErr = await Assert.ThrowsAsync<LabException>(() => service.CompareAsync(execution.Id));
            Assert.Equal("not_comparable", cmpErr.Code);

            var tools = new LabTools(service);

            // DiscoverScenarios with filter & pagination
            var filteredDiscover = await tools.Discover(new DiscoverScenarios(identity.Id, Filter: "gc-window", Limit: 1));
            Assert.Equal("ok", filteredDiscover.Status);
            Assert.Equal(1, filteredDiscover.Data!.Value.GetProperty("matched_scenarios").GetInt32());
            Assert.Equal("gc-window", filteredDiscover.Data!.Value.GetProperty("scenarios")[0].GetProperty("id").GetString());

            var allocView = await tools.Query(new QueryAllocations(execution.AnalysisId!));
            Assert.Equal("ok", allocView.Status);
            Assert.True(Int64(allocView.Data!.Value.GetProperty("total_sampled_bytes")) > 0);
            Assert.True(allocView.Data!.Value.GetProperty("distinct_types").GetInt32() > 0);

            // Analyze allocation stacks via analyze_stacks
            var stackOp = await ServiceTests.Wait(service, service.StartStackAnalysis(execution.CaptureId!, "alloc-stacks").Id);
            Assert.Equal(OperationState.Completed, stackOp.State);

            var stackView = await tools.Query(new QueryAllocationStacks(stackOp.ResultId!));
            Assert.Equal("ok", stackView.Status);
            Assert.True(Int64(stackView.Data!.Value.GetProperty("total_sampled_bytes")) > 0);
            var typeRows = stackView.Data!.Value.GetProperty("page").GetProperty("rows");
            Assert.True(typeRows.GetArrayLength() > 0);
            Assert.True(typeRows[0].GetProperty("top_call_stacks").GetArrayLength() > 0);
        }
        finally
        {
            if (!target.HasExited) target.Kill(true);
            await target.WaitForExitAsync();
        }
    }

    [Fact, Case("UT-PLAN-SINGLE-001", "FR-010", "M1", "Unit")]
    public void Policies_SingleVariantPlans_AllowedOnlyForNonConfirmatoryNonFactorialNonBaseline()
    {
        var validDiag = new ExperimentPlan("", "s", "1", "h", ["managed"], 1, 100, 0, 1, "cpu-diagnostic", false, "", false, 30, new());
        Policies.Validate(validDiag);

        var validQuiet = validDiag with { Profile = "quiet-validation" };
        Policies.Validate(validQuiet);

        var badConfirmatory = validQuiet with { Confirmatory = true, IndependentBlocks = true, IndependenceJustification = "x" };
        Assert.Equal("invalid_plan", Assert.Throws<LabException>(() => Policies.Validate(badConfirmatory)).Code);

        var badBaseline = validDiag with { Baseline = new FrozenBaseline("b", 1, "h") };
        Assert.Equal("invalid_plan", Assert.Throws<LabException>(() => Policies.Validate(badBaseline)).Code);
    }

    [Fact, Case("UT-DISASM-POLISH-001", "FR-JIT-DISASM", "M7", "Unit")]
    public void Disasm_HelpAndSummaryStrippingAndFilterNormalization()
    {
        // --help returns help text without touching filesystem
        Assert.True(CliCommands.TryGetHelpText(["disasm", "--help"], out string disasmHelp));
        Assert.Contains("dotnetlab disasm", disasmHelp);
        Assert.True(CliCommands.TryGetHelpText(["--help"], out string generalHelp));
        Assert.Contains("allocations", generalHelp);

        // StripSummaryLines removes interleaved JIT compiled lines
        string raw = """
            JIT compiled MyApp.Engine:Run():void
            ; Assembly listing for method MyApp.Engine:Run():void (Tier1)
            ; Total bytes of code 12
            G_M000_IG01:
                xor eax, eax
            JIT compiled MyApp.Other:Helper():int
                ret
            Total methods 2
            """;
        string clean = JitDisasmParser.StripSummaryLines(raw);
        Assert.DoesNotContain("JIT compiled ", clean);
        Assert.DoesNotContain("Total methods ", clean);
        Assert.Contains("; Assembly listing for method MyApp.Engine:Run():void (Tier1)", clean);
        Assert.Contains("xor eax, eax", clean);

        // NormalizeJitMethodFilter expands unqualified Type:Method
        Assert.Equal("Sqlite:FastMakeRecord *.Sqlite:FastMakeRecord", JitDisasmParser.NormalizeJitMethodFilter("Sqlite:FastMakeRecord"));
        Assert.Equal("MyNs.Sqlite:FastMakeRecord", JitDisasmParser.NormalizeJitMethodFilter("MyNs.Sqlite:FastMakeRecord"));
        Assert.Equal("*:FastMakeRecord", JitDisasmParser.NormalizeJitMethodFilter("*:FastMakeRecord"));
        Assert.Equal("FastMakeRecord", JitDisasmParser.NormalizeJitMethodFilter("FastMakeRecord"));
    }

    [Fact, Case("IT-CLI-HELP-001", "FR-CLI", "M7", "Integration")]
    public async Task HostCli_DisasmHelp_ExitsZeroAndDoesNotCreateHelpDirectory()
    {
        using var dir = new TestWorkspace();
        string hostDll = Path.Combine(AppContext.BaseDirectory, "Tedd.DotNetLab.Host.dll");
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = dir.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(hostDll);
        psi.ArgumentList.Add("disasm");
        psi.ArgumentList.Add("--help");
        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.Equal(0, proc.ExitCode);
        Assert.Contains("dotnetlab disasm", stdout);
        Assert.False(Directory.Exists(Path.Combine(dir.Root, "--help")));
    }

    [Fact, Case("UT-SLICE-DISCOVER-001", "FR-BOUNDED", "M1", "Unit")]
    public async Task ArtifactSlice_Allows47KiBAndRejectsAboveCap()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        byte[] payload = new byte[50_000];
        Random.Shared.NextBytes(payload);
        string incoming = service.Artifacts.CreateIncoming("slice-test");
        await File.WriteAllBytesAsync(incoming, payload);
        var art = await service.Artifacts.SealAsync(incoming, "application/octet-stream", "test/1", true, 1_000_000);
        service.Catalog.Put(art.Id, "artifact", art);

        string sliceJson = await service.ArtifactSliceAsync(art.Id, 0, 48128);
        using var doc = JsonDocument.Parse(sliceJson);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(48128, Int64(doc.RootElement.GetProperty("next_offset")));

        var err = await Assert.ThrowsAsync<LabException>(() => service.ArtifactSliceAsync(art.Id, 0, 48129));
        Assert.Equal("resource_limit", err.Code);
    }

    private sealed class StubTargetRegistry(IReadOnlyList<TargetInfo> items) : ITargetRegistry
    {
        public IReadOnlyList<TargetInfo> Discover() => items;
        public void Verify(TargetIdentity identity, long expectedEpoch) { }
    }

    [Fact, Case("UT-DISCOVER-FILTER-001", "FR-DISCOVER", "M1", "Unit")]
    public async Task DiscoverTargets_NameFilter_FiltersReturnedRows()
    {
        using var workspace = new TestWorkspace();
        var caps = new Dictionary<string, Capability>
        {
            ["eventpipe"] = new(CapabilityState.Unknown, "test"),
            ["harness"] = new(CapabilityState.Unknown, "test"),
            ["native_inspection"] = new(CapabilityState.Unsupported, "test")
        };
        var stub = new StubTargetRegistry([
            new(new("target-a", 1001, 1, "target-a", "10.0.0", "X64"), "Corvenia.MSSQL_MCP", caps),
            new(new("target-b", 1002, 2, "target-b", "10.0.0", "X64"), "ScratchBench", caps),
            new(new("target-c", 1003, 3, "target-c", "10.0.0", "X64"), "Corvenia.MSSQL_MCP", caps)
        ]);
        await using var service = new LabService(workspace.Root, targetRegistry: stub);
        var tools = new LabTools(service);

        var all = await tools.Discover(new DiscoverTargets());
        Assert.Equal("ok", all.Status);
        Assert.Equal(3, all.Data!.Value.GetProperty("rows").GetArrayLength());

        var filtered = await tools.Discover(new DiscoverTargets(NameFilter: "scratch"));
        Assert.Equal("ok", filtered.Status);
        var rows = filtered.Data!.Value.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("ScratchBench", rows[0].GetProperty("name").GetString());
        Assert.Equal("target-b", rows[0].GetProperty("target_id").GetString());
    }

    [Fact, Case("IT-DISCOVER-AUTOREG-001", "FR-DISCOVER", "M1", "Integration")]
    public async Task DiscoverScenarios_AutoRegistersTargetIdAndAcceptsProcessId()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            var tools = new LabTools(service);
            // Compute the target_id directly without calling lab_discover targets first
            long startTicks = ProcessIdentity.StartTimeUtcTicks(target);
            string targetId = "target-" + Wire.Hash(new { pid = target.Id, start = startTicks })[..24];

            // 1. Direct scenarios call with unregistered target_id auto-discovers and succeeds
            var byTargetId = await tools.Discover(new DiscoverScenarios(TargetId: targetId));
            Assert.Equal("ok", byTargetId.Status);
            Assert.Equal(targetId, byTargetId.Data!.Value.GetProperty("target").GetProperty("id").GetString());

            // 2. Scenarios call with process_id only (no target_id) also succeeds
            var byPid = await tools.Discover(new DiscoverScenarios(ProcessId: target.Id));
            Assert.Equal("ok", byPid.Status);
            Assert.Equal(targetId, byPid.Data!.Value.GetProperty("target").GetProperty("id").GetString());
        }
        finally { if (!target.HasExited) target.Kill(true); await target.WaitForExitAsync(); }
    }

    [Fact, Case("IT-GRANT-BUDGET-001", "FR-GRANT", "M1", "Integration")]
    public async Task GrantExhaustion_ReportsUsedRemainingAndRequiredOperations()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            var handshake = await service.ScenariosAsync(null, target.Id, CancellationToken.None);
            var scenario = handshake.Scenarios.Single(s => s.Id == "cpu-sum");
            var plan = service.Plan(new("", scenario.Id, scenario.Version, scenario.InputHash, scenario.Variants,
                Blocks: 3, OperationsPerRun: 10, WarmupBatches: 0, Seed: 1, Profile: "quiet-validation",
                IndependentBlocks: false, IndependenceJustification: "descriptive", Confirmatory: false,
                MaximumDurationSeconds: 30, Analysis: new()));

            // Grant only allows 4 ops, but plan requires 3 * 2 = 6 ops
            var grant = service.IssueGrant(handshake.Target.Id, Permission.ExecuteRegisteredScenario, 60, 4);
            service.Catalog.UseGrant(grant);
            service.Catalog.UseGrant(grant);

            // Pre-flight check in StartExecutionAsync reports 2/4 used, remaining=2, required=6
            var preflightErr = await Assert.ThrowsAsync<LabException>(() =>
                service.StartExecutionAsync(handshake.Target.Id, handshake.Target.Epoch, plan.Id, grant.Id, "budget-check", CancellationToken.None));
            Assert.Equal("permission_denied", preflightErr.Code);
            Assert.Contains("2/4", preflightErr.Message);
            Assert.Contains("remaining_operations=2", preflightErr.Message);
            Assert.Contains("required_operations=6", preflightErr.Message);

            // Exhaust the grant via UseGrant and verify actionable error
            service.Catalog.UseGrant(grant);
            service.Catalog.UseGrant(grant);
            var useErr = Assert.Throws<LabException>(() => service.Catalog.UseGrant(grant));
            Assert.Equal("permission_denied", useErr.Code);
            Assert.Contains("4/4", useErr.Message);
            Assert.Contains("remaining_operations=0", useErr.Message);
            Assert.Contains("required_operations=1", useErr.Message);
        }
        finally { if (!target.HasExited) target.Kill(true); await target.WaitForExitAsync(); }
    }

    [Fact, Case("UT-COMPARE-SUMMARY-001", "FR-STATS", "M1", "Unit")]
    public void Compare_SurfacesBaselineCandidateMeansAndSpeedupRatioEvenWhenExploratory()
    {
        var pairs = Enumerable.Range(0, 12).Select(i =>
            new CostPair($"b{i}", $"b{i}", 100.0 + i * 0.5, 20.0 + i * 0.1, $"rb{i}", $"rc{i}")).ToArray();
        var cmp = StatisticalEngine.Paired(pairs, new AnalysisPolicy(), independent: false);
        Assert.Equal(EffectClass.Inconclusive, cmp.EffectClass);
        Assert.NotNull(cmp.Ratio);
        Assert.NotNull(cmp.BaselineMean);
        Assert.NotNull(cmp.CandidateMean);
        Assert.NotNull(cmp.SpeedupRatio);
        Assert.InRange(cmp.BaselineMean!.Value, 102.0, 103.5);
        Assert.InRange(cmp.CandidateMean!.Value, 20.0, 21.0);
        Assert.InRange(cmp.SpeedupRatio!.Value, 4.9, 5.1);

        var policy = Metrics.Primary(new ExperimentPlan("p", "s", "1", "h", ["baseline", "candidate"], 12, 100, 0, 1, "quiet-validation", false, "exploratory", false, 30, new()));
        string scope = Metrics.Define(policy.Metric).Scope;
        var metricPairs = pairs.Select(p => new MetricPair(p.BlockId, p.ClusterId,
            new MetricValue(policy.Metric, Availability.Available, p.Baseline, policy.Unit, policy.ObservationKind, scope),
            new MetricValue(policy.Metric, Availability.Available, p.Candidate, policy.Unit, policy.ObservationKind, scope),
            p.BaselineRunId, p.CandidateRunId)).ToArray();
        var effect = ObjectiveEngine.Evaluate(policy, new AnalysisPolicy(), metricPairs, independent: false);
        Assert.Equal(EffectClass.Inconclusive, effect.EffectClass);
        Assert.NotNull(effect.BaselineMean);
        Assert.NotNull(effect.CandidateMean);
        Assert.NotNull(effect.SpeedupRatio);
        Assert.InRange(effect.SpeedupRatio!.Value, 4.9, 5.1);
    }

    [Fact, Case("UT-LOCK-STATUS-001", "FR-DISCOVER", "M1", "Unit")]
    public async Task DiscoverLockStatus_ReportsOsMutexAndWaitsUntilReleased()
    {
        using var workspace = new TestWorkspace();
        var gate = new ParserMeasurementGate();
        await using var service = new LabService(workspace.Root, activityScheduler: gate);

        var held = await gate.EnterMeasurementAsync();
        try
        {
            var busy = await service.MeasurementLockStatusAsync(wait: false);
            Assert.True(busy.Busy);
            Assert.False(busy.Available);
            Assert.True(busy.MachineMutexHeld);
            Assert.True(busy.HeldByThisController);
            Assert.Equal(MachineMutex.MeasurementName, busy.MutexName);

            // Release the OS mutex in background and verify wait succeeds
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                held.Dispose();
            });
            var waited = await service.MeasurementLockStatusAsync(wait: true, timeoutSeconds: 5);
            Assert.False(waited.TimedOut);
            Assert.True(waited.Available);
            Assert.False(waited.MachineMutexHeld);
            Assert.True(waited.WaitedMilliseconds > 0);
        }
        finally { held.Dispose(); }

        // MCP surface smoke test
        var tools = new LabTools(service);
        var mcp = await tools.Discover(new DiscoverLockStatus());
        Assert.Equal("ok", mcp.Status);
        Assert.True(mcp.Data!.Value.TryGetProperty("available", out _));
        Assert.True(mcp.Data!.Value.TryGetProperty("busy", out _));
        Assert.Equal(MachineMutex.MeasurementName, mcp.Data!.Value.GetProperty("mutex_name").GetString());
    }

    [Fact, Case("IT-JIT-DISASM-QUEUE-001", "FR-DISASM", "M1", "Integration")]
    public async Task JitDisasm_ParallelSubmissionsOnSameScratchDir_QueueWithoutLeaseConflict()
    {
        using var workspace = new TestWorkspace();
        string scratchDir = Path.Combine(workspace.Root, "scratch-disasm");
        var scaffold = ScaffoldService.Create(scratchDir, "scratch-bench", overwrite: true);
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = scratchDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["TEMP"] = workspace.Root;
        psi.Environment["TMP"] = workspace.Root;
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(scaffold.ProjectPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");
        using var buildProcess = Process.Start(psi)!;
        string buildStdout = await buildProcess.StandardOutput.ReadToEndAsync();
        string buildStderr = await buildProcess.StandardError.ReadToEndAsync();
        await buildProcess.WaitForExitAsync();
        Assert.True(buildProcess.ExitCode == 0, $"Build failed:\n{buildStderr}\n{buildStdout}");

        string dllPath = Path.Combine(scratchDir, "bin", "Release", "net10.0", "ScratchBench.dll");
        await using var service = new LabService(workspace.Root);
        var grant = service.IssueScratchGrant(scratchDir, Permission.ExecuteRegisteredScenario, 120, 10);

        // Submit two capture_jit_disasm operations in parallel against the same scratch dir
        var op1 = service.StartJitDisasm("*Execute*", "scratch-bench", "baseline", grant.Id, "parallel-disasm-1", executablePath: dllPath, operations: 100, warmupBatches: 1, maximumDurationSeconds: 60);
        var op2 = service.StartJitDisasm("*Execute*", "scratch-bench", "candidate", grant.Id, "parallel-disasm-2", executablePath: dllPath, operations: 100, warmupBatches: 1, maximumDurationSeconds: 60);

        var done1 = await ServiceTests.Wait(service, op1.Id);
        var done2 = await ServiceTests.Wait(service, op2.Id);
        Assert.True(done1.State == OperationState.Completed, $"op1 state={done1.State} error={done1.ErrorCode}");
        Assert.True(done2.State == OperationState.Completed, $"op2 state={done2.State} error={done2.ErrorCode}");
    }

    [Fact, Case("UT-OP-ERRORDETAIL-001", "FR-OPS", "M1", "Unit")]
    public async Task Operation_ErrorDetail_PersistedAndReturnedOnFailedOperations()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var tools = new LabTools(service);

        var op = service.Catalog.Accept("local", "err-detail-1", Wire.Hash("err-detail-1"), "execution", "target-x");
        service.Catalog.Transition(op.Id, OperationState.Running);
        service.Catalog.Transition(op.Id, OperationState.Tainted, error: "scenario_failed",
            errorDetail: "InvalidDataException: Frame header mismatch | at MyBench.ExecuteBatch(Int64 count)");

        var status = await tools.Run(new OperationStatus(op.Id));
        Assert.Equal("ok", status.Status);
        Assert.Equal("tainted", status.Data!.Value.GetProperty("state").GetString());
        Assert.Equal("scenario_failed", status.Data!.Value.GetProperty("error_code").GetString());
        Assert.Contains("InvalidDataException: Frame header mismatch", status.Data!.Value.GetProperty("error_detail").GetString());

        var queried = await tools.Query(new QueryOperation(op.Id));
        Assert.Equal("ok", queried.Status);
        Assert.Contains("Frame header mismatch", queried.Data!.Value.GetProperty("error_detail").GetString());

        // Completed operation has no error_detail
        var okOp = service.Catalog.Accept("local", "err-detail-ok", Wire.Hash("err-detail-ok"), "execution", "target-y");
        service.Catalog.Transition(okOp.Id, OperationState.Running);
        service.Catalog.Transition(okOp.Id, OperationState.Completed, resultId: "res-1");
        var okStatus = await tools.Run(new OperationStatus(okOp.Id));
        Assert.False(okStatus.Data!.Value.TryGetProperty("error_detail", out _));
    }

    [Fact, Case("UT-PLAN-VALIDATION-001", "FR-PLAN", "M1", "Unit")]
    public async Task LiveBenchmarkAndLatencyPlan_FieldLevelValidationErrors()
    {
        var warmupErr = Assert.Throws<LabException>(() => new LiveBenchmarkPolicy(MinimumWarmupIterations: 3).Validate());
        Assert.Equal("invalid_plan", warmupErr.Code);
        Assert.Contains("policy.minimum_warmup_iterations", warmupErr.Message);
        Assert.Contains("got 3", warmupErr.Message);

        var iterErr = Assert.Throws<LabException>(() => new LiveBenchmarkPolicy(MeasurementIterations: 2).Validate());
        Assert.Equal("invalid_plan", iterErr.Code);
        Assert.Contains("policy.measurement_iterations", iterErr.Message);
        Assert.Contains("got 2", iterErr.Message);

        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var latErr = Assert.Throws<LabException>(() =>
            service.CreateIndividualLatencyPlan("s", "1", "h", "baseline", operations: 20000));
        Assert.Equal("invalid_plan", latErr.Code);
        Assert.Contains("operations", latErr.Message);
        Assert.Contains("20000", latErr.Message);
    }

    [Fact, Case("UT-DISCOVER-CAP-001", "FR-DISCOVER", "M1", "Unit")]
    public async Task DiscoverTargets_ProcessIdFilter_AndCapabilitiesAutoRegister()
    {
        using var workspace = new TestWorkspace();
        var caps = new Dictionary<string, Capability>
        {
            ["eventpipe"] = new(CapabilityState.Unknown, "test"),
            ["harness"] = new(CapabilityState.Unknown, "test"),
            ["native_inspection"] = new(CapabilityState.Unsupported, "test")
        };
        var stub = new StubTargetRegistry([
            new(new("target-a", 2001, 1, "target-a", "10.0.0", "X64"), "AppA", caps),
            new(new("target-b", 2002, 2, "target-b", "10.0.0", "X64"), "AppB", caps)
        ]);
        await using var service = new LabService(workspace.Root, targetRegistry: stub);
        var tools = new LabTools(service);

        // Capabilities auto-registers unregistered target_id without prior targets call
        var capResp = await tools.Discover(new DiscoverCapabilities(TargetId: "target-b"));
        Assert.Equal("ok", capResp.Status);
        Assert.Equal("AppB", capResp.Data!.Value.GetProperty("name").GetString());

        // Targets filtered by process_id returns only that PID
        var pidResp = await tools.Discover(new DiscoverTargets(ProcessId: 2001));
        Assert.Equal("ok", pidResp.Status);
        var rows = pidResp.Data!.Value.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("target-a", rows[0].GetProperty("target_id").GetString());
    }

    [Fact, Case("IT-LATENCY-QUANTILES-WAIT-001", "FR-LATENCY", "M1", "Integration")]
    public async Task IndividualLatencyRun_PrecomputesQuantiles_AndLabRunWaitMsCompletesInOneCall()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            var handshake = await service.ScenariosAsync(null, target.Id, CancellationToken.None);
            var scenario = handshake.Scenarios.Single(s => s.Id == "cpu-sum");
            var plan = service.CreateIndividualLatencyPlan(scenario.Id, scenario.Version, scenario.InputHash, scenario.Variants[0], operations: 25, warmupBatches: 1, maximumDurationSeconds: 30);
            var grant = service.IssueGrant(handshake.Target.Id, Permission.ExecuteRegisteredScenario, 60, 5);
            var tools = new LabTools(service);

            // Use wait_ms on lab_run to complete in one call
            var runResp = await tools.Run(new StartIndividualLatencies(handshake.Target.Id, handshake.Target.Epoch.ToString(), plan.Id, grant.Id, "lat-wait-1") { WaitMs = 20000 });
            Assert.Equal("ok", runResp.Status);
            Assert.Equal("completed", runResp.Data!.Value.GetProperty("state").GetString());
            string runId = runResp.Data!.Value.GetProperty("result_id").GetString()!;

            var run = service.Catalog.Get<IndividualLatencyRun>(runId);
            Assert.NotNull(run.Summary);
            Assert.Equal(25, run.Summary!.Count);
            Assert.True(run.Summary.MinNanoseconds <= run.Summary.P50Nanoseconds);
            Assert.True(run.Summary.P50Nanoseconds <= run.Summary.P95Nanoseconds);
            Assert.True(run.Summary.P95Nanoseconds <= run.Summary.P99Nanoseconds);
            Assert.True(run.Summary.P99Nanoseconds <= run.Summary.MaxNanoseconds);
            Assert.True(run.Summary.MeanNanoseconds >= 0);

            var sliceResp = await tools.Query(new QueryIndividualLatencies(runId, Offset: 0, Count: 10));
            Assert.Equal("ok", sliceResp.Status);
            Assert.Equal(25, sliceResp.Data!.Value.GetProperty("summary").GetProperty("count").GetInt32());
        }
        finally { if (!target.HasExited) target.Kill(true); await target.WaitForExitAsync(); }
    }

    [Fact, Case("UT-SCAFFOLD-DOTS-001", "FR-SCAFFOLD", "M1", "Unit")]
    public void ScaffoldService_AllowsDotsInScenarioId_AndRejectsDotDot()
    {
        using var workspace = new TestWorkspace();
        string dir = Path.Combine(workspace.Root, "dotted-bench");
        var res = ScaffoldService.Create(dir, "forcecraft.net.roundtrip");
        Assert.Equal("forcecraft.net.roundtrip", res.ScenarioId);
        Assert.Contains("\"forcecraft.net.roundtrip\"", File.ReadAllText(res.ProgramPath));

        var err = Assert.Throws<LabException>(() => ScaffoldService.Create(Path.Combine(workspace.Root, "bad-bench"), "bad..id"));
        Assert.Equal("invalid_request", err.Code);
    }

    [Fact, Case("UT-MCP-VALIDATION-001", "FR-MCP", "M1", "Unit")]
    public async Task McpTools_MissingWrapperAndFieldTypeMismatch_ReturnActionableErrors()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var labTools = new LabTools(service);
        var mcpTools = new McpTools(labTools);

        // Missing request wrapper returns structured actionable error instead of generic SDK failure
        var missing = await mcpTools.Run(null);
        Assert.True(missing.IsError);
        var missingText = ((ModelContextProtocol.Protocol.TextContentBlock)missing.Content[0]).Text;
        using var missingDoc = JsonDocument.Parse(missingText);
        Assert.Contains("Missing required 'request' wrapper object", missingDoc.RootElement.GetProperty("message").GetString());

        // Wrong field type returns JSON path in error message
        using var badDoc = JsonDocument.Parse("""{"action":"status","operation_id":12345}""");
        var badResp = await labTools.InvokeMcpAsync("lab.run", badDoc.RootElement);
        Assert.Equal("error", badResp.Status);
        Assert.Equal("invalid_request", badResp.Code);
        Assert.Contains("operation_id", badResp.Message);
    }

    [Fact, Case("UT-GRANT-TTL-RENEW-001", "FR-GRANT", "M1", "Unit")]
    public async Task Grant_Supports24HourTtl_ExplicitRenewal_AndSpecificExpiryError()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        string scratchDir = Path.Combine(workspace.Root, "scratch-ttl");
        Directory.CreateDirectory(scratchDir);

        // 8-hour TTL succeeds (previously capped at 3600s)
        var grant = service.IssueScratchGrant(scratchDir, Permission.ExecuteRegisteredScenario, 28800, 50);
        Assert.True(grant.ExpiresAt > DateTimeOffset.UtcNow.AddHours(7));

        // Explicit renewal issues a fresh immutable grant with the same scope and extended TTL/budget
        var renewed = service.RenewGrant(grant.Id, 43200, maximumOperations: 75);
        Assert.NotEqual(grant.Id, renewed.Id);
        Assert.Equal(grant.TargetId, renewed.TargetId);
        Assert.Equal(grant.ContentHash, renewed.ContentHash);
        Assert.Equal(75, renewed.MaximumOperations);
        Assert.True(renewed.ExpiresAt > DateTimeOffset.UtcNow.AddHours(11));

        // Specific expiry message in Policies.Authorize
        var expired = grant with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5) };
        var ex = Assert.Throws<LabException>(() => Policies.Authorize(expired, workspace.Root, new("t", 1, 1, "t", "10.0.0", "X64"), Permission.ExecuteRegisteredScenario, DateTimeOffset.UtcNow));
        Assert.Equal("permission_denied", ex.Code);
        Assert.Contains("expired at", ex.Message);
    }

    [Fact, Case("UT-FOOTPRINT-FILTER-001", "FR-HARNESS", "M1", "Unit")]
    public void RuntimeFootprint_AssemblyFilter_MatchesPrefixAndExactNames()
    {
        Assert.True(Tedd.DotNetLab.Harness.FootprintReader.MatchesAssemblyFilter("Tedd.Forcecraft.Common.dll", "Tedd.Forcecraft.*"));
        Assert.False(Tedd.DotNetLab.Harness.FootprintReader.MatchesAssemblyFilter("xunit.core.dll", "Tedd.Forcecraft.*"));
        Assert.True(Tedd.DotNetLab.Harness.FootprintReader.MatchesAssemblyFilter("MyBench.dll", "Tedd.Forcecraft.*, MyBench"));
        Assert.True(Tedd.DotNetLab.Harness.FootprintReader.MatchesAssemblyFilter("Anything.dll", null));
    }

    [Fact, Case("IT-LIVE-BATCH-QUEUE-001", "FR-LIVE", "M1", "Integration")]
    public async Task LiveBenchmarkBatch_RunsMultipleScenariosUnderSingleLease_AndQueueTimeoutWaits()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        using var target = await CaptureTests.StartTarget(workspace.Root);
        try
        {
            var handshake = await service.ScenariosAsync(null, target.Id, CancellationToken.None);
            var grant = service.IssueGrant(handshake.Target.Id, Permission.ExecuteRegisteredScenario, 300, 20);
            var tools = new LabTools(service);
            var fastPolicy = new LiveBenchmarkPolicy(
                MaximumOperationsPerIteration: 1024, TargetIterationMilliseconds: 1,
                MeasurementIterations: 6, MinimumWarmupIterations: 6,
                MaximumWarmupIterations: 8, OverheadIterations: 5);

            // Hold a temporary lease on the target and release it after 300ms to verify QueueTimeoutSeconds waits cleanly
            var blocker = service.Catalog.Accept("local", "lease-blocker", Wire.Hash("lease-blocker"), "capture", handshake.Target.Id);
            service.Catalog.AcquireLease(handshake.Target.Id, blocker.Id);
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                service.Catalog.ReleaseLease(handshake.Target.Id, blocker.Id, quiescent: true);
            });

            var batchResp = await tools.Run(new StartLiveBenchmarkBatch(
                handshake.Target.Id,
                handshake.Target.Epoch.ToString(),
                [new LiveBenchmarkBatchItem("cpu-sum", "baseline"), new LiveBenchmarkBatchItem("cpu-sum", "candidate")],
                grant.Id,
                "live-batch-1",
                fastPolicy,
                MaximumDurationSeconds: 60)
            {
                QueueTimeoutSeconds = 5,
                WaitMs = 25000
            });
            Assert.True(batchResp.Status == "ok", $"batch failed: {batchResp.Code} {batchResp.Message}");
            string batchState = batchResp.Data!.Value.GetProperty("state").GetString()!;
            string? batchErr = batchResp.Data!.Value.TryGetProperty("error_detail", out var ed) ? ed.GetString() : null;
            Assert.True(batchState == "completed", $"state={batchState} err={batchErr}");
            string batchId = batchResp.Data!.Value.GetProperty("result_id").GetString()!;

            var batchResult = service.Catalog.Get<LiveBenchmarkBatchResult>(batchId);
            Assert.Equal("completed", batchResult.State);
            Assert.Equal(2, batchResult.Rows.Count);
            Assert.All(batchResult.Rows, row =>
            {
                Assert.Equal("completed", row.State);
                Assert.NotNull(row.MeanNanoseconds);
                Assert.NotNull(row.MedianNanoseconds);
                Assert.NotNull(row.ResultId);
            });
        }
        finally { if (!target.HasExited) target.Kill(true); await target.WaitForExitAsync(); }
    }

    [Fact, Case("UT-REVISE-HYP-PATCH-001", "FR-EXPERIMENT", "M1", "Unit")]
    public async Task ReviseHypothesis_PatchStyle_UpdatesStateAndAppendsEvidenceWithoutResendingAllFields()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var tools = new LabTools(service);

        var created = service.Hypothesis("SIMD loop removes bounds check", "2x faster", []);
        var ev1 = service.Candidate("c1", "build-1", []);
        var ev2 = service.Candidate("c2", "build-2", []);

        // Patch only state + append_evidence_ids without mechanism, prediction, or expected_revision
        var revised = await tools.Experiment(new ReviseHypothesis(created.Id, State: "supported", AppendEvidenceIds: [ev1.Id, ev2.Id]));
        Assert.Equal("ok", revised.Status);
        Assert.Equal("supported", revised.Data!.Value.GetProperty("state").GetString());
        Assert.Equal("SIMD loop removes bounds check", revised.Data!.Value.GetProperty("mechanism").GetString());
        Assert.Equal("2x faster", revised.Data!.Value.GetProperty("prediction").GetString());
        var evArr = revised.Data!.Value.GetProperty("evidence_ids");
        Assert.Equal(2, evArr.GetArrayLength());
    }

    [Fact, Case("UT-DISCOVER-HARNESS-ONLY-001", "FR-DISCOVER", "M1", "Unit")]
    public async Task DiscoverTargets_OnlyHarness_FiltersToSupportedHarnessTargets()
    {
        using var workspace = new TestWorkspace();
        var supportedCaps = new Dictionary<string, Capability>
        {
            ["eventpipe"] = new(CapabilityState.Unknown, "test"),
            ["harness"] = new(CapabilityState.Supported, "verified"),
            ["native_inspection"] = new(CapabilityState.Unsupported, "test")
        };
        var unknownCaps = new Dictionary<string, Capability>
        {
            ["eventpipe"] = new(CapabilityState.Unknown, "test"),
            ["harness"] = new(CapabilityState.Unknown, "unverified"),
            ["native_inspection"] = new(CapabilityState.Unsupported, "test")
        };
        var stub = new StubTargetRegistry([
            new(new("target-h", 3001, 1, "target-h", "10.0.0", "X64"), "ScratchBench", supportedCaps),
            new(new("target-other", 3002, 2, "target-other", "10.0.0", "X64"), "UnrelatedApp", unknownCaps)
        ]);
        await using var service = new LabService(workspace.Root, targetRegistry: stub);
        var tools = new LabTools(service);

        var harnessOnly = await tools.Discover(new DiscoverTargets(OnlyHarness: true));
        Assert.Equal("ok", harnessOnly.Status);
        var rows = harnessOnly.Data!.Value.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("target-h", rows[0].GetProperty("target_id").GetString());
    }

    private static async Task<string> SeedStackReportAsync(LabService service, StackEvidence evidence)
    {
        string id = Wire.Id("stack-analysis");
        var report = new StackAnalysisReport(
            id, "cap-test", "art-trace", "prof-hash", StackParser.Version,
            new StackAnalysisPolicy(), evidence,
            new EvidenceQuality("sampled_capture", "none_reported", StackParser.Version, [], evidence.SymbolCoverage),
            0);
        var sealedReport = await service.Artifacts.WriteJsonAsync(id, report, "traceevent-stack/1");
        service.Catalog.Put(sealedReport.Id, "artifact", sealedReport);
        service.Catalog.Put(id, "stack_analysis", new StackAnalysisIndex(id, report.CaptureId, sealedReport.Id, evidence.ObservedSamples, evidence.Methods.Count, evidence.SymbolCoverage, report.Quality));
        return id;
    }
}

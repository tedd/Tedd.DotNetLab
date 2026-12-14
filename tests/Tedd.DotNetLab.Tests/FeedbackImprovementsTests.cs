using System.Diagnostics;
using System.Text.Json;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Application;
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

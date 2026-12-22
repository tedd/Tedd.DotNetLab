using System.Text.Json;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class CatalogErgonomicsTests
{
    [Fact, Case("UT-CATALOG-REPO-001", "FR-CATALOG-SCOPE", "M1", "Unit")]
    public async Task InvestigationsAndWorkItems_FilterByRepositoryStatusPrefixSortAndCompact()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var tools = new LabTools(service);

        // Create investigations across two repositories with >96 char area/approach keys.
        string longArea = "sqlite-vdbe-insert-path-" + new string('a', 90);
        Assert.True(longArea.Length > 96 && longArea.Length <= 160);

        var inv1 = await tools.Experiment(new RecordInvestigation(longArea, "remove-ref-spills", "supported", "Saved 8.3%.", Repository: "Tedd.Sqlite"));
        Assert.Equal("ok", inv1.Status);
        var inv2 = await tools.Experiment(new RecordInvestigation("forcecraft-lod", "outline-closures", "in_progress", "Testing.", Repository: "Forcecraft"));
        Assert.Equal("ok", inv2.Status);

        // Scope to tedd.sqlite
        var scoped = await tools.Query(new QueryInvestigations(Repository: "tedd.sqlite", Compact: true, Sort: "recent"));
        Assert.Equal("ok", scoped.Status);
        var rows = scoped.Data!.Value.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("tedd.sqlite", rows[0].GetProperty("repository").GetString());

        // All repositories with status filter
        var allInProgress = await tools.Query(new QueryInvestigations(AllRepositories: true, Status: "in_progress", Compact: true));
        Assert.Equal("ok", allInProgress.Status);
        Assert.Equal(1, allInProgress.Data!.Value.GetProperty("rows").GetArrayLength());
        Assert.Equal("forcecraft-lod", allInProgress.Data!.Value.GetProperty("rows")[0].GetProperty("area").GetString());

        // Create work items & test patch-style revise_work_item
        var wi1Resp = await tools.Experiment(new CreateWorkItem("Eliminate CHKCAST in yy_reduce", 10, [], [], Repository: "tedd.sqlite"));
        Assert.Equal("ok", wi1Resp.Status);
        string wi1Id = wi1Resp.Data!.Value.GetProperty("id").GetString()!;

        var hypResp = await tools.Experiment(new CreateHypothesis("Remove cast", "-5% ns", []));
        string hypId = hypResp.Data!.Value.GetProperty("id").GetString()!;

        // Patch ONLY state + append_evidence_ids without resending question/priority/dependencies!
        var patchResp = await tools.Experiment(new ReviseWorkItem(wi1Id, State: "done", AppendEvidenceIds: [hypId]));
        Assert.Equal("ok", patchResp.Status);
        Assert.Equal("done", patchResp.Data!.Value.GetProperty("state").GetString());
        Assert.Equal("Eliminate CHKCAST in yy_reduce", patchResp.Data!.Value.GetProperty("question").GetString());
        Assert.Equal(10, patchResp.Data!.Value.GetProperty("priority").GetInt32());
        Assert.Equal(hypId, patchResp.Data!.Value.GetProperty("evidence_ids")[0].GetString());

        // List work_items and hypotheses via dedicated views
        var wiList = await tools.Query(new QueryWorkItems(Repository: "tedd.sqlite", Status: "done", Compact: true));
        Assert.Equal("ok", wiList.Status);
        Assert.Equal(1, wiList.Data!.Value.GetProperty("rows").GetArrayLength());

        var hypList = await tools.Query(new QueryHypotheses(Status: "proposed", Compact: true));
        Assert.Equal("ok", hypList.Status);
        Assert.Equal(1, hypList.Data!.Value.GetProperty("rows").GetArrayLength());

        // Workspace discovery lists known repositories
        var wsInfo = await tools.Discover(new DiscoverWorkspace());
        Assert.Equal("ok", wsInfo.Status);
        var repos = wsInfo.Data!.Value.GetProperty("known_repositories").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("tedd.sqlite", repos);
        Assert.Contains("forcecraft", repos);
    }

    [Fact, Case("UT-MCP-ERGONOMICS-001", "FR-MCP-ERGONOMICS", "M1", "Unit")]
    public async Task McpValidationErrorsNameFields_AutoDefaultFamilySize_AndFixArtifactOnCaptureId()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var tools = new LabTools(service);

        // 1. Invalid investigation status lists exact allowed values
        var badStatus = await tools.Experiment(new RecordInvestigation("area", "approach", "completed", "notes"));
        Assert.Equal("error", badStatus.Status);
        Assert.Contains("in_progress", badStatus.Message);
        Assert.Contains("supported", badStatus.Message);

        // 2. Invalid epoch names expected_target_epoch
        var badEpoch = await tools.Run(new StartCapture("t1", "bad", "cpu-diagnostic", 5, "k1"));
        Assert.Equal("error", badEpoch.Status);
        Assert.Contains("expected_target_epoch", badEpoch.Message);

        // 3. CreatePlan with guardrail and omitted Analysis auto-defaults family_size = 2!
        var allocPolicy = ObjectiveTests.Allocation();
        var planResp = await tools.Experiment(new CreatePlan("s1", "1", "hash", ["baseline", "candidate"],
            GuardrailMetrics: [allocPolicy.Metric], GuardrailPolicies: [allocPolicy]));
        Assert.Equal("ok", planResp.Status);
        Assert.Equal(2, planResp.Data!.Value.GetProperty("analysis").GetProperty("family_size").GetInt32());

        // 4. lab.inspect(action="artifact") with a capture ID returns structured error pointing to artifact_id
        var art = await service.Artifacts.WriteJsonAsync("cap-art", new { ok = true }, "test/v1");
        service.Catalog.Put(art.Id, "artifact", art);
        var cap = new Capture("cap-test-1", new("t", 1, 1, "t", "10.0.12", "X64"),
            Domain.Profiles.Resolve("cpu-diagnostic"), CaptureState.Sealed, art.Id, null, DateTimeOffset.UtcNow);
        service.Catalog.Put(cap.Id, "capture", cap);

        var badInspect = await tools.Inspect(new InspectArtifact(cap.Id));
        Assert.Equal("error", badInspect.Status);
        Assert.Equal("invalid_request", badInspect.Code);
        Assert.Contains(art.Id, badInspect.Message);

        // 5. view="record" with include_assembly_hashes=false strips assembly_hashes map
        var fakeHashes = Enumerable.Range(0, 60).ToDictionary(i => $"Asm{i}.dll", i => $"hash{i}");
        service.Catalog.Put("ind-test-1", "individual_latency_run", new
        {
            id = "ind-test-1",
            runtime = new { assembly_hashes = fakeHashes },
            summary = new { p50 = 100.0, p99 = 150.0 }
        });
        var compactRec = await tools.Query(new QueryRecord("ind-test-1", IncludeAssemblyHashes: false));
        Assert.Equal("ok", compactRec.Status);
        string compactJson = compactRec.Data!.Value.GetProperty("json").GetString()!;
        Assert.Contains("_omitted_count", compactJson);
        Assert.DoesNotContain("Asm59.dll", compactJson);
    }
}

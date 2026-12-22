using System.Text.Json;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class StackSlicingNativeSymbolsAndDiffTests
{
    [Fact, Case("UT-NATIVE-SYMBOLS-001", "FR-NATIVE-SYMBOLS", "M1", "Unit")]
    public void NativeSymbolResolver_ResolvesLocalPeExportsAndModuleRvaFallback()
    {
        var resolver = new NativeSymbolResolver();
        if (OperatingSystem.IsWindows())
        {
            string kernel32 = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
            Assert.True(File.Exists(kernel32));
            // Read an actual export RVA by probing a known offset range or verify non-null module resolution
            var (name, res) = resolver.Resolve(kernel32, "kernel32.dll", 0x7FF800000000UL, 0x7FF800001000UL);
            Assert.NotNull(name);
            Assert.StartsWith("kernel32!", name, StringComparison.OrdinalIgnoreCase);
            Assert.True(res is "native_export" or "native_module_rva");
        }

        // Missing file path still provides module+RVA fallback
        var (fallbackName, fallbackRes) = resolver.Resolve(null, "vulkan-1.dll", 0x10000UL, 0x10420UL);
        Assert.Equal("vulkan-1!+0x420", fallbackName);
        Assert.Equal("native_module_rva", fallbackRes);

        // StackAccumulator accepts native_export and native_module_rva while rejecting guessed unresolved name
        var acc = new StackAccumulator();
        acc.Add([
            new SampleFrame("f-exp", "vulkan-1!vkQueuePresentKHR", "vulkan-1.dll", "native_export", 0x10420UL),
            new SampleFrame("f-rva", "skia!+0x120", "skia.dll", "native_module_rva", 0x20120UL),
            new SampleFrame("f-man", "Game.Render()", "Game.dll", "managed_rundown", 0x30000UL, 0x06000001)
        ]);
        var snap = acc.Snapshot();
        Assert.Equal(1, snap.ObservedSamples);
        Assert.Equal(2, snap.ResolvedFrameOccurrences); // native_export + managed_rundown count as exact resolved symbols

        Assert.Equal("invalid_stack", Assert.Throws<LabException>(() =>
            acc.Add([new SampleFrame("f-bad", "guessed", "mod", "unresolved", 0x1UL)])).Code);
    }

    [Fact, Case("UT-RESPONSIVENESS-PROFILE-001", "FR-RESPONSIVENESS", "M1", "Unit")]
    public void ResponsivenessProfile_EnablesWaitHandleKeywordAndWaitsDataClass()
    {
        var profile = Profiles.Resolve("responsiveness-diagnostic");
        Assert.Contains("waits", profile.DataClasses);
        Assert.Contains("contention", profile.DataClasses);
        Assert.Contains("samples", profile.DataClasses);
        Assert.Contains("custom_markers", profile.DataClasses);
        var clrProvider = profile.Providers.Single(p => p.Name == "Microsoft-Windows-DotNETRuntime");
        Assert.True((clrProvider.Keywords & 0x40000000L) != 0, "WaitHandle keyword 0x40000000 must be enabled.");
    }

    [Fact, Case("UT-THREAD-SLICE-001", "FR-STACK-SLICING", "M1", "Unit")]
    public async Task ThreadSlicesAndThreadsView_IsolateMainThreadFromBackgroundWorkers()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        var uiFrame = new SampleFrame("f-ui", "GameUiView.IsOutsideInventory()", "Game", "managed_rundown", 0x1000, 1);
        var workerFrame = new SampleFrame("f-worker", "ChunkRepackager.Loop()", "Game", "managed_rundown", 0x2000, 2);

        var globalEvidence = new StackEvidence(100, 0, 0, 100, 100, 1.0,
            [new SampledMethod(workerFrame, 95, 95, 0.95, 0.95), new SampledMethod(uiFrame, 5, 5, 0.05, 0.05)], []);
        var threads = new[]
        {
            new ThreadStackSummary(200, "ChunkWorker", 95, 0.95, 95, 0, 0, [new ThreadTopMethod("f-worker", workerFrame.Name!, 95, 95)]),
            new ThreadStackSummary(100, "MainRenderThread", 5, 0.05, 5, 0, 0, [new ThreadTopMethod("f-ui", uiFrame.Name!, 5, 5)])
        };
        var slices = new[]
        {
            new ThreadStackSlice(200, "ChunkWorker", 95, [new SampledMethod(workerFrame, 95, 95, 1.0, 1.0)]),
            new ThreadStackSlice(100, "MainRenderThread", 5, [new SampledMethod(uiFrame, 5, 5, 1.0, 1.0)])
        };

        var report = new StackAnalysisReport("stack-slice-1", "cap-1", "art-1", "ph", StackParser.Version,
            new StackAnalysisPolicy(), globalEvidence, new EvidenceQuality("sampled_capture", "none_reported", StackParser.Version, []),
            0, Threads: threads, ThreadSlices: slices);
        var art = await service.Artifacts.WriteJsonAsync("seed-slice", report, StackParser.Version);
        service.Catalog.Put(art.Id, "artifact", art);
        service.Catalog.Put(report.Id, "stack_analysis", new StackAnalysisIndex(report.Id, "cap-1", art.Id, 100, 2, 1.0, report.Quality));

        var tools = new LabTools(service);

        // view="threads" exposes per-thread breakdown
        var threadsResp = await tools.Query(new QueryThreads(report.Id));
        Assert.Equal("ok", threadsResp.Status);
        Assert.Equal(2, threadsResp.Data!.Value.GetProperty("total_threads").GetInt32());

        // Hotspots sliced by thread_name="MainRender" returns ONLY UI thread's method!
        var mainHotspots = await tools.Query(new QueryHotspots(report.Id, Ranking: "self", ThreadName: "MainRender"));
        Assert.Equal("ok", mainHotspots.Status);
        var rows = mainHotspots.Data!.Value.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("f-ui", rows[0].GetProperty("frame").GetProperty("id").GetString());
    }

    [Fact, Case("UT-TIMELINE-CORR-DIFF-001", "FR-TIMELINE-DIFF", "M1", "Unit")]
    public async Task TimelineMarkerCorrelationAndCompareAnalyses_AlignEventsAndNormalizeDurations()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        // Baseline: 10s capture with heavy allocations (200 MB/s), 100 ms GC pause, slow frame marker at t=500ms (45ms frame)
        var baseSummary = new TraceSummary(
            "analysis-base", "cap-base", "art-base", "ph", TraceAnalyzer.Version,
            new EvidenceQuality("parsed_capture", "none_reported", TraceAnalyzer.Version, []),
            [new GcCycle(1, 1, 2, "AllocSmall", "NonConcurrentGC", 480.0, 520.0)],
            [new TimeInterval(480.0, 520.0, "SuspendForGC")],
            [
                new AllocationSample(490.0, 1_000_000, "LodNode[]"),
                new AllocationSample(510.0, 500_000, "DisplayClassClosure")
            ],
            [], [], 0, new Dictionary<string, long>(),
            TraceBounds: new TimeInterval(0.0, 10_000.0, "observed_event_bounds"),
            ContentionSummary: new ContentionDiagnosticsSummary(100, 100, 0, 500.0, 40.0),
            Contentions: [new ContentionEvent(100, "Managed", 485.0, 12.0)],
            WaitSummary: new WaitDiagnosticsSummary(5, 80.0, 25.0),
            Waits: [new WaitEvent(100, "MonitorWait", 495.0, 20.0)],
            CustomMarkers:
            [
                new CustomMarkerEvent("Forcecraft.Frame", "FrameEnd", 100, 525.0, 45.0, new Dictionary<string, string> { ["Phase"] = "InventoryOpen" }),
                new CustomMarkerEvent("Forcecraft.Frame", "FrameEnd", 100, 600.0, 8.0, new Dictionary<string, string> { ["Phase"] = "Idle" })
            ]);

        // Candidate: 20s capture (2x longer!) where DisplayClassClosure vanished (0 B) and LodNode[] dropped 80% per second!
        var candSummary = new TraceSummary(
            "analysis-cand", "cap-cand", "art-cand", "ph", TraceAnalyzer.Version,
            new EvidenceQuality("parsed_capture", "none_reported", TraceAnalyzer.Version, []),
            [], [],
            [
                new AllocationSample(500.0, 400_000, "LodNode[]"), // 20 KB/s vs 100 KB/s baseline = -80%!
                new AllocationSample(600.0, 100_000, "NewSmallBuffer")
            ],
            [], [], 0, new Dictionary<string, long>(),
            TraceBounds: new TimeInterval(0.0, 20_000.0, "observed_event_bounds"),
            ContentionSummary: new ContentionDiagnosticsSummary(40, 40, 0, 100.0, 5.0));

        async Task SeedTrace(TraceSummary s)
        {
            var art = await service.Artifacts.WriteJsonAsync(s.Id, s, TraceAnalyzer.Version);
            service.Catalog.Put(art.Id, "artifact", art);
            service.Catalog.Put(s.Id, "analysis", new AnalysisIndex(s.Id, s.CaptureId, art.Id, s.ParserVersion, s.Quality));
        }
        await SeedTrace(baseSummary);
        await SeedTrace(candSummary);

        var tools = new LabTools(service);

        // 1. Timeline buckets align GC + alloc + contention + wait + marker into [400, 600) ms
        var tlResp = await tools.Query(new QueryTimeline("analysis-base", BucketMilliseconds: 100.0));
        Assert.Equal("ok", tlResp.Status);
        Assert.True(tlResp.Data!.Value.GetProperty("active_buckets").GetInt32() >= 2);

        // 2. Marker correlation for slow frames >= 20 ms finds ONLY InventoryOpen and correlates its 40ms GC pause + 1.5MB allocs + wait!
        var corrResp = await tools.Query(new QueryMarkerCorrelation("analysis-base", ProviderFilter: "Forcecraft", MinimumDurationMilliseconds: 20.0));
        Assert.Equal("ok", corrResp.Status);
        var corrRows = corrResp.Data!.Value.GetProperty("rows");
        Assert.Equal(1, corrRows.GetArrayLength());
        Assert.Equal(40.0, corrRows[0].GetProperty("overlapping_suspension_milliseconds").GetDouble(), 1);
        Assert.Equal(1_500_000, long.Parse(corrRows[0].GetProperty("overlapping_allocation_bytes").GetString()!));
        Assert.Equal(1, corrRows[0].GetProperty("overlapping_waits").GetInt32());

        // 3. compare_analyses normalizes 10s vs 20s duration cleanly, flags DisplayClassClosure as "vanished" and NewSmallBuffer as "new"!
        var diffResp = await tools.Query(new QueryCompareAnalyses("analysis-base", "analysis-cand", NormalizeByDuration: true));
        Assert.Equal("ok", diffResp.Status);
        Assert.True(diffResp.Data!.Value.GetProperty("normalized_by_duration").GetBoolean());
        var imps = diffResp.Data!.Value.GetProperty("top_improvements").EnumerateArray().ToArray();
        Assert.Contains(imps, i => i.GetProperty("key").GetString() == "DisplayClassClosure" && i.GetProperty("direction").GetString() == "vanished");
        Assert.Contains(imps, i => i.GetProperty("key").GetString() == "LodNode[]" && i.GetProperty("delta_percent").GetDouble() < -75.0);
        var regs = diffResp.Data!.Value.GetProperty("top_regressions").EnumerateArray().ToArray();
        Assert.Contains(regs, r => r.GetProperty("key").GetString() == "NewSmallBuffer" && r.GetProperty("direction").GetString() == "new");
    }
}

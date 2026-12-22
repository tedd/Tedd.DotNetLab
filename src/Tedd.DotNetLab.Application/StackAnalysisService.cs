using System.Globalization;
using System.Text.Json.Serialization;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record StackAnalysisPolicy(int MaximumEvents=250000,int MaximumSamples=100000,int MaximumDepth=256,int MaximumMethods=10000,
    long MaximumRawBytes=134217728,long MaximumTemporaryBytes=536870912,int MaximumDurationSeconds=300,
    double? StartMilliseconds=null,double? EndMilliseconds=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? ThreadIds=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ThreadNameFilter=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] MarkerWindowFilter? MarkerFilter=null,
    bool ResolveNativeSymbols=true);
public record StackAnalysisReport(string Id,string CaptureId,string TraceArtifactId,string ProfileHash,string ParserVersion,
    StackAnalysisPolicy Policy,StackEvidence Evidence,EvidenceQuality Quality,long OtherProcessSamples,
    string Version="sampled-stack-report/v1",IReadOnlyDictionary<string,long>? IndexedEventCounts=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] TraceParserExecution? ParserExecution=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] AllocationStackEvidence? AllocationEvidence=null,
    string SourceKind="cpu_samples",
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ThreadStackSummary>? Threads=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ThreadStackSlice>? ThreadSlices=null);
public record StackAnalysisIndex(string Id,string CaptureId,string ArtifactId,long ObservedSamples,int Methods,double? SymbolCoverage,EvidenceQuality Quality);
public record SampledNeighbor(SampleFrame Frame,long SampleCount,double ShareOfMethodInclusive,double ShareOfObservedSamples);
public record SampledMethodQuery(string Selector,Availability Status,long ObservedSamples,IReadOnlyList<SampledMethod> Matches,long? SelectedSelfCount,long? SelectedInclusiveCount,
    string Meaning="No match means zero observed selected samples, not proof that the method never executed. Selection filters retained evidence after capture; it does not change provider enablement or reduce producer emission cost. No invocation or per-call duration inference is made.",
    Provenance? Provenance=null,string Filtering="post_capture_exact_method_identity_or_name",
    string SampleDenominator="all_observed_samples_in_the_retained_analysis",
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SampledNeighbor>? TopCallers=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SampledNeighbor>? TopCallees=null);

public sealed partial class LabService
{
    public Operation StartStackAnalysis(string captureId,string key,StackAnalysisPolicy? policy=null)
    {
        policy??=new();
        if(policy.MaximumEvents is <1 or >1000000||policy.MaximumSamples is <1 or >1000000||policy.MaximumDepth is <1 or >1024||policy.MaximumMethods is <1 or >100000||
            policy.MaximumRawBytes is <1 or >536870912||policy.MaximumTemporaryBytes is <1048576 or >2147483648||policy.MaximumDurationSeconds is <1 or >600||
            policy.MaximumDurationSeconds>Limits.MaximumDurationSeconds||policy.StartMilliseconds.HasValue!=policy.EndMilliseconds.HasValue||
            policy.StartMilliseconds is double start&&(!double.IsFinite(start)||start<0||!double.IsFinite(policy.EndMilliseconds!.Value)||policy.EndMilliseconds<=start))
            throw new LabException("invalid_plan","Invalid bounded stack-analysis policy.");
        if(policy.ThreadIds is { Count:>64 })
            throw new LabException("invalid_plan","At most 64 thread_ids may be filtered at once.");
        if(policy.MarkerFilter is { } mf && (string.IsNullOrWhiteSpace(mf.ProviderName)||!double.IsFinite(mf.PaddingMilliseconds)||mf.PaddingMilliseconds is <0 or >5000))
            throw new LabException("invalid_plan","Invalid marker_filter in stack-analysis policy.");
        if(policy.MaximumEvents>Limits.MaximumParserEvents||policy.MaximumRawBytes>Limits.MaximumCaptureBytes)
            throw new LabException("resource_limit","Stack analysis exceeds the workspace parser event/input policy.");
        var capture=Record<Capture>(captureId,"capture");
        if(!(capture.Profile.DataClasses.Contains("samples")||capture.Profile.DataClasses.Contains("allocation_samples"))||capture.ArtifactId is null)
            throw new LabException("not_collected","Capture has no retained stack-sampling or allocation-sampling provider.");
        var artifact=Record<Artifact>(capture.ArtifactId,"artifact");
        if(artifact.Length>policy.MaximumRawBytes) throw new LabException("resource_limit","Raw trace exceeds the stack conversion byte budget.");
        string scope="stack-analysis-"+capture.Id;
        return Start("stack_analysis",new(scope,0,0,scope,"workspace","local"),key,Wire.Hash(new { captureId,artifact.Hash,policy }),async(operation,cancellation)=>
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(TimeSpan.FromSeconds(policy.MaximumDurationSeconds));
            using var permit=await activityScheduler.EnterParserAsync(deadline.Token);
            string raw=await Artifacts.VerifiedPathAsync(artifact,deadline.Token);
            long free=DiskSpace.AvailableBytes(Catalog.Root);
            if(free<Limits.DiskReserveBytes||policy.MaximumTemporaryBytes>free-Limits.DiskReserveBytes)
                throw new LabException("resource_limit","Stack conversion would violate the workspace disk reserve.");
            string output=Artifacts.CreateIncoming(operation.Id);
            var workerPolicy=new TraceParserPolicy(policy.MaximumRawBytes,Limits.MaximumParserMemoryBytes,
                Math.Min(policy.MaximumDurationSeconds,Limits.MaximumParserDurationSeconds),policy.MaximumEvents,Limits.MaximumParserOutputBytes);
            var stackPolicy=new StackParserPolicy(policy.MaximumEvents,policy.MaximumSamples,policy.MaximumDepth,policy.MaximumMethods,
                policy.MaximumRawBytes,policy.MaximumTemporaryBytes,policy.MaximumDurationSeconds,policy.StartMilliseconds,policy.EndMilliseconds,
                policy.ThreadIds,policy.ThreadNameFilter,policy.MarkerFilter,policy.ResolveNativeSymbols);
            StackParserResult parsed; TraceParserExecution execution;
            try
            {
                (parsed,execution)=await traceParser.AnalyzeStacksAsync(new(Wire.Version,Catalog.Root,raw,artifact,capture,output,workerPolicy,"stacks",stackPolicy),deadline.Token);
            }
            catch(Exception error) when(error is not OutOfMemoryException)
            {
                Catalog.Put(operation.Id+"-stack-failure","stack_analysis_failure",new { phase="isolated_worker",error_type=error.GetType().Name,
                    code=error is LabException lab?lab.Code:"stack_parser_failed" }); throw;
            }
            var evidence=parsed.Evidence; var quality=parsed.Quality;
            string idReport=Wire.Id("stack-analysis"); var report=new StackAnalysisReport(idReport,capture.Id,artifact.Id,capture.Profile.Hash,StackParser.Version,
                policy,evidence,quality,parsed.OtherProcessSamples,IndexedEventCounts:parsed.IndexedEventCounts,ParserExecution:execution,
                AllocationEvidence:parsed.AllocationEvidence,SourceKind:parsed.SourceKind,
                Threads:parsed.Threads,ThreadSlices:parsed.ThreadSlices);
            var sealedReport=await Artifacts.WriteJsonAsync(operation.Id,report,"traceevent-stack/1",limit:67108864,cancellation:deadline.Token);
            Upsert(sealedReport.Id,"artifact",sealedReport); Catalog.Pin(sealedReport.Id,"sampled_stack_report");
            var index=new StackAnalysisIndex(idReport,capture.Id,sealedReport.Id,evidence.ObservedSamples,evidence.Methods.Count,evidence.SymbolCoverage,quality);
            Catalog.Put(index.Id,"stack_analysis",index); Catalog.Transition(operation.Id,OperationState.Completed,index.Id); return true;
        });
    }
    public async Task<StackAnalysisReport> StackAnalysisAsync(string id)
    {
        var index=Record<StackAnalysisIndex>(id,"stack_analysis"); var artifact=Record<Artifact>(index.ArtifactId,"artifact");
        if(artifact.Length>67108864) throw new LabException("resource_limit","Stack report exceeds its read budget.");
        return Wire.Deserialize<StackAnalysisReport>(await File.ReadAllTextAsync(await Artifacts.VerifiedPathAsync(artifact)));
    }

    public async Task<StackAnalysisReport> ResolveSlicedStackReportAsync(string id, int? threadId = null, string? threadName = null,
        double? startMilliseconds = null, double? endMilliseconds = null, CancellationToken cancellation = default)
    {
        var report = await StackAnalysisAsync(id);
        bool hasTimeOverride = startMilliseconds.HasValue || endMilliseconds.HasValue;
        if (hasTimeOverride && (!startMilliseconds.HasValue || !endMilliseconds.HasValue ||
            !double.IsFinite(startMilliseconds.Value) || !double.IsFinite(endMilliseconds.Value) ||
            startMilliseconds.Value < 0 || endMilliseconds.Value <= startMilliseconds.Value))
        {
            throw new LabException("invalid_request", "Both start_milliseconds (>= 0) and end_milliseconds (> start_milliseconds) are required for time-window slicing.");
        }
        bool hasThreadOverride = threadId.HasValue || !string.IsNullOrWhiteSpace(threadName);
        if (!hasTimeOverride && !hasThreadOverride)
            return report;

        // Fast path: thread-only slice served directly from precomputed ThreadSlices without re-parsing trace!
        if (!hasTimeOverride && hasThreadOverride && report.ThreadSlices is { Count: > 0 } slices)
        {
            var matchedSlices = slices.Where(s =>
                (!threadId.HasValue || s.ThreadId == threadId.Value) &&
                (string.IsNullOrWhiteSpace(threadName) ||
                 (!string.IsNullOrEmpty(s.ThreadName) && s.ThreadName.Contains(threadName, StringComparison.OrdinalIgnoreCase)) ||
                 s.ThreadId.ToString(CultureInfo.InvariantCulture).Contains(threadName, StringComparison.OrdinalIgnoreCase))).ToArray();

            if (matchedSlices.Length == 1)
            {
                var slice = matchedSlices[0];
                var slicedEvidence = report.Evidence with
                {
                    ObservedSamples = slice.ObservedSamples,
                    Methods = slice.Methods,
                    Edges = slice.Edges
                };
                return report with { Evidence = slicedEvidence, AllocationEvidence = slice.AllocationEvidence ?? report.AllocationEvidence };
            }
            if (matchedSlices.Length > 1)
            {
                return MergeThreadSlices(report, matchedSlices);
            }
            // If report has Threads list and none of the observed threads match, return empty slice immediately instead of re-parsing!
            if (report.Threads is { Count: > 0 } && !report.Threads.Any(t =>
                (!threadId.HasValue || t.ThreadId == threadId.Value) &&
                (string.IsNullOrWhiteSpace(threadName) ||
                 (!string.IsNullOrEmpty(t.ThreadName) && t.ThreadName.Contains(threadName, StringComparison.OrdinalIgnoreCase)))))
            {
                return report with
                {
                    Evidence = report.Evidence with { ObservedSamples = 0, Methods = [], Edges = [] },
                    AllocationEvidence = report.AllocationEvidence is null ? null : new AllocationStackEvidence(0, 0, [], report.AllocationEvidence.Warnings)
                };
            }
        }

        // Fallback: re-slice the raw trace in the isolated worker with narrowed policy.
        var capture = Record<Capture>(report.CaptureId, "capture");
        if (capture.ArtifactId is null)
            throw new LabException("not_collected", "Capture has no retained raw trace artifact for dynamic slicing.");
        var rawArtifact = Record<Artifact>(capture.ArtifactId, "artifact");
        string rawPath = await Artifacts.VerifiedPathAsync(rawArtifact, cancellation);
        string tempOutput = Artifacts.CreateIncoming("slice-" + Wire.Id("tmp"));
        try
        {
            using var permit = await activityScheduler.EnterParserAsync(cancellation);
            var basePolicy = report.Policy;
            var stackPolicy = new StackParserPolicy(
                basePolicy.MaximumEvents, basePolicy.MaximumSamples, basePolicy.MaximumDepth, basePolicy.MaximumMethods,
                basePolicy.MaximumRawBytes, basePolicy.MaximumTemporaryBytes, Math.Min(60, basePolicy.MaximumDurationSeconds),
                startMilliseconds ?? basePolicy.StartMilliseconds, endMilliseconds ?? basePolicy.EndMilliseconds,
                threadId.HasValue ? [threadId.Value] : basePolicy.ThreadIds,
                threadName ?? basePolicy.ThreadNameFilter,
                basePolicy.MarkerFilter, basePolicy.ResolveNativeSymbols);
            var workerPolicy = new TraceParserPolicy(basePolicy.MaximumRawBytes, Limits.MaximumParserMemoryBytes,
                Math.Min(60, Limits.MaximumParserDurationSeconds), basePolicy.MaximumEvents, Limits.MaximumParserOutputBytes);
            var (parsed, _) = await traceParser.AnalyzeStacksAsync(
                new(Wire.Version, Catalog.Root, rawPath, rawArtifact, capture, tempOutput, workerPolicy, "stacks", stackPolicy), cancellation);
            return report with
            {
                Evidence = parsed.Evidence,
                AllocationEvidence = parsed.AllocationEvidence,
                Threads = parsed.Threads,
                ThreadSlices = parsed.ThreadSlices
            };
        }
        finally
        {
            try { if (File.Exists(tempOutput)) File.Delete(tempOutput); } catch { }
        }
    }

    private static StackAnalysisReport MergeThreadSlices(StackAnalysisReport report, ThreadStackSlice[] slices)
    {
        long totalSamples = slices.Sum(s => s.ObservedSamples);
        var byId = new Dictionary<string, (SampleFrame Frame, long Self, long Incl)>(StringComparer.Ordinal);
        foreach (var s in slices)
        {
            foreach (var m in s.Methods)
            {
                if (byId.TryGetValue(m.Frame.Id, out var cur))
                    byId[m.Frame.Id] = (cur.Frame, cur.Self + m.SelfCount, cur.Incl + m.InclusiveCount);
                else
                    byId[m.Frame.Id] = (m.Frame, m.SelfCount, m.InclusiveCount);
            }
        }
        var mergedMethods = byId.Values
            .Select(v => new SampledMethod(v.Frame, v.Self, v.Incl,
                totalSamples > 0 ? (double)v.Self / totalSamples : 0,
                totalSamples > 0 ? (double)v.Incl / totalSamples : 0))
            .OrderByDescending(m => m.InclusiveCount).ThenByDescending(m => m.SelfCount).ThenBy(m => m.Frame.Id, StringComparer.Ordinal)
            .ToArray();

        var edgeMap = new Dictionary<(string Caller, string Callee), long>();
        foreach (var s in slices)
        {
            if (s.Edges is null) continue;
            foreach (var e in s.Edges)
                edgeMap[(e.CallerId, e.CalleeId)] = edgeMap.GetValueOrDefault((e.CallerId, e.CalleeId)) + e.Count;
        }
        var mergedEdges = edgeMap.OrderByDescending(kv => kv.Value).Take(500)
            .Select(kv => new SampledCallEdge(kv.Key.Caller, kv.Key.Callee, kv.Value)).ToArray();

        AllocationStackEvidence? mergedAlloc = null;
        if (slices.Any(s => s.AllocationEvidence is not null))
        {
            long totB = slices.Sum(s => s.AllocationEvidence?.TotalSampledBytes ?? 0);
            long totT = slices.Sum(s => s.AllocationEvidence?.TotalTicks ?? 0);
            var types = slices.Where(s => s.AllocationEvidence is not null)
                .SelectMany(s => s.AllocationEvidence!.Types)
                .GroupBy(t => t.TypeName, StringComparer.Ordinal)
                .Select(g =>
                {
                    long b = g.Sum(x => x.SampledBytes);
                    long t = g.Sum(x => x.TickCount);
                    var stacks = g.SelectMany(x => x.TopCallStacks)
                        .OrderByDescending(c => c.SampledBytes).Take(10).ToArray();
                    return new AllocationTypeStackSummary(g.Key, b, t, totB > 0 ? (double)b / totB : 0, stacks);
                })
                .OrderByDescending(t => t.SampledBytes).ToArray();
            mergedAlloc = new AllocationStackEvidence(totB, totT, types, report.AllocationEvidence?.Warnings ?? []);
        }

        return report with
        {
            Evidence = report.Evidence with { ObservedSamples = totalSamples, Methods = mergedMethods, Edges = mergedEdges },
            AllocationEvidence = mergedAlloc ?? report.AllocationEvidence
        };
    }

    public async Task<object> QueryThreadsAsync(string id, int limit = 50, string? cursor = null)
    {
        if (limit is < 1 or > 200) throw new LabException("resource_limit", "Field 'limit' must be in [1, 200].");
        var report = await StackAnalysisAsync(id);
        var threads = report.Threads ?? [];
        int offset = string.IsNullOrWhiteSpace(cursor) ? 0 : int.Parse(cursor, CultureInfo.InvariantCulture);
        if (offset < 0 || offset > threads.Count) throw new LabException("invalid_cursor", "Invalid pagination cursor.");
        var rows = threads.Skip(offset).Take(limit).ToArray();
        string? nextCursor = offset + rows.Length < threads.Count ? (offset + rows.Length).ToString(CultureInfo.InvariantCulture) : null;
        return new
        {
            result_id = report.Id,
            capture_id = report.CaptureId,
            source_kind = report.SourceKind,
            observed_samples = report.Evidence.ObservedSamples,
            total_threads = threads.Count,
            rows,
            truncated = nextCursor is not null,
            next_cursor = nextCursor
        };
    }

    public async Task<SampledMethodQuery> SampledMethodAsync(string id,string selector,string matchMode="auto",int topCallers=15,int topCallees=15,
        int? threadId=null,string? threadName=null,double? startMilliseconds=null,double? endMilliseconds=null)
    {
        if(string.IsNullOrWhiteSpace(selector)||selector.Length>1024)
            throw new LabException("invalid_request","A bounded method identity, name, or substring is required.");
        if(matchMode is not ("auto" or "exact" or "substring"))
            throw new LabException("invalid_request","match_mode must be 'auto', 'exact', or 'substring'.");
        if(topCallers is <0 or >100||topCallees is <0 or >100)
            throw new LabException("resource_limit","top_callers and top_callees must be 0..100.");
        var report=await ResolveSlicedStackReportAsync(id,threadId,threadName,startMilliseconds,endMilliseconds);
        string filtering="post_capture_exact_method_identity_or_name";
        SampledMethod[] matches;
        if(matchMode=="substring")
        {
            filtering="post_capture_substring_name";
            matches=report.Evidence.Methods
                .Where(m=>m.Frame.Name is not null&&m.Frame.Name.Contains(selector,StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m=>m.InclusiveCount).ThenByDescending(m=>m.SelfCount).ThenBy(m=>m.Frame.Id,StringComparer.Ordinal)
                .Take(25).ToArray();
        }
        else
        {
            matches=report.Evidence.Methods.Where(m=>m.Frame.Id==selector||m.Frame.Name==selector).ToArray();
            if(matches.Length==0&&matchMode=="auto")
            {
                var sub=report.Evidence.Methods
                    .Where(m=>m.Frame.Name is not null&&m.Frame.Name.Contains(selector,StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m=>m.InclusiveCount).ThenByDescending(m=>m.SelfCount).ThenBy(m=>m.Frame.Id,StringComparer.Ordinal)
                    .Take(25).ToArray();
                if(sub.Length>0)
                {
                    matches=sub;
                    filtering="post_capture_substring_name";
                }
            }
        }
        bool exactAmbiguous=filtering=="post_capture_exact_method_identity_or_name"&&matches.Length>1;
        var status=exactAmbiguous?Availability.Invalid:report.Evidence.ObservedSamples>0?Availability.Partial:Availability.NotCollected;
        long? self=report.Evidence.ObservedSamples==0||exactAmbiguous?null:matches.Sum(m=>m.SelfCount);
        long? inclusive=report.Evidence.ObservedSamples==0||matches.Length>1?null:matches.Sum(m=>m.InclusiveCount);

        IReadOnlyList<SampledNeighbor>? callers=null;
        IReadOnlyList<SampledNeighbor>? callees=null;
        if(matches.Length>0&&report.Evidence.Edges is { Count:>0 } edges)
        {
            var matchedIds=new HashSet<string>(matches.Select(m=>m.Frame.Id),StringComparer.Ordinal);
            var frameById=report.Evidence.Methods.ToDictionary(m=>m.Frame.Id,m=>m.Frame,StringComparer.Ordinal);
            long denomInclusive=matches.Length==1?matches[0].InclusiveCount:matches.Sum(m=>m.InclusiveCount);
            long observed=report.Evidence.ObservedSamples;

            if(topCallers>0)
            {
                var callerCounts=new Dictionary<string,long>(StringComparer.Ordinal);
                foreach(var edge in edges)
                {
                    if(!matchedIds.Contains(edge.CalleeId)) continue;
                    if(matchedIds.Contains(edge.CallerId)&&matches.Length>1) continue;
                    callerCounts[edge.CallerId]=callerCounts.GetValueOrDefault(edge.CallerId)+edge.Count;
                }
                callers=callerCounts
                    .OrderByDescending(kv=>kv.Value).ThenBy(kv=>kv.Key,StringComparer.Ordinal)
                    .Take(topCallers)
                    .Where(kv=>frameById.ContainsKey(kv.Key))
                    .Select(kv=>new SampledNeighbor(frameById[kv.Key],kv.Value,
                        denomInclusive>0?(double)kv.Value/denomInclusive:0,
                        observed>0?(double)kv.Value/observed:0))
                    .ToArray();
            }
            if(topCallees>0)
            {
                var calleeCounts=new Dictionary<string,long>(StringComparer.Ordinal);
                foreach(var edge in edges)
                {
                    if(!matchedIds.Contains(edge.CallerId)) continue;
                    if(matchedIds.Contains(edge.CalleeId)&&matches.Length>1) continue;
                    calleeCounts[edge.CalleeId]=calleeCounts.GetValueOrDefault(edge.CalleeId)+edge.Count;
                }
                callees=calleeCounts
                    .OrderByDescending(kv=>kv.Value).ThenBy(kv=>kv.Key,StringComparer.Ordinal)
                    .Take(topCallees)
                    .Where(kv=>frameById.ContainsKey(kv.Key))
                    .Select(kv=>new SampledNeighbor(frameById[kv.Key],kv.Value,
                        denomInclusive>0?(double)kv.Value/denomInclusive:0,
                        observed>0?(double)kv.Value/observed:0))
                    .ToArray();
            }
        }

        return new(selector,status,report.Evidence.ObservedSamples,matches,self,inclusive,
            Provenance:new(report.CaptureId,report.TraceArtifactId,report.ParserVersion,report.ProfileHash),
            Filtering:filtering,
            TopCallers:callers,
            TopCallees:callees);
    }
}

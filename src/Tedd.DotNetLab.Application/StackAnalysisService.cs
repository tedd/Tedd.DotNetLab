using System.Text.Json.Serialization;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record StackAnalysisPolicy(int MaximumEvents=250000,int MaximumSamples=100000,int MaximumDepth=256,int MaximumMethods=10000,
    long MaximumRawBytes=134217728,long MaximumTemporaryBytes=536870912,int MaximumDurationSeconds=300,
    double? StartMilliseconds=null,double? EndMilliseconds=null);
public record StackAnalysisReport(string Id,string CaptureId,string TraceArtifactId,string ProfileHash,string ParserVersion,
    StackAnalysisPolicy Policy,StackEvidence Evidence,EvidenceQuality Quality,long OtherProcessSamples,
    string Version="sampled-stack-report/v1",IReadOnlyDictionary<string,long>? IndexedEventCounts=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] TraceParserExecution? ParserExecution=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] AllocationStackEvidence? AllocationEvidence=null,
    string SourceKind="cpu_samples");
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
                policy.MaximumRawBytes,policy.MaximumTemporaryBytes,policy.MaximumDurationSeconds,policy.StartMilliseconds,policy.EndMilliseconds);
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
                AllocationEvidence:parsed.AllocationEvidence,SourceKind:parsed.SourceKind);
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
    public async Task<SampledMethodQuery> SampledMethodAsync(string id,string selector,string matchMode="auto",int topCallers=15,int topCallees=15)
    {
        if(string.IsNullOrWhiteSpace(selector)||selector.Length>1024)
            throw new LabException("invalid_request","A bounded method identity, name, or substring is required.");
        if(matchMode is not ("auto" or "exact" or "substring"))
            throw new LabException("invalid_request","match_mode must be 'auto', 'exact', or 'substring'.");
        if(topCallers is <0 or >100||topCallees is <0 or >100)
            throw new LabException("resource_limit","top_callers and top_callees must be 0..100.");
        var report=await StackAnalysisAsync(id);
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

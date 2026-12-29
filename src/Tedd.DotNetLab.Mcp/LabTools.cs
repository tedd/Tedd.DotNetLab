using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using ModelContextProtocol.Server;

namespace Tedd.DotNetLab.Mcp;

public record LabResponse(string SchemaVersion,string Status,JsonElement? Data,string? Code,string? Message,string? Recovery);

public sealed class LabTools(LabService service)
{
    private static long Integer(string? input,string fieldName="value") => !string.IsNullOrWhiteSpace(input)&&long.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out long result)
        ?result:throw new LabException("invalid_request",$"Field '{fieldName}' must be a nonnegative decimal Int64 string (e.g. \"0\").");
    private static ulong UnsignedInteger(string? input,string fieldName="seed") => !string.IsNullOrWhiteSpace(input)&&ulong.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out ulong result)
        ?result:throw new LabException("invalid_request",$"Field '{fieldName}' must be a nonnegative decimal UInt64 string (e.g. \"42\").");
    private static long? Revision(string? input,string fieldName="expected_revision")=>input is null?null:Integer(input,fieldName);
    private static string ResolveAnalysisOrResultId(string? primary,string? alias,string primaryName,string aliasName)
    {
        bool hasPrimary=!string.IsNullOrWhiteSpace(primary);
        bool hasAlias=!string.IsNullOrWhiteSpace(alias);
        if(!hasPrimary&&!hasAlias)
            throw new LabException("invalid_request",$"Provide '{primaryName}' (or alias '{aliasName}').");
        if(hasPrimary&&hasAlias&&!string.Equals(primary,alias,StringComparison.Ordinal))
            throw new LabException("invalid_request",$"Conflicting '{primaryName}' ('{primary}') and '{aliasName}' ('{alias}'); provide only one.");
        return hasPrimary?primary!:alias!;
    }
    private static string? ResolveFilterAlias(string? primary,string? alias,string primaryName,string aliasName)
    {
        if(!string.IsNullOrWhiteSpace(primary)&&!string.IsNullOrWhiteSpace(alias)&&!string.Equals(primary,alias,StringComparison.Ordinal))
            throw new LabException("invalid_request",$"Conflicting '{primaryName}' and '{aliasName}'; provide only one.");
        return !string.IsNullOrWhiteSpace(primary)?primary:alias;
    }
    private async Task<LabResponse> Respond(Func<Task<object>> action)
    {
        try
        {
            object value=await action();
            var result=new LabResponse(Wire.Version,"ok",JsonSerializer.SerializeToElement(value,Wire.Json),null,null,null);
            byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(result,Wire.Json);
            if(bytes.Length>service.Limits.InlineBytes)
                result=result with { Data=await ArtifactReference(bytes,"lab_response") };
            if(Encoding.UTF8.GetByteCount(Wire.Serialize(result))>service.Limits.InlineBytes)
                throw new LabException("resource_limit","Response artifact reference exceeds the inline budget.");
            return result;
        }
        catch(LabException e) { return Error(e.Code,e.Message,e.Recovery); }
        catch(Exception e) when(e is JsonException or FormatException or OverflowException or ArgumentException)
        { return Error("invalid_request",$"Malformed request: {e.Message}"); }
    }
    private LabResponse Error(string code,string message,string? recovery=null)
    {
        string hint=recovery??RecoveryHints.ForCode(code);
        string text=message.Length<=4096?message:message[..4096];
        hint=hint.Length<=RecoveryHints.MaximumLength?hint:hint[..RecoveryHints.MaximumLength];
        var response=new LabResponse(Wire.Version,"error",null,code.Length<=128?code:"invalid_error",text,hint);
        while(JsonSerializer.SerializeToUtf8Bytes(response,Wire.Json).Length>service.Limits.InlineBytes)
        {
            if(text.Length>0) text=text.Length>1?text[..(text.Length/2)]:"";
            else hint=hint.Length>1?hint[..(hint.Length/2)]:"";
            response=response with { Message=text,Recovery=hint };
        }
        return response;
    }
    private Task<LabResponse> Respond(Func<object> action)=>Respond(()=>Task.FromResult(action()));
    private async Task<JsonElement> ArtifactReference(byte[] bytes,string resultKind)
    {
        var artifact=await service.RetainBoundedResultAsync(bytes);
        int sliceCount=Math.Clamp(((service.Limits.InlineBytes-512)*3)/4,1,48128);
        return JsonSerializer.SerializeToElement(new
        {
            representation="artifact",result_kind=resultKind,truncated=true,artifact_id=artifact.Id,
            artifact_hash=artifact.Hash,artifact_length=artifact.Length,content_type=artifact.MediaType,
            resource_uri=$"dotnetlab://artifacts/{artifact.Id}/0/{sliceCount}",
            read=new { tool="lab.query",request=new { view="artifact_slice",artifact_id=artifact.Id,offset="0",count=sliceCount } }
        },Wire.Json);
    }

        [Description("Discover local targets, qualified capabilities, capture profiles, or registered scenarios.")]
    public Task<LabResponse> Discover(DiscoverRequest request)=>Respond(async()=>request switch
    {
        DiscoverTargets targets=>TargetPage(targets),
        DiscoverProfiles=>Profiles.Names.Select(name=>new { name,capability=name=="targeted-probes"?"requires_verified_probe_plan":"managed",
            manifest=Profiles.Resolve(name) }).ToArray(),
        DiscoverScenarios scenarios=>await ScenarioDiscoveryAsync(scenarios),
        DiscoverCapabilities capabilities=>service.ResolveTarget(capabilities.TargetId,capabilities.ProcessId),
        DiscoverProfiler profiler=>await service.ProfilerAsync(service.ResolveTarget(profiler.TargetId).Identity.Id,CancellationToken.None),
        DiscoverWorkspace=>service.DiscoverWorkspaceInfo(),
        DiscoverCompatibility compatibility=>service.Compatibility(compatibility.TargetId is null?null:service.ResolveTarget(compatibility.TargetId).Identity.Id),
        DiscoverLockStatus lockStatus=>await service.MeasurementLockStatusAsync(lockStatus.Wait,lockStatus.TimeoutSeconds),
        DiscoverHostStatus hostStatus=>await service.HostStatusAsync(hostStatus.SampleMilliseconds),
        _=>throw new LabException("invalid_request","Invalid discovery action.")
    });

        [Description("Inspect retained records or artifact manifests. Live native inspection requires independent runtime certification.")]
    public Task<LabResponse> Inspect(InspectRequest request)=>Respond(async()=>request switch
    {
        InspectRecord record=>ReadRecordView(record.Id,Revision(record.Revision,"revision"),record.IncludeAssemblyHashes&&!record.Compact),
        InspectArtifact artifact=>ReadArtifactRecord(artifact.ArtifactId),
        InspectMethods methods=>await service.MethodsAsync(methods.ArtifactId,methods.Filter,methods.Limit,methods.Cursor),
        InspectIl il=>await service.StoredIlAsync(il.ArtifactId,il.MethodToken),
        InspectOfflineNative native=>await service.DecodeAsync(native.ArtifactId),
        InspectNativeDiff diff=>await service.DiffAsync(diff.OriginalArtifactId,diff.CandidateArtifactId,diff.Limit),
        InspectJitDisasmDiff diff=>service.DiffJitDisasm(diff.BaselineResultId,diff.CandidateResultId,diff.MethodSubstring,diff.HighestTierOnly),
        InspectDisasmFile file=>await service.ScoreDisasmFileAsync(file.FilePath,file.MethodSubstring,file.HighestTierOnly),
        InspectNative native=>await service.InspectLiveAsync(native.TargetId,native.MethodId,Integer(native.ExpectedTargetEpoch,"expected_target_epoch"),
            native.ModuleLoadId,CancellationToken.None),
        _=>throw new LabException("invalid_request","Invalid inspection action.")
    });

        [Description("Create or revise hypotheses and work items; register immutable candidate metadata and plans, including calibrated live benchmarks bound to a target epoch and modification; record manual decisions separately from engine evidence.")]
    public Task<LabResponse> Experiment(ExperimentRequest request)=>Respond(async()=>request switch
    {
        PrepareProfilerAttachment attach=>service.PrepareProfilerAttachment(attach.TargetId,Integer(attach.ExpectedTargetEpoch,"expected_target_epoch")),
        SetCodeSafetyMode safety=>service.SetCodeSafetyPolicy(safety.Mode,safety.Rationale,safety.UserApproved,Revision(safety.ExpectedRevision)),
        CreateHypothesis hypothesis=>service.Hypothesis(hypothesis.Mechanism,hypothesis.Prediction,hypothesis.EvidenceIds),
        ReviseHypothesis hypothesis=>service.ReviseHypothesis(hypothesis.Id,Revision(hypothesis.ExpectedRevision),
            hypothesis.Mechanism,hypothesis.Prediction,hypothesis.State,hypothesis.EvidenceIds,hypothesis.AppendEvidenceIds),
        CreateCandidate candidate=>service.Candidate(candidate.Name,candidate.BuildIdentity,candidate.Components),
        CreatePlan plan=>CreatePlanWithDefaults(plan),
        CreateBaseline baseline=>await service.CreateBaselineAsync(baseline.RunIds,baseline.Role),
        SetBaselineAlias alias=>service.SetBaselineAlias(alias.Name,alias.BaselineId,Revision(alias.ExpectedRevision)),
        PrepareExport export=>await service.PrepareExportAsync(export.RecordIds,export.ArtifactIds,export.PrivacyFiltered,Integer(export.MaximumBundleBytes),export.MaximumDurationSeconds),
        PrepareBundleImport import=>await service.PrepareBundleImportAsync(import.ArtifactId,Integer(import.MaximumDecompressedBytes),import.MaximumDurationSeconds),
        PrepareDeletion deletion=>service.PrepareDeletion(deletion.ArtifactIds,deletion.Reason),
        PrepareRetention retention=>service.PrepareRetention(new(Integer(retention.MaximumRawTraceBytes),retention.MaximumAgeDays)),
        PinEvidence pin=>service.PinEvidence(pin.ArtifactId,pin.OwnerId),
        PrepareReferenceRelease release=>service.PrepareReferenceRelease(release.Selection,release.Reason),
        CreateQuantilePlan quantile=>service.CreateQuantilePlan(quantile.Design),
        RegisterQuantileObservations observations=>await service.RegisterQuantileObservationsAsync(observations.PlanId,observations.ArtifactId),
        RegisterQuantileHarnessRuns runs=>await service.RegisterQuantileHarnessRunsAsync(runs.PlanId,runs.Blocks),
        CreateCompilationControl control=>await service.CreateCompilationControlAsync(control.CandidateId,control.ScenarioId,control.HarnessVariant,control.Blocks,control.OperationsPerRun,control.WarmupBatches,control.MaximumDurationSeconds),
        CreateNativeTrial trial=>await service.CreateNativeTrialAsync(trial.CandidateId,trial.CompilationControlId,trial.Blocks,ulong.Parse(trial.Seed,CultureInfo.InvariantCulture),trial.MaximumDurationSeconds),
        CreateLiveBenchmarkPlan live=>CompactLiveBenchmarkPlan(await service.CreateLiveBenchmarkPlanAsync(live.TargetId,Integer(live.ExpectedTargetEpoch),live.ScenarioId,live.Variant,live.Policy,live.CalibrationResultId,live.MutationId,live.CompilationControlId,live.MaximumDurationSeconds),live.IncludeAssemblyHashes),
        CreateNativeSeries series=>await service.CreateNativeSeriesAsync(series.TrialPlanIds,series.Analysis,series.IndependentSessions,series.IndependenceJustification,series.CarryoverJustification,series.MaximumDurationSeconds),
        CreateIndividualLatencyPlan latency=>service.CreateIndividualLatencyPlan(latency.ScenarioId,latency.ScenarioVersion,latency.InputHash,latency.Variant,latency.Operations,latency.WarmupBatches,latency.MaximumDurationSeconds,latency.CompilationControlId,latency.TargetRuntimeVersion),
        RecordInvestigation investigation=>service.RecordInvestigation(new(investigation.Area,investigation.Approach,
            investigation.Status,investigation.Notes,investigation.EvidenceIds??[],investigation.PullRequestUrl,investigation.TargetKeys,investigation.Repository),
            Revision(investigation.ExpectedRevision)),
        CreateWorkItem work=>service.WorkItem(work.Question,work.Priority,work.Dependencies,work.EvidenceIds,repository:work.Repository),
        ReviseWorkItem work=>service.ReviseWorkItem(work.Id,Revision(work.ExpectedRevision),work.Question,work.Priority,work.State,
            work.Dependencies,work.AppendDependencies,work.EvidenceIds,work.AppendEvidenceIds,work.Repository),
        RecordDecision decision=>service.Decision(decision.ComparisonId,decision.Decision,decision.Rationale),
        RegisterCilCandidate candidate=>await service.RegisterCilAsync(candidate.BodyArtifactId,candidate.InspectionId,candidate.BaseIlHash,candidate.Components),
        RegisterCompiledCilCandidate candidate=>await service.RegisterCompiledCilAsync(candidate.CompiledArtifactId,candidate.MethodToken,candidate.InspectionId,candidate.BaseIlHash,candidate.Components),
        RegisterNormalBuild build=>await service.RegisterNormalBuildAsync(build.EntryAssembly,build.Files),
        CreateConfirmationPlan plan=>service.FreezeConfirmation(new("",plan.SelectedCandidateId,plan.SourcePatchArtifactId,plan.SourceEquivalenceRationale,
            plan.BaselineBuildId,plan.CandidateBuildId,plan.BaselineVariant,plan.CandidateVariant,plan.Experiment,plan.ExploratoryEvidenceIds,default),plan.BaselineId,plan.BaselineAliasId),
        _=>throw new LabException("invalid_request","Invalid experiment action.")
    });
    public Task<LabResponse> Patch(PatchRequest request)=>Respond(async()=>request switch
    {
        PreflightCil preflight=>await service.PreflightCilAsync(preflight.TargetId,Integer(preflight.ExpectedTargetEpoch),preflight.CandidateId),
        ApplyCil apply=>await service.ApplyCilAsync(apply.TargetId,Integer(apply.ExpectedTargetEpoch),apply.CandidateId,
            apply.ScenarioId,apply.IdempotencyKey,apply.SetupOperations,apply.MaximumDurationSeconds),
        RestoreCil restore=>await service.RestoreCilAsync(restore.TransactionId,Integer(restore.ExpectedTargetEpoch),restore.IdempotencyKey),
        RecoverMutation recovery=>await service.RecoverMutationAsync(recovery.TransactionId,Integer(recovery.ExpectedTargetEpoch),recovery.IdempotencyKey),
        PrepareProbe probe=>await service.RegisterProbeAsync(probe.InspectionId,probe.BaseIlHash,probe.Timing,probe.Threads,probe.MaximumNesting,probe.TrackExceptions),
        FlushProbe probe=>await service.FlushProbesAsync(probe.TargetId,Integer(probe.ExpectedTargetEpoch),probe.CandidateId,probe.Restart),
        PrepareOriginalControl control=>await service.PrepareOriginalBodyControlAsync(control.InspectionId),
        RunCompilationControl control=>await service.StartCompilationControlAsync(control.PlanId,control.IdempotencyKey),
        RunNativeTrial trial=>await service.StartNativeTrialAsync(trial.PlanId,trial.IdempotencyKey),
        _=>throw new LabException("invalid_request","Invalid patch action.")
    });

        [Description("Start an authorized capture, frozen scenario plan, calibrated live benchmark, or isolated BenchmarkDotNet job; poll, cancel, or stop by operation ID. Optional wait_ms (0..30000) waits for short operations to reach a terminal state in one call.")]
    public Task<LabResponse> Run(RunRequest request)=>Respond(async()=>
    {
        if(request.WaitMs is <0 or >30000)
            throw new LabException("invalid_request","wait_ms must be within [0, 30000].");
        if(request.WaitSeconds is <0 or >30)
            throw new LabException("invalid_request","wait_seconds must be within [0, 30].");
        if(request.QueueTimeoutSeconds is <0 or >300)
            throw new LabException("invalid_request","queue_timeout_seconds must be within [0, 300].");
        int effectiveWaitMs=request.WaitMs??(request.WaitSeconds.HasValue?request.WaitSeconds.Value*1000:0);
        async Task<object> DispatchAsync()=>request switch
        {
            StartProfilerAttachment attach=>service.StartProfilerAttachment(attach.PlanId,attach.IdempotencyKey),
            ReconcileProfilerAttachment attach=>await service.ReconcileProfilerAttachmentAsync(attach.OperationId),
            StartCapture capture=>service.StartCapture(capture.TargetId,Integer(capture.ExpectedTargetEpoch,"expected_target_epoch"),capture.Profile,
                capture.DurationSeconds,capture.IdempotencyKey,capture.AllowEarlyExit,capture.ExtraProviders,capture.Trigger),
            StartLaunchCapture launch=>service.StartLaunchCapture(launch.ExecutablePath,launch.Profile,launch.DurationSeconds,launch.IdempotencyKey,
                launch.CommandArgs,launch.WorkingDirectory,launch.Environment,launch.Trigger,launch.AllowEarlyExit,launch.ExtraProviders,
                launch.KillProcessOnCaptureEnd,launch.MaximumProcessLifetimeSeconds),
            StartExecution execution=>await service.StartExecutionAsync(execution.TargetId,Integer(execution.ExpectedTargetEpoch,"expected_target_epoch"),
                execution.PlanId,execution.IdempotencyKey,CancellationToken.None,execution.ExpectedLoad,execution.AllowConcurrent,execution.QuietGate),
            OperationStatus status=>service.Status(status.OperationId),
            CancelOperation cancel=>service.Cancel(cancel.OperationId),
            StopCapture stop=>service.StopCapture(stop.OperationId),
            StartConfirmation confirmation=>service.StartConfirmation(confirmation.PlanId,confirmation.IdempotencyKey),
            StartExport export=>service.StartExport(export.PlanId,export.IdempotencyKey),
            StartBundleImport import=>service.StartBundleImport(import.PlanId,import.IdempotencyKey),
            StartImportedCaptureAnalysis import=>service.StartImportedCaptureAnalysis(import.MemberId,import.IdempotencyKey),
            StartDeletion deletion=>service.StartDeletion(deletion.PlanId,deletion.IdempotencyKey),
            StartArtifactRecovery recovery=>service.StartArtifactRecovery(recovery.IdempotencyKey,recovery.MaximumEntries,Integer(recovery.MaximumVerifiedBytes),recovery.MaximumDurationSeconds),
            StartCatalogBackup backup=>service.StartCatalogBackup(backup.IdempotencyKey),
            CheckpointCatalog checkpoint=>service.Catalog.Checkpoint(checkpoint.Truncate),
            StartReferenceRelease release=>service.StartReferenceRelease(release.PlanId,release.IdempotencyKey),
            StartStackAnalysis stacks=>service.StartStackAnalysis(stacks.CaptureId,stacks.IdempotencyKey,stacks.Policy),
            StartTraceAnalysis trace=>service.StartTraceAnalysis(trace.CaptureId,trace.IdempotencyKey),
            StartQuantileComparison quantile=>service.StartQuantileComparison(quantile.DatasetId,quantile.IdempotencyKey),
            StartIndividualLatencies latency=>await service.StartIndividualLatenciesAsync(latency.TargetId,Integer(latency.ExpectedTargetEpoch),latency.PlanId,latency.IdempotencyKey,CancellationToken.None,latency.ExpectedLoad,latency.AllowConcurrent),
            StartNativeSeriesComparison series=>service.StartNativeSeriesComparison(series.DatasetId,series.IdempotencyKey),
            RegisterNativeSeriesResults series=>service.StartNativeSeriesRegistration(series.PlanId,series.ResultIds,series.IdempotencyKey),
            StartJitDisasm disasm=>service.StartJitDisasm(disasm.MethodFilter,disasm.ScenarioId,disasm.Variant,disasm.IdempotencyKey,disasm.BuildId,disasm.ExecutablePath,disasm.Operations,disasm.WarmupBatches,disasm.TieredPgo,disasm.MaximumDurationSeconds,disasm.RequireTier1,disasm.CommandArgs,disasm.WorkingDirectory),
            StartCompareJitDisasm cmp=>service.StartCompareJitDisasm(cmp.MethodFilter,cmp.IdempotencyKey,cmp.BaselineBuildId,cmp.BaselineExecutablePath,cmp.BaselineScenarioId,cmp.BaselineVariant,cmp.BaselineCommandArgs,cmp.CandidateBuildId,cmp.CandidateExecutablePath,cmp.CandidateScenarioId,cmp.CandidateVariant,cmp.CandidateCommandArgs,cmp.Operations,cmp.WarmupBatches,cmp.TieredPgo,cmp.RequireTier1,cmp.MaximumDurationSeconds,cmp.WorkingDirectory),
            StartBenchmarkDotNet benchmark=>service.StartBenchmarkDotNet(benchmark.ExecutablePath,benchmark.IdempotencyKey,benchmark.Filter,benchmark.Job,benchmark.LaunchCount,benchmark.MaximumDurationSeconds,benchmark.ExpectedLoad,benchmark.AllowConcurrent),
            StartLiveBenchmark live=>await service.StartLiveBenchmarkAsync(live.PlanId,live.IdempotencyKey,expectedLoad:live.ExpectedLoad,allowConcurrent:live.AllowConcurrent),
            StartLiveBenchmarkBatch batch=>await service.StartLiveBenchmarkBatchAsync(batch.TargetId,Integer(batch.ExpectedTargetEpoch,"expected_target_epoch"),batch.Scenarios,batch.IdempotencyKey,batch.Policy,batch.MaximumDurationSeconds,expectedLoad:batch.ExpectedLoad,allowConcurrent:batch.AllowConcurrent),
            StartCompareBuilds cmp=>service.StartCompareBuilds(cmp.Baseline,cmp.Candidate,cmp.IdempotencyKey,cmp.Reference,cmp.Mode,cmp.ScenarioFilter,cmp.ScenarioIds,cmp.Blocks,cmp.OperationsPerRun,cmp.WarmupBatches,UnsignedInteger(cmp.Seed,"seed"),cmp.MaximumDurationSeconds,cmp.ExpectedLoad,cmp.AllowConcurrent,cmp.QuietGate,cmp.WarmupPolicy,cmp.Repository),
            StartScreen scr=>await service.StartScreenAsync(scr.IdempotencyKey,scr.TargetId,scr.ProcessId,scr.ScenarioId,scr.BaselineVariant,scr.CandidateVariant,scr.Baseline,scr.Candidate,scr.Reference,scr.ScenarioFilter,scr.ScenarioIds,scr.Blocks,scr.OperationsPerRun,scr.WarmupBatches,UnsignedInteger(scr.Seed,"seed"),scr.MaximumDurationSeconds,scr.ExpectedLoad,scr.AllowConcurrent,scr.QuietGate,scr.WarmupPolicy,scr.Repository),
            _=>throw new LabException("invalid_request","Invalid run action.")
        };
        int effectiveQueueTimeoutSeconds=request.QueueTimeoutSeconds??(request is StartExecution or StartLiveBenchmark or StartLiveBenchmarkBatch or StartBenchmarkDotNet or StartConfirmation or StartIndividualLatencies or StartCapture or StartLaunchCapture or StartJitDisasm or StartCompareJitDisasm or StartCompareBuilds or StartScreen?30:0);
        object result;
        if(effectiveQueueTimeoutSeconds>0)
        {
            var queueSw=Stopwatch.StartNew();
            var queueBudget=TimeSpan.FromSeconds(effectiveQueueTimeoutSeconds);
            while(true)
            {
                try { result=await DispatchAsync(); break; }
                catch(LabException e) when(e.Code=="lease_conflict")
                {
                    if(queueSw.Elapsed>=queueBudget)
                        throw new LabException("lease_conflict",$"Target remained leased after waiting {queueSw.ElapsedMilliseconds} ms.",e.Recovery);
                    var remaining=queueBudget-queueSw.Elapsed;
                    await Task.Delay(remaining<TimeSpan.FromMilliseconds(200)?remaining:TimeSpan.FromMilliseconds(200));
                }
            }
        }
        else
        {
            result=await DispatchAsync();
        }
        if(effectiveWaitMs>0&&result is Operation op&&!Lifecycle.Terminal(op.State))
        {
            var sw=Stopwatch.StartNew();
            var budget=TimeSpan.FromMilliseconds(effectiveWaitMs);
            while(!Lifecycle.Terminal(op.State)&&sw.Elapsed<budget)
            {
                var remaining=budget-sw.Elapsed;
                await Task.Delay(remaining<TimeSpan.FromMilliseconds(50)?remaining:TimeSpan.FromMilliseconds(50));
                op=service.Status(op.Id);
            }
            return op;
        }
        return result;
    });

        [Description("Read bounded retained evidence, metrics, notebook history, GC timelines, counters, or artifact slices. Aggregate live benchmark results per modification or compare compatible selections descriptively. Missing metrics return typed availability.")]
    public Task<LabResponse> Query(QueryRequest request)=>Respond(async()=>request switch
    {
        QueryRecord record=>ReadRecordView(record.Id,Revision(record.Revision,"revision"),record.IncludeAssemblyHashes&&!record.Compact),
        QueryHistory history=>History(history),
        QueryInvestigations investigations=>InvestigationQuery(investigations),
        QueryWorkItems workItems=>WorkItemsQuery(workItems),
        QueryHypotheses hypotheses=>HypothesesQuery(hypotheses),
        QueryIndividualLatencySummary summary=>service.IndividualLatencySummary(summary.RunId,summary.IncludeAssemblyHashes),
        QueryBuildComparison buildCmp=>service.QueryBuildComparison(buildCmp.ResultId,buildCmp.ScenarioFilter,buildCmp.OnlyChanged,buildCmp.Limit,buildCmp.Cursor),
        QueryThreads threads=>await service.QueryThreadsAsync(ResolveAnalysisOrResultId(threads.ResultId,threads.AnalysisId,"result_id","analysis_id"),threads.Limit,threads.Cursor),
        QueryTimeline timeline=>await service.QueryTimelineAsync(ResolveAnalysisOrResultId(timeline.AnalysisId,timeline.ResultId,"analysis_id","result_id"),timeline.BucketMilliseconds,timeline.StartMilliseconds,timeline.EndMilliseconds,timeline.ThreadId,timeline.Limit),
        QueryMarkerCorrelation corr=>await service.QueryMarkerCorrelationAsync(ResolveAnalysisOrResultId(corr.AnalysisId,corr.ResultId,"analysis_id","result_id"),corr.ProviderFilter,corr.EventFilter,corr.MinimumDurationMilliseconds,corr.PaddingMilliseconds,corr.Limit),
        QueryCompareAnalyses diff=>await service.CompareAnalysesAsync(diff.BaselineId,diff.CandidateId,diff.Kind,diff.NormalizeByDuration,diff.ExcludeIdle,diff.ExcludeFramework,diff.ThreadId,diff.ThreadName,diff.Top),
        QueryMetric metric=>await service.MetricAsync(ResolveAnalysisOrResultId(metric.AnalysisId,metric.ResultId,"analysis_id","result_id"),metric.Metric),
        QueryGc gc=>await GcQueryAsync(gc),
        QueryRunWindow window=>await service.RunWindowAsync(ResolveAnalysisOrResultId(window.AnalysisId,window.ResultId,"analysis_id","result_id"),window.RunId,window.ResidualToleranceMilliseconds),
        QuerySuspensions suspensions=>await SuspensionsQueryAsync(suspensions),
        QueryExport export=>await service.VerifyExportAsync(export.ResultId),
        QueryBundleImport import=>await service.VerifyBundleImportAsync(import.ResultId),
        QueryImportedMembers import=>service.ImportedMembers(import.ImportId,import.Limit,import.Cursor),
        QueryControllerResources resource=>resource.OperationId is null?service.ControllerResources():await service.ControllerResourcesAsync(resource.OperationId),
        QueryOperationPolicy policy=>service.Catalog.OperationPolicy(policy.OperationId),
        QueryRetention retention=>service.Catalog.Retention(service.Catalog.Get<Artifact>(retention.ArtifactId).Id),
        QueryArtifactRecovery recovery=>Slice((await service.ArtifactRecoveryAsync(recovery.ResultId)).Findings,recovery.ResultId,"artifact_recovery",recovery.Limit,recovery.Cursor),
        QueryCatalogBackup backup=>service.VerifyCatalogBackup(backup.BackupId),
        QueryArtifactReferences references=>service.Catalog.References(service.Catalog.Get<Artifact>(references.ArtifactId).Id,references.Limit,references.Cursor),
        QueryHotspots hotspots=>await Hotspots(hotspots),
        QuerySampledMethod method=>await SampledMethodQueryAsync(method),
        QueryAllocations allocations=>await Allocations(allocations),
        QueryAllocationStacks allocationStacks=>await AllocationStacks(allocationStacks),
        QueryIndividualLatencies latency=>await service.IndividualLatencySliceAsync(latency.RunId,latency.Offset,latency.Count),
        QueryNativeTrial trial=>await service.VerifyNativeTrialAsync(trial.ResultId),
        QueryLiveBenchmarkSummary live=>await service.AggregateLiveBenchmarksAsync(live.ResultIds),
        QueryLiveBenchmarkComparison live=>await service.CompareLiveBenchmarksAsync(live.BaselineResultIds,live.CandidateResultIds),
        QueryNativeSeries series=>await service.ReadNativeSeriesComparisonAsync(series.ResultId),
        QueryJitInlining inlining=>await JitInlining(inlining),
        QueryJitMethods methods=>await JitMethods(methods),
        QueryContentions contentions=>await Contentions(contentions),
        QueryJitDisasm disasm=>await service.QueryJitDisasmAsync(disasm.ResultId,disasm.MethodSubstring,disasm.TierFilter,disasm.IncludeAsm,disasm.MaxAsmChars,disasm.HighestTierOnly),
        QueryCounters counters=>await CountersQueryAsync(counters),
        QueryCounterWindow counter=>await service.CounterWindowAsync(ResolveAnalysisOrResultId(counter.AnalysisId,counter.ResultId,"analysis_id","result_id"),counter.Name,counter.StartMilliseconds,counter.EndMilliseconds,counter.Kind,counter.Source,counter.Series),
        QueryAvailability availability=>Available(availability.CaptureId),
        QueryArtifact artifact=>Wire.Deserialize<JsonElement>(await service.ArtifactSliceAsync(artifact.ArtifactId,Integer(artifact.Offset),artifact.Count)),
        QueryOperation operation=>service.Status(operation.OperationId),
        QueryBenchmarkQuality quality=>service.GetBenchmarkQuality(quality.OperationId,quality.ResultId,quality.ReportId),
        _=>throw new LabException("invalid_request","Invalid query view.")
    });
    private static Tedd.DotNetLab.Harness.RuntimeFootprint? CompactRuntime(Tedd.DotNetLab.Harness.RuntimeFootprint? runtime,bool includeAssemblyHashes)
    {
        if(runtime is null||includeAssemblyHashes||runtime.AssemblyHashes.Count<=8) return runtime;
        return runtime with
        {
            AssemblyHashes=new Dictionary<string,string>
            {
                ["_omitted_count"]=runtime.AssemblyHashes.Count.ToString(CultureInfo.InvariantCulture)
            }
        };
    }
    private static LiveBenchmarkPlan CompactLiveBenchmarkPlan(LiveBenchmarkPlan plan,bool includeAssemblyHashes)=>
        includeAssemblyHashes?plan:plan with { Runtime=CompactRuntime(plan.Runtime,false)! };
    private async Task<object> ScenarioDiscoveryAsync(DiscoverScenarios request)
    {
        var handshake=await service.ScenariosAsync(request.TargetId,request.ProcessId,CancellationToken.None);
        var compactRuntime=CompactRuntime(handshake.Runtime,request.IncludeAssemblyHashes);
        if(request.Filter is null&&request.Limit is null&&request.Cursor is null)
            return handshake with { Runtime=compactRuntime };
        var filtered=handshake.Scenarios
            .Where(s=>string.IsNullOrEmpty(request.Filter)||
                s.Id.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)||
                s.CompletedWorkDefinition.Contains(request.Filter,StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string viewKey="scenarios"+(string.IsNullOrEmpty(request.Filter)?"":"-"+Wire.Hash(request.Filter)[..8]);
        var page=Slice(filtered,handshake.Target.Id,viewKey,request.Limit??100,request.Cursor);
        return new
        {
            target=handshake.Target,
            tainted=handshake.Tainted,
            runtime=compactRuntime,
            probe_helper=handshake.ProbeHelper,
            total_scenarios=handshake.Scenarios.Count,
            matched_scenarios=filtered.Length,
            scenarios=page.Rows,
            truncated=page.Truncated,
            next_cursor=page.NextCursor
        };
    }
    private object TargetPage(DiscoverTargets request)
    {
        if(request.NameFilter is { Length:>256 })
            throw new LabException("invalid_request","name_filter must be at most 256 characters.");
        if(request.ProcessId is <=0)
            throw new LabException("invalid_request","process_id must be a positive integer.");
        string snapshotId;
        JsonElement[] rows;
        if(request.Cursor is null)
        {
            var discovered=service.Discover().AsEnumerable();
            if(!string.IsNullOrWhiteSpace(request.NameFilter))
                discovered=discovered.Where(t=>t.Name.Contains(request.NameFilter,StringComparison.OrdinalIgnoreCase));
            if(request.ProcessId.HasValue)
                discovered=discovered.Where(t=>t.Identity.ProcessId==request.ProcessId.Value);
            if(request.OnlyHarness)
                discovered=discovered.Where(t=>t.Capabilities.TryGetValue("harness",out var cap)&&cap.State==CapabilityState.Supported);
            rows=discovered.OrderBy(t=>t.Identity.Id).Select(t=>JsonSerializer.SerializeToElement(new {
                target_id=t.Identity.Id,process_id=t.Identity.ProcessId,name=t.Name,runtime_version=t.Identity.RuntimeVersion,
                architecture=t.Identity.Architecture,epoch=t.Identity.Epoch,eventpipe=t.Capabilities["eventpipe"].State,
                harness=t.Capabilities["harness"].State,native_inspection=t.Capabilities["native_inspection"].State
            },Wire.Json)).ToArray();
            snapshotId=Wire.Id("discovery");
            service.Catalog.Put(snapshotId,"discovery_snapshot",rows);
        }
        else
        {
            snapshotId=request.Cursor.Split(':')[0];
            if(service.Catalog.Get(snapshotId).Kind!="discovery_snapshot") throw new LabException("invalid_cursor","Unknown discovery snapshot.");
            rows=service.Catalog.Get<JsonElement[]>(snapshotId);
        }
        return Slice(rows,snapshotId,"targets",request.Limit,request.Cursor);
    }
    private ExperimentPlan CreatePlanWithDefaults(CreatePlan plan)
    {
        AnalysisPolicy analysis = plan.Analysis ?? new();
        if (plan.Analysis is null)
        {
            int requiredComparisons = (plan.Factorial is null ? Math.Max(0, plan.Variants.Count - 1) : 6) *
                (1 + (plan.GuardrailPolicies?.Count(p => !p.DescriptiveOnly) ?? 0));
            if (requiredComparisons > analysis.FamilySize)
                analysis = analysis with { FamilySize = requiredComparisons };
        }
        if (!ulong.TryParse(plan.Seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed))
            throw new LabException("invalid_request", "Field 'seed' must be a nonnegative decimal UInt64 string (e.g. \"42\").");
        return service.Plan(new("", plan.ScenarioId, plan.ScenarioVersion, plan.InputHash, plan.Variants,
            plan.Blocks, plan.OperationsPerRun, plan.WarmupBatches, seed, plan.Profile,
            plan.IndependentBlocks, plan.IndependenceJustification, plan.Confirmatory, plan.MaximumDurationSeconds,
            analysis, plan.PrimaryMetric, GuardrailMetrics: plan.GuardrailMetrics, GuardrailPolicies: plan.GuardrailPolicies,
            Factorial: plan.Factorial, PrimaryPolicy: plan.PrimaryPolicy, DiagnosticWindows: plan.DiagnosticWindows,
            TargetRuntimeVersion: plan.TargetRuntimeVersion, ExpectedLoad: plan.ExpectedLoad,
            QuietGate: plan.QuietGate, WarmupPolicy: plan.WarmupPolicy),
            plan.BaselineId, plan.BaselineAliasId, plan.CompilationControlId);
    }

    private object ReadRecordView(string id, long? revision, bool includeAssemblyHashes)
    {
        var rec = service.Catalog.Get(id, revision);
        if (includeAssemblyHashes) return rec;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(rec.Json);
            if (node is System.Text.Json.Nodes.JsonObject root &&
                root["runtime"] is System.Text.Json.Nodes.JsonObject runtime &&
                runtime["assembly_hashes"] is System.Text.Json.Nodes.JsonObject hashes &&
                hashes.Count > 8)
            {
                runtime["assembly_hashes"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["_omitted_count"] = hashes.Count.ToString(CultureInfo.InvariantCulture)
                };
                return rec with { Json = root.ToJsonString() };
            }
        }
        catch (JsonException) { }
        return rec;
    }

    private Artifact ReadArtifactRecord(string artifactId)
    {
        var rec = service.Catalog.Get(artifactId);
        if (rec.Kind == "artifact")
            return Wire.Deserialize<Artifact>(rec.Json);
        string? linkedArtifactId = null;
        try
        {
            using var doc = JsonDocument.Parse(rec.Json);
            if (doc.RootElement.TryGetProperty("artifact_id", out var prop) && prop.ValueKind == JsonValueKind.String)
                linkedArtifactId = prop.GetString();
        }
        catch (JsonException) { }
        string hint = linkedArtifactId is not null
            ? $"Expected an 'artifact' record ID, but '{artifactId}' is a '{rec.Kind}' record. Use action='record' to inspect '{artifactId}', or pass its artifact_id '{linkedArtifactId}'."
            : $"Expected an 'artifact' record ID, but '{artifactId}' is a '{rec.Kind}' record. Use action='record' to inspect it.";
        throw new LabException("invalid_request", hint);
    }

    private async Task<object> GcQueryAsync(QueryGc gc)
    {
        string id = ResolveAnalysisOrResultId(gc.AnalysisId, gc.ResultId, "analysis_id", "result_id");
        return Slice((await service.AnalysisAsync(id)).GcCycles, id, "gc", gc.Limit, gc.Cursor);
    }

    private async Task<object> SuspensionsQueryAsync(QuerySuspensions suspensions)
    {
        string id = ResolveAnalysisOrResultId(suspensions.AnalysisId, suspensions.ResultId, "analysis_id", "result_id");
        return Slice((await service.AnalysisAsync(id)).SuspensionEvidence ?? [], id, "suspensions", suspensions.Limit, suspensions.Cursor);
    }

    private async Task<object> CountersQueryAsync(QueryCounters counters)
    {
        string id = ResolveAnalysisOrResultId(counters.AnalysisId, counters.ResultId, "analysis_id", "result_id");
        return Slice((await service.AnalysisAsync(id)).Counters, id, "counters", counters.Limit, counters.Cursor);
    }

    private async Task<object> SampledMethodQueryAsync(QuerySampledMethod method)
    {
        string id = ResolveAnalysisOrResultId(method.ResultId, method.AnalysisId, "result_id", "analysis_id");
        string? selector = ResolveFilterAlias(method.Selector, method.Filter, "selector", "filter");
        if (string.IsNullOrWhiteSpace(selector))
            throw new LabException("invalid_request", "Provide 'selector' (or alias 'filter') for view='sampled_method'.");
        return await service.SampledMethodAsync(id, selector, method.MatchMode, method.TopCallers, method.TopCallees,
            method.ThreadId, method.ThreadName, method.StartMilliseconds, method.EndMilliseconds);
    }

    private async Task<object> Hotspots(QueryHotspots request)
    {
        string id = ResolveAnalysisOrResultId(request.ResultId, request.AnalysisId, "result_id", "analysis_id");
        if(request.Ranking is not ("self" or "inclusive")) throw new LabException("invalid_request","Hotspot ranking must be self or inclusive.");
        if(request.ExcludePatterns is { Count:>32 }||request.ExcludePatterns?.Any(p=>p is not null&&p.Length>256)==true)
            throw new LabException("resource_limit","exclude_patterns supports at most 32 entries of up to 256 characters each.");
        var report=await service.ResolveSlicedStackReportAsync(id,request.ThreadId,request.ThreadName,request.StartMilliseconds,request.EndMilliseconds);
        bool hasFilters=request.ExcludeIdle||request.ExcludeFramework||request.ExcludePatterns is { Count:>0 };
        if(!hasFilters)
        {
            var rows=report.Evidence.Methods.OrderByDescending(m=>request.Ranking=="self"?m.SelfCount:m.InclusiveCount)
                .ThenBy(m=>m.Frame.Id,StringComparer.Ordinal).ToArray();
            return Slice(rows,id,"hotspots-"+request.Ranking,request.Limit,request.Cursor);
        }
        int excludedIdleFrames=0,excludedFrameworkFrames=0,excludedPatternFrames=0;
        long excludedIdleSelfSamples=0;
        if(request.ExcludeIdle)
        {
            foreach(var m in report.Evidence.Methods)
            {
                if(StackFrameClassifier.IsIdleFrame(m.Frame))
                {
                    excludedIdleFrames++;
                    excludedIdleSelfSamples+=m.SelfCount;
                }
            }
        }
        long observed=report.Evidence.ObservedSamples;
        long activeSamples=request.ExcludeIdle?Math.Max(0,observed-excludedIdleSelfSamples):observed;
        var filtered=new List<SampledMethod>(report.Evidence.Methods.Count);
        foreach(var m in report.Evidence.Methods)
        {
            if(request.ExcludeIdle&&StackFrameClassifier.IsIdleFrame(m.Frame)) continue;
            if(request.ExcludeFramework&&StackFrameClassifier.IsFrameworkFrame(m.Frame)) { excludedFrameworkFrames++; continue; }
            if(StackFrameClassifier.MatchesAnyPattern(m.Frame,request.ExcludePatterns)) { excludedPatternFrames++; continue; }
            var adjusted=request.ExcludeIdle
                ?m with { SelfShare=activeSamples>0?(double)m.SelfCount/activeSamples:0,InclusiveShare=activeSamples>0?(double)m.InclusiveCount/activeSamples:0 }
                :m;
            filtered.Add(adjusted);
        }
        var ordered=filtered.OrderByDescending(m=>request.Ranking=="self"?m.SelfCount:m.InclusiveCount)
            .ThenBy(m=>m.Frame.Id,StringComparer.Ordinal).ToArray();
        string filterKey=Wire.Hash(new { request.ExcludeIdle,request.ExcludeFramework,request.ExcludePatterns })[..8];
        var page=Slice(ordered,id,"hotspots-"+request.Ranking+"-"+filterKey,request.Limit,request.Cursor);
        return new
        {
            rows=page.Rows,
            truncated=page.Truncated,
            next_cursor=page.NextCursor,
            observed_samples=observed,
            active_samples=activeSamples,
            excluded_idle_frames=excludedIdleFrames,
            excluded_idle_self_samples=excludedIdleSelfSamples,
            excluded_framework_frames=excludedFrameworkFrames,
            excluded_pattern_frames=excludedPatternFrames
        };
    }
    private async Task<object> Allocations(QueryAllocations request)
    {
        string id = ResolveAnalysisOrResultId(request.AnalysisId, request.ResultId, "analysis_id", "result_id");
        if(request.StartMilliseconds is double s&&(!double.IsFinite(s)||s<0))
            throw new LabException("invalid_request","start_milliseconds must be a finite nonnegative number.");
        if(request.EndMilliseconds is double e&&(!double.IsFinite(e)||e<0))
            throw new LabException("invalid_request","end_milliseconds must be a finite nonnegative number.");
        if(request.StartMilliseconds.HasValue&&request.EndMilliseconds.HasValue&&request.EndMilliseconds<=request.StartMilliseconds)
            throw new LabException("invalid_request","end_milliseconds must be greater than start_milliseconds.");
        var summary=await service.AnalysisAsync(id);
        var windowed=summary.Allocations.Where(a=>
            (!request.StartMilliseconds.HasValue||a.TimeMilliseconds>=request.StartMilliseconds.Value)&&
            (!request.EndMilliseconds.HasValue||a.TimeMilliseconds<request.EndMilliseconds.Value)).ToArray();
        long windowBytes=windowed.Sum(a=>Math.Max(0,a.Amount));
        long windowTicks=windowed.Length;
        var grouped=windowed
            .GroupBy(a=>string.IsNullOrWhiteSpace(a.TypeName)?"unresolved":a.TypeName,StringComparer.Ordinal)
            .Select(g=>
            {
                long bytes=g.Sum(a=>Math.Max(0,a.Amount));
                long ticks=g.LongCount();
                return new
                {
                    type_name=g.Key,
                    sampled_bytes=bytes,
                    tick_count=ticks,
                    byte_share=windowBytes>0?(double)bytes/windowBytes:0,
                    average_bytes_per_tick=ticks>0?(double)bytes/ticks:0
                };
            })
            .Where(t=>string.IsNullOrEmpty(request.Filter)||t.type_name.Contains(request.Filter,StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t=>t.sampled_bytes).ThenByDescending(t=>t.tick_count).ThenBy(t=>t.type_name,StringComparer.Ordinal)
            .ToArray();
        string viewKey="allocations-"+Wire.Hash(new { request.Filter,request.StartMilliseconds,request.EndMilliseconds })[..8];
        return new
        {
            analysis_id=id,
            capture_id=summary.CaptureId,
            total_sampled_bytes=windowBytes,
            total_ticks=windowTicks,
            distinct_types=grouped.Length,
            semantics="sampled_trigger_type_not_exact_ledger",
            page=Slice(grouped,id,viewKey,request.Limit,request.Cursor)
        };
    }
    private async Task<object> AllocationStacks(QueryAllocationStacks request)
    {
        string id = ResolveAnalysisOrResultId(request.ResultId, request.AnalysisId, "result_id", "analysis_id");
        string? typeFilter = ResolveFilterAlias(request.TypeFilter, request.Filter, "type_filter", "filter");
        var report=await service.ResolveSlicedStackReportAsync(id,request.ThreadId,request.ThreadName,request.StartMilliseconds,request.EndMilliseconds);
        if(report.AllocationEvidence is null)
            throw new LabException("not_collected","Stack analysis report does not contain allocation stack evidence; run analyze_stacks on an allocation-diagnostic capture.");
        var filtered=report.AllocationEvidence.Types
            .Where(t=>string.IsNullOrEmpty(typeFilter)||t.TypeName.Contains(typeFilter,StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string viewKey="allocation-stacks"+(string.IsNullOrEmpty(typeFilter)?"":"-"+Wire.Hash(typeFilter)[..8]);
        return new
        {
            result_id=report.Id,
            capture_id=report.CaptureId,
            total_sampled_bytes=report.AllocationEvidence.TotalSampledBytes,
            total_ticks=report.AllocationEvidence.TotalTicks,
            distinct_types=filtered.Length,
            semantics=report.AllocationEvidence.Semantics,
            warnings=report.AllocationEvidence.Warnings,
            page=Slice(filtered,id,viewKey,request.Limit,request.Cursor)
        };
    }
    private async Task<object> JitInlining(QueryJitInlining request)
    {
        string id = ResolveAnalysisOrResultId(request.AnalysisId, request.ResultId, "analysis_id", "result_id");
        var summary=await service.AnalysisAsync(id);
        var source=(summary.JitInlinings??[]).Where(e=>
            (!request.FailuresOnly||!e.Succeeded)&&
            (string.IsNullOrEmpty(request.Filter)||
             e.Inliner.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)||
             e.Inlinee.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)||
             (e.FailReason?.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)==true))).ToArray();
        string viewKey="jit-inlining-"+(request.FailuresOnly?"failed":"all")+(string.IsNullOrEmpty(request.Filter)?"":"-"+Wire.Hash(request.Filter)[..8]);
        return new { summary=summary.JitSummary,page=Slice(source,id,viewKey,request.Limit,request.Cursor) };
    }
    private async Task<object> JitMethods(QueryJitMethods request)
    {
        string id = ResolveAnalysisOrResultId(request.AnalysisId, request.ResultId, "analysis_id", "result_id");
        var summary=await service.AnalysisAsync(id);
        var source=(summary.JitMethods??[]).Where(m=>
            string.IsNullOrEmpty(request.Filter)||
            m.MethodName.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)||
            m.MethodNamespace.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)||
            m.OptimizationTier.Contains(request.Filter,StringComparison.OrdinalIgnoreCase)).ToArray();
        string viewKey="jit-methods"+(string.IsNullOrEmpty(request.Filter)?"":"-"+Wire.Hash(request.Filter)[..8]);
        return new { summary=summary.JitSummary,page=Slice(source,id,viewKey,request.Limit,request.Cursor) };
    }
    private async Task<object> Contentions(QueryContentions request)
    {
        string id = ResolveAnalysisOrResultId(request.AnalysisId, request.ResultId, "analysis_id", "result_id");
        var summary=await service.AnalysisAsync(id);
        var ordered=(summary.Contentions??[]).OrderByDescending(c=>c.DurationMilliseconds).ThenBy(c=>c.StartMilliseconds).ToArray();
        return new { summary=summary.ContentionSummary,page=Slice(ordered,id,"contentions",request.Limit,request.Cursor) };
    }
    private object InvestigationQuery(QueryInvestigations request)
    {
        if(request.Approach is null)
        {
            if(request.Compact)
                return service.CompactInvestigations(request.Area,request.Limit,request.Cursor,request.TargetKeys,
                    request.Repository,request.AllRepositories,request.Status,request.Prefix,request.Sort);
            return service.Investigations(request.Area,request.Limit,request.Cursor,request.TargetKeys,
                request.Repository,request.AllRepositories,request.Status,request.Prefix,request.Sort);
        }
        if(request.Area is null || request.Cursor is not null || request.TargetKeys is not null)
            throw new LabException("invalid_request","An exact investigation lookup requires area and approach without a cursor.");
        return service.GetInvestigation(request.Area,request.Approach);
    }
    private object WorkItemsQuery(QueryWorkItems request)
    {
        string? repo = service.ResolveRepositoryScope(request.Repository, request.AllRepositories);
        string[]? statuses = LabService.ParseStatusFilter(request.Status, ["todo", "active", "done", "blocked", "abandoned"]);
        var page = service.Catalog.List("work_item", request.Limit, request.Cursor, includeOversizedFirst: true,
            prefix: request.Prefix, repository: repo, statuses: statuses, sort: request.Sort, maxPageBytes: request.Compact ? 0 : 60000);
        if (!request.Compact) return page;
        return ProjectCompactHistory("work_item", page);
    }
    private object HypothesesQuery(QueryHypotheses request)
    {
        string[]? statuses = LabService.ParseStatusFilter(request.Status, ["proposed", "planned", "testing", "supported", "not_supported", "inconclusive", "superseded", "abandoned"]);
        var page = service.Catalog.List("hypothesis", request.Limit, request.Cursor, includeOversizedFirst: true,
            prefix: request.Prefix, statuses: statuses, sort: request.Sort, maxPageBytes: request.Compact ? 0 : 60000);
        if (!request.Compact) return page;
        return ProjectCompactHistory("hypothesis", page);
    }
    private object History(QueryHistory request)
    {
        if(!new[]{"hypothesis","candidate","plan","execution","run","comparison","work_item","decision","capture","analysis","baseline","baseline_alias","analysis_failure",
            "normal_build","confirmation_plan","confirmation_execution","normal_build_session","confirmation_decision","objective_vector","factorial_comparison","execution_window","export_plan","export_result","bundle_import_plan","bundle_import_result","imported_evidence_member","controller_resource_snapshot","controller_resource_unavailable","deletion_plan","deletion_result","artifact_recovery","catalog_backup","reference_release_plan","reference_release_result","stack_analysis","stack_analysis_failure","quantile_plan","quantile_dataset","quantile_comparison","individual_latency_plan","individual_latency_run","compilation_control_plan","compilation_control_measurement","compilation_control_result","native_trial_plan","native_trial_run","native_trial_result","native_series_plan","native_series_dataset","native_series_comparison","jit_disasm_result","jit_disasm_diff","benchmarkdotnet_result","live_benchmark_plan","live_benchmark_result","live_benchmark_batch_result","benchmark_quality","build_comparison_result","screen_result","analysis_diff"}.Contains(request.Kind))
            throw new LabException("invalid_request",$"Unknown notebook/evidence kind '{request.Kind}'.");
        string? repo = request.Kind is "work_item" or "investigation"
            ? service.ResolveRepositoryScope(request.Repository, request.AllRepositories)
            : (request.AllRepositories ? null : LabService.NormalizeRepository(request.Repository));
        string[]? statuses = LabService.ParseStatusFilter(request.Status);
        var page = service.Catalog.List(request.Kind, request.Limit, request.Cursor, includeOversizedFirst: true,
            prefix: request.Prefix, repository: repo, statuses: statuses, sort: request.Sort, maxPageBytes: request.Compact ? 0 : 60000);
        return request.Compact ? ProjectCompactHistory(request.Kind, page) : page;
    }

    private static Page<object> ProjectCompactHistory(string kind, Page<NotebookRecord> page)
    {
        static string Preview(string? text, int max = 160)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= max ? flat : flat[..(max - 3)] + "...";
        }

        var rows = new List<object>(page.Rows.Count);
        int bytes = 0;
        bool truncated = page.Truncated;
        string? nextCursor = page.NextCursor;
        foreach (var rec in page.Rows)
        {
            object item;
            if (kind == "work_item")
            {
                var w = Wire.Deserialize<WorkItem>(rec.Json);
                item = new
                {
                    id = rec.Id, revision = rec.Revision, repository = w.Repository, priority = w.Priority,
                    state = w.State, question_preview = Preview(w.Question),
                    dependencies_count = w.Dependencies.Count, evidence_count = w.EvidenceIds.Count, updated_at = rec.CreatedAt
                };
            }
            else if (kind == "hypothesis")
            {
                var h = Wire.Deserialize<Hypothesis>(rec.Json);
                item = new
                {
                    id = rec.Id, revision = rec.Revision, state = h.State,
                    mechanism_preview = Preview(h.Mechanism), prediction_preview = Preview(h.Prediction, 120),
                    evidence_count = h.EvidenceIds.Count, updated_at = rec.CreatedAt
                };
            }
            else
            {
                string? stateOrStatus = null;
                try
                {
                    using var doc = JsonDocument.Parse(rec.Json);
                    if (doc.RootElement.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String) stateOrStatus = st.GetString();
                    else if (doc.RootElement.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String) stateOrStatus = statusProp.GetString();
                }
                catch (JsonException) { }
                item = new { id = rec.Id, kind = rec.Kind, revision = rec.Revision, state = stateOrStatus, created_at = rec.CreatedAt };
            }
            int size = Encoding.UTF8.GetByteCount(Wire.Serialize(item));
            if (rows.Count > 0 && bytes + size > 56000)
            {
                truncated = true;
                nextCursor = page.Rows[rows.Count - 1].Id;
                break;
            }
            rows.Add(item);
            bytes += size;
        }
        return new Page<object>(rows, truncated, nextCursor);
    }
    private object Available(string captureId)
    {
        var capture=service.Catalog.Get<Capture>(captureId);
        return new { capture_id=capture.Id,profile=capture.Profile.Name,profile_hash=capture.Profile.Hash,
            data_classes=capture.Profile.DataClasses,state=capture.State,quality=capture.Quality,
            artifact_id=capture.ArtifactId,limitations=new[]{"Sampling does not establish exact method timing or call counts.","Loss is quantified only by supported parser indicators."} };
    }
    private static Page<T> Slice<T>(IReadOnlyList<T> source,string analysisId,string view,int limit,string? cursor)
    {
        if(limit is <1 or >1000) throw new LabException("resource_limit","Page limit must be 1..1000.");
        int offset=0;
        string prefix=analysisId+":"+view+":";
        if(cursor is not null && (!cursor.StartsWith(prefix,StringComparison.Ordinal)||
            !int.TryParse(cursor[prefix.Length..],out offset)||offset<0||offset>=source.Count))
            throw new LabException("invalid_cursor","Cursor is invalid for this immutable analysis/view.");
        var rows=source.Skip(offset).Take(limit).ToArray();
        bool more=offset+rows.Length<source.Count;
        return new(rows,more,more?prefix+(offset+rows.Length):null);
    }
        [Description("Compare the exact completed execution under its frozen plan. Conclusions and intervals are computed by the engine and persisted immutably.")]
    public Task<LabResponse> Compare(CompareRequest request)=>Respond(async()=>
    {
        if(new[]{request.NormalBuildConfirmation,request.IncludeObjectives,request.IncludeFactorial}.Count(value=>value)>1)
            throw new LabException("invalid_request","Choose one confirmation, objective-vector, or factorial result mode.");
        return request.NormalBuildConfirmation?(object)await service.CompareConfirmationAsync(request.ExecutionId):
            request.IncludeObjectives?await service.CompareObjectivesAsync(request.ExecutionId):
            request.IncludeFactorial?await service.CompareFactorialAsync(request.ExecutionId):await service.CompareAsync(request.ExecutionId);
    });

    [McpServerResource(UriTemplate="dotnetlab://records/{id}",Name="record",MimeType="application/json")]
    public async Task<string> ReadRecord(string id)
    {
        string text=Wire.Serialize(service.Catalog.Get(id));
        byte[] bytes=Encoding.UTF8.GetBytes(text);
        if(bytes.Length>service.Limits.InlineBytes) return (await ArtifactReference(bytes,"notebook_record")).GetRawText();
        return text;
    }
    [McpServerResource(UriTemplate="dotnetlab://operations/{id}",Name="operation",MimeType="application/json")]
    public string ReadOperation(string id)=>Wire.Serialize(service.Status(id));
    [McpServerResource(UriTemplate="dotnetlab://artifacts/{id}/{offset}/{count}",Name="artifact_slice",MimeType="application/json")]
    public Task<string> ReadArtifact(string id,string offset,int count)=>service.ArtifactSliceAsync(id,Integer(offset),count);

    public Task<LabResponse> InvokeAsync(string tool,string json)=>InvokeCoreAsync(tool,json,mcpSurface:false);

    public Task<LabResponse> InvokeMcpAsync(string tool,JsonElement request)=>
        InvokeCoreAsync(tool,request.GetRawText(),mcpSurface:true);

    private Task<LabResponse> InvokeCoreAsync(string tool,string json,bool mcpSurface)
    {
        var options=mcpSurface?McpCatalog.Json:Wire.Json;
        string normalized=NormalizeToolName(tool);
        Type? targetType=normalized switch
        {
            "lab.discover"=>typeof(DiscoverRequest),
            "lab.inspect"=>typeof(InspectRequest),
            "lab.experiment"=>typeof(ExperimentRequest),
            "lab.run"=>typeof(RunRequest),
            "lab.query"=>typeof(QueryRequest),
            "lab.compare"=>typeof(CompareRequest),
            "lab.patch"=>typeof(PatchRequest),
            _=>null
        };
        if(targetType is null)
            return Task.FromResult(Error("invalid_request","Unknown tool."));
        try
        {
            return normalized switch
            {
                "lab.discover"=>Discover(DeserializeRequired<DiscoverRequest>(json,options)),
                "lab.inspect"=>Inspect(DeserializeRequired<InspectRequest>(json,options)),
                "lab.experiment"=>Experiment(DeserializeRequired<ExperimentRequest>(json,options)),
                "lab.run"=>Run(DeserializeRequired<RunRequest>(json,options)),
                "lab.query"=>Query(DeserializeRequired<QueryRequest>(json,options)),
                "lab.compare"=>Compare(DeserializeRequired<CompareRequest>(json,options)),
                "lab.patch"=>Patch(DeserializeRequired<PatchRequest>(json,options)),
                _=>Task.FromResult(Error("invalid_request","Unknown tool."))
            };
        }
        catch(JsonException ex)
        {
            return Task.FromResult(Error("invalid_request",McpCatalog.DescribeSchemaMismatch(targetType,json,mcpSurface,ex)));
        }
    }

    public static string NormalizeToolName(string tool)=>tool switch
    {
        "lab_discover"=>"lab.discover",
        "lab_inspect"=>"lab.inspect",
        "lab_experiment"=>"lab.experiment",
        "lab_run"=>"lab.run",
        "lab_query"=>"lab.query",
        "lab_compare"=>"lab.compare",
        "lab_patch"=>"lab.patch",
        _=>tool
    };

    private static T DeserializeRequired<T>(string json,JsonSerializerOptions options)=>
        JsonSerializer.Deserialize<T>(json,options)??throw new JsonException("Null request.");
}

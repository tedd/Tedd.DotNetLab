using System.Collections.Concurrent;
using System.Text.Json;
using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Artifacts;
using Tedd.DotNetLab.Collector.EventPipe;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Harness;
using Tedd.DotNetLab.Storage;

namespace Tedd.DotNetLab.Application;

public sealed partial class LabService : IAsyncDisposable
{
    public Catalog Catalog { get; }
    public ArtifactStore Artifacts { get; }
    public ResourceLimits Limits { get; }
    public WorkspaceContext Workspace { get; }
    public string? DefaultRepository { get; }
    private readonly ITargetRegistry targets;
    private readonly HarnessClient harness=new();
    private readonly object gate=new();
    private readonly ConcurrentDictionary<string,Job> jobs=new();
    public bool HasActiveOperations=>!jobs.IsEmpty||activityScheduler.State.UncertainMeasurements>0;
    private readonly Action<MutationEvent>? mutationJournalCommitted;
    private readonly Action<string>? normalBuildFileStaged;
    private readonly bool collectControllerResources;
    private readonly bool collectHostNoise;
    private readonly IHostNoiseMonitor hostNoiseMonitor;
    private readonly ITraceParserClient traceParser;
    private readonly ParserMeasurementGate activityScheduler;
    private readonly string approvedProfilerPath,profilerAttachWorkerAssemblyPath;
    private sealed class Job
    {
        public CancellationTokenSource Cancellation { get; }=new();
        public Task Work { get; set; }=Task.CompletedTask; public TaskCompletionSource Stop { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public LabService(string workspace,ResourceLimits? limits=null,ITargetRegistry? targetRegistry=null,Action<MutationEvent>? mutationJournalCommitted=null,bool collectControllerResources=true,ITraceParserClient? traceParser=null,ParserMeasurementGate? activityScheduler=null,Action<string>? normalBuildFileStaged=null,string? approvedProfilerPath=null,string? profilerAttachWorkerAssemblyPath=null,IHostNoiseMonitor? hostNoiseMonitor=null,bool collectHostNoise=true)
    {
        if(limits is not null) Policies.Validate(limits);
        targets=targetRegistry??new Targets();
        this.mutationJournalCommitted=mutationJournalCommitted;
        this.normalBuildFileStaged=normalBuildFileStaged;
        this.approvedProfilerPath=Path.GetFullPath(approvedProfilerPath??Path.Combine(AppContext.BaseDirectory,"Tedd.DotNetLab.Profiler.dll"));
        this.profilerAttachWorkerAssemblyPath=Path.GetFullPath(profilerAttachWorkerAssemblyPath??Path.Combine(AppContext.BaseDirectory,"Tedd.DotNetLab.Host.dll"));
        this.collectControllerResources=collectControllerResources;
        this.collectHostNoise=collectHostNoise;
        this.hostNoiseMonitor=hostNoiseMonitor??HostNoiseMonitor.Default;
        this.traceParser=traceParser??new TraceWorkerClient();
        Catalog=new(workspace,backupDiskReserveBytes:limits?.DiskReserveBytes??new ResourceLimits().DiskReserveBytes);
        try
        {
            Workspace=Catalog.ConfigureWorkspace(limits); Limits=Workspace.Policy.Limits;
            DefaultRepository=InferDefaultRepository(Catalog.Root);
            this.activityScheduler=activityScheduler??new ParserMeasurementGate(maximumQueuedActivities:Limits.MaximumQueuedActivities);
            if(this.activityScheduler.MaximumQueuedActivities!=Limits.MaximumQueuedActivities) throw new LabException("invalid_plan","Injected activity scheduler differs from the persisted workspace queue policy.");
            Artifacts=new(workspace,id=>Catalog.Retention(id).DeletionState is not null);
            Catalog.Recover(); RecoverArtifactDeletions();
        }
        catch { Catalog.Dispose(); throw; }
    }
    private void Upsert<T>(string id,string kind,T value)
    {
        NotebookRecord? previous=null;
        try { previous=Catalog.Get(id); }
        catch(LabException e) when(e.Code=="record_not_found") { }
        if(previous?.Hash!=Wire.Hash(value)) Catalog.Put(id,kind,value,previous?.Revision);
    }
    public IReadOnlyList<TargetInfo> Discover()
    {
        var result=new List<TargetInfo>();
        foreach(var target in targets.Discover())
        {
            TargetInfo current=target;
            try
            {
                var saved=Catalog.Get<TargetInfo>(target.Identity.Id);
                if(saved.Identity.StartTimeUtcTicks==target.Identity.StartTimeUtcTicks) current=saved;
            }
            catch(LabException e) when(e.Code=="record_not_found") { }
            Upsert(current.Identity.Id,"target",current); result.Add(current);
        }
        return result;
    }
    public TargetInfo Target(string id)
    {
        if(Catalog.Get(id).Kind!="target") throw new LabException("invalid_request","Expected a target ID.");
        return Catalog.Get<TargetInfo>(id);
    }
    public TargetInfo ResolveTarget(string? targetId,int? processId=null)
    {
        if(string.IsNullOrWhiteSpace(targetId)&&processId is null)
            throw new LabException("invalid_request","Provide target_id or process_id.");
        if(processId is <=0)
            throw new LabException("invalid_request","process_id must be a positive integer.");
        if(!string.IsNullOrWhiteSpace(targetId))
        {
            TargetInfo resolved;
            try { resolved=Target(targetId); }
            catch(LabException e) when(e.Code=="record_not_found")
            {
                Discover();
                resolved=Target(targetId);
            }
            if(processId.HasValue&&resolved.Identity.ProcessId!=processId.Value)
                throw new LabException("invalid_request","Provided target_id and process_id refer to different processes.");
            return resolved;
        }
        var matches=Discover().Where(t=>t.Identity.ProcessId==processId!.Value).ToArray();
        if(matches.Length==0)
            throw new LabException("target_gone",$"No discoverable .NET process found for process_id {processId!.Value}.");
        return matches[0];
    }
    public Task<HarnessHandshake> ScenariosAsync(string targetId,CancellationToken cancellation)=>
        ScenariosAsync(targetId,null,cancellation);
    public async Task<HarnessHandshake> ScenariosAsync(string? targetId,int? processId,CancellationToken cancellation)
    {
        var target=ResolveTarget(targetId,processId);
        targets.Verify(target.Identity,target.Identity.Epoch);
        var handshake=await harness.HandshakeAsync(target.Identity,cancellation);
        if(handshake.Target.StartTimeUtcTicks!=target.Identity.StartTimeUtcTicks||handshake.Target.ProcessId!=target.Identity.ProcessId)
            throw new LabException("target_identity_changed","Harness handshake mismatch.");
        var capabilities=new Dictionary<string,Capability>(target.Capabilities)
        {
            ["harness"]=new(handshake.Tainted?CapabilityState.Blocked:CapabilityState.Supported,
                handshake.Tainted?"Target is tainted.":"Registered scenario handshake verified.")
        };
        Upsert(target.Identity.Id,"target",target with { Identity=handshake.Target,Capabilities=capabilities });
        return handshake;
    }
    public Hypothesis Hypothesis(string mechanism,string prediction,IReadOnlyList<string> evidence,
        string? id=null,long? expectedRevision=null,string state="proposed")
    {
        string[] validStates = ["proposed", "planned", "testing", "supported", "not_supported", "inconclusive", "superseded", "abandoned"];
        if(string.IsNullOrWhiteSpace(mechanism)||mechanism.Length>8192)
            throw new LabException("invalid_request","Field 'mechanism' must be a non-empty string of at most 8192 characters.");
        if(string.IsNullOrWhiteSpace(prediction)||prediction.Length>8192)
            throw new LabException("invalid_request","Field 'prediction' must be a non-empty string of at most 8192 characters.");
        if(!validStates.Contains(state))
            throw new LabException("invalid_request",$"Invalid hypothesis state '{state}'. Allowed values: {string.Join(", ", validStates)}.");
        foreach(string item in evidence) Catalog.Get(item);
        var result=new Hypothesis(id??Wire.Id("hyp"),mechanism,prediction,state,evidence);
        Catalog.Put(result.Id,"hypothesis",result,expectedRevision);
        return result;
    }
    public Hypothesis ReviseHypothesis(string id,long? expectedRevision=null,string? mechanism=null,string? prediction=null,
        string? state=null,IReadOnlyList<string>? evidence=null,IReadOnlyList<string>? appendEvidence=null)
    {
        var record=Catalog.Get(id);
        if(record.Kind!="hypothesis") throw new LabException("invalid_request","Expected a hypothesis ID.");
        var current=Catalog.Get<Hypothesis>(id);
        IReadOnlyList<string> nextEvidence=evidence??current.EvidenceIds;
        if(appendEvidence is { Count:>0 })
            nextEvidence=nextEvidence.Concat(appendEvidence).Distinct(StringComparer.Ordinal).ToArray();
        return Hypothesis(
            mechanism??current.Mechanism,
            prediction??current.Prediction,
            nextEvidence,
            id,
            expectedRevision??record.Revision,
            state??current.State);
    }
    public Candidate Candidate(string name,string buildIdentity,IReadOnlyList<string> components)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>256||string.IsNullOrWhiteSpace(buildIdentity)||buildIdentity.Length>512||components.Count>100)
            throw new LabException("invalid_request","Invalid candidate identity.");
        foreach(string component in components)
            if(Catalog.Get(component).Kind!="candidate") throw new LabException("invalid_request","Unknown candidate component.");
        var result=new Candidate(Wire.Id("candidate"),name,buildIdentity,components);
        Catalog.Put(result.Id,"candidate",result);
        return result;
    }
    public ExperimentPlan Plan(ExperimentPlan plan,string? baselineId=null,string? baselineAliasId=null,string? compilationControlId=null)
    {
        plan=FreezeDiagnosticWindows(plan);
        plan=FreezeCompilationControl(plan,compilationControlId);
        Policies.Validate(plan);
        if(plan.Variants.Count==1&&(baselineId is not null||baselineAliasId is not null))
            throw new LabException("invalid_plan","Single-variant plans cannot be bound to a baseline.");
        plan=FreezeBaseline(plan,baselineId,baselineAliasId);
        if(plan.Factorial is { } factorial)
        {
            Record<Candidate>(factorial.ComponentAId,"candidate"); Record<Candidate>(factorial.ComponentBId,"candidate");
            var combined=Record<Candidate>(factorial.CombinationId,"candidate");
            if(combined.Components.Count!=2||!combined.Components.Contains(factorial.ComponentAId)||!combined.Components.Contains(factorial.ComponentBId))
                throw new LabException("invalid_plan","The registered joint candidate must compose exactly the two declared components.");
        }
        if(plan.FreshNormalBuild)
            throw new LabException("invalid_plan","Fresh normal builds require a registered confirmation plan and owned process launches.");
        if(plan.Analysis.FamilySize<plan.Variants.Count-1)
            throw new LabException("invalid_plan","Comparison family does not cover all candidate arms.");
        plan=plan with { Id=Wire.Id("plan") };
        Catalog.Put(plan.Id,"plan",plan);
        return plan;
    }
    public WorkspaceContext DiscoverWorkspaceInfo() =>
        Workspace with { DefaultRepository = DefaultRepository, KnownRepositories = Catalog.ListKnownRepositories(), CodeSafety = GetCodeSafetyPolicy() };

    public CodeSafetyPolicy GetCodeSafetyPolicy() => Catalog.GetCodeSafetyPolicy();

    public CodeSafetyPolicy SetCodeSafetyPolicy(CodeSafetyMode mode, string? rationale = null, bool userApproved = false, long? expectedRevision = null)
    {
        if (!Enum.IsDefined(mode))
            throw new LabException("invalid_request", "Field 'mode' must be 'safe' or 'unsafe'.");
        string? normalizedRationale = string.IsNullOrWhiteSpace(rationale) ? null : rationale.Trim();
        if (normalizedRationale is { Length: > 2048 })
            throw new LabException("invalid_request", "Field 'rationale' must be at most 2048 characters.");
        if (mode == CodeSafetyMode.Unsafe)
        {
            if (!userApproved)
                throw new LabException("invalid_request",
                    "Switching to unsafe mode requires explicit user approval (set user_approved=true after consulting the user about the specific unsafe opportunity and tradeoffs).");
            if (normalizedRationale is null)
                throw new LabException("invalid_request",
                    "Switching to unsafe mode requires a non-empty rationale describing the user-approved unsafe opportunity.");
        }
        return Catalog.SetCodeSafetyPolicy(mode, normalizedRationale, expectedRevision);
    }

    private static string? InferDefaultRepository(string workspaceRoot)
    {
        string? envRepo = Environment.GetEnvironmentVariable("DOTNETLAB_REPOSITORY");
        if (!string.IsNullOrWhiteSpace(envRepo))
            return NormalizeRepository(envRepo);
        string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        if (string.Equals(Path.GetFileName(trimmed), ".DotNetLab", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Directory.GetParent(trimmed)?.Name;
            if (!string.IsNullOrWhiteSpace(parent))
                return NormalizeRepository(parent);
        }
        return null;
    }

    public static string? NormalizeRepository(string? value)
    {
        if (value is null) return null;
        string trimmed = value.Trim().Replace('\\', '/').Trim('/');
        if (trimmed.Length is < 1 or > 128 || trimmed.Any(char.IsControl))
            throw new LabException("invalid_request", "Field 'repository' must be 1–128 printable characters.");
        return trimmed.ToLowerInvariant();
    }

    public string? ResolveRepositoryScope(string? explicitRepository, bool allRepositories)
    {
        if (allRepositories) return null;
        if (explicitRepository is not null) return NormalizeRepository(explicitRepository);
        return DefaultRepository;
    }

    public static string[]? ParseStatusFilter(string? status, IReadOnlyList<string>? allowedValues = null)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        var parsed = status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (parsed.Length == 0 || parsed.Length > 16)
            throw new LabException("invalid_request", "Field 'status' must contain 1–16 comma-separated values.");
        if (allowedValues is not null)
        {
            foreach (string s in parsed)
            {
                if (!allowedValues.Contains(s, StringComparer.Ordinal))
                    throw new LabException("invalid_request", $"Invalid status filter '{s}'. Allowed values: {string.Join(", ", allowedValues)}.");
            }
        }
        return parsed;
    }

    public WorkItem WorkItem(string question,int priority,IReadOnlyList<string> dependencies,IReadOnlyList<string> evidence,
        string? id=null,long? expectedRevision=null,string state="todo",string? repository=null)
    {
        string[] validStates = ["todo", "active", "done", "blocked", "abandoned"];
        if (string.IsNullOrWhiteSpace(question) || question.Length > 8192)
            throw new LabException("invalid_request", "Field 'question' must be a non-empty string of at most 8192 characters.");
        if (priority is < 0 or > 100)
            throw new LabException("invalid_request", $"Field 'priority' must be in [0, 100], got {priority}.");
        if (dependencies.Count > 100)
            throw new LabException("invalid_request", "Field 'dependencies' supports at most 100 items.");
        if (!validStates.Contains(state, StringComparer.Ordinal))
            throw new LabException("invalid_request", $"Invalid work item state '{state}'. Allowed values: {string.Join(", ", validStates)}.");
        string identity=id??Wire.Id("work");
        var visited=new HashSet<string>();
        void Visit(string node,int depth)
        {
            if(node==identity) throw new LabException("dependency_cycle","Work-item dependencies form a cycle.");
            if(depth>64||visited.Count>1000) throw new LabException("resource_limit","Dependency graph exceeds policy.");
            if(!visited.Add(node)) return;
            if(Catalog.Get(node).Kind!="work_item") throw new LabException("invalid_request",$"Dependency '{node}' is not a work_item record.");
            foreach(string child in Catalog.Get<WorkItem>(node).Dependencies) Visit(child,depth+1);
        }
        foreach(string dependency in dependencies) Visit(dependency,0);
        foreach(string item in evidence) Catalog.Get(item);
        string? effectiveRepo = NormalizeRepository(repository) ?? DefaultRepository;
        var result=new WorkItem(identity,question,priority,state,dependencies,evidence,effectiveRepo);
        Catalog.Put(result.Id,"work_item",result,expectedRevision);
        return result;
    }

    public WorkItem ReviseWorkItem(string id,long? expectedRevision=null,string? question=null,int? priority=null,string? state=null,
        IReadOnlyList<string>? dependencies=null,IReadOnlyList<string>? appendDependencies=null,
        IReadOnlyList<string>? evidence=null,IReadOnlyList<string>? appendEvidence=null,string? repository=null)
    {
        var record=Catalog.Get(id);
        if (record.Kind != "work_item") throw new LabException("invalid_request", $"Expected a work_item ID, got '{record.Kind}'.");
        var current=Catalog.Get<WorkItem>(id);
        IReadOnlyList<string> nextDeps = dependencies ?? current.Dependencies;
        if (appendDependencies is { Count: > 0 })
            nextDeps = nextDeps.Concat(appendDependencies).Distinct(StringComparer.Ordinal).ToArray();
        IReadOnlyList<string> nextEvidence = evidence ?? current.EvidenceIds;
        if (appendEvidence is { Count: > 0 })
            nextEvidence = nextEvidence.Concat(appendEvidence).Distinct(StringComparer.Ordinal).ToArray();
        string? nextRepo = NormalizeRepository(repository) ?? current.Repository ?? DefaultRepository;
        return WorkItem(
            question ?? current.Question,
            priority ?? current.Priority,
            nextDeps,
            nextEvidence,
            id,
            expectedRevision ?? record.Revision,
            state ?? current.State,
            nextRepo);
    }
    public ManualDecision Decision(string comparisonId,string action,string rationale)
    {
        if(Catalog.Get(comparisonId).Kind!="comparison"||action.Length>256||rationale.Length>8192)
            throw new LabException("invalid_request","Invalid decision.");
        var decision=new ManualDecision(Wire.Id("decision"),comparisonId,action,rationale);
        Catalog.Put(decision.Id,"decision",decision);
        return decision;
    }
    public Operation StartCapture(string targetId,long epoch,string profile,int seconds,string key,
        bool allowEarlyExit=false,IReadOnlyList<ProviderSpec>? extraProviders=null,CaptureTriggerPolicy? trigger=null)
    {
        var target=ResolveTarget(targetId).Identity;
        targets.Verify(target,epoch);
        var resolved=Profiles.Resolve(profile);
        if(resolved.Providers.Count==0||seconds<1||seconds>Limits.MaximumDurationSeconds)
            throw new LabException("invalid_plan","Invalid capture profile or duration.");
        ValidateExtraProviders(extraProviders);
        trigger?.Validate();
        if(trigger is { Mode: CaptureTriggerMode.StdoutRegex })
            throw new LabException("invalid_request","trigger.mode='stdout_regex' is only supported by launch_capture.");
        string hash=Wire.Hash(new { targetId=target.Id,epoch,profile_hash=resolved.Hash,seconds,allowEarlyExit,extraProviders,trigger });
        return Start("capture",target,key,hash,async(op,token)=>
        {
            Capture capture;
            using(var permit=await activityScheduler.EnterMeasurementAsync(op.Id,"capture",BenchmarkLoadMode.Quiet,token))
            {
                targets.Verify(target,epoch);
                if(trigger is { Mode: CaptureTriggerMode.Delay, DelayMilliseconds: > 0 })
                    await Task.Delay(trigger.DelayMilliseconds,token);
                var mergedExtra=MergeTriggerProvider(extraProviders,trigger);
                var noiseCapture=BeginHostNoiseCapture(target.ProcessId);
                Func<string,BenchmarkQualitySummary?> finalizeQuality=capId=>FinalizeBenchmarkQuality(op.Id,capId,"capture",BenchmarkLoadMode.Quiet,permit,noiseCapture,
                    new TimingNoiseMetrics(0,null,null,null,null,0,null,null,0,0,0,0,null,null));
                if(trigger is { Mode: CaptureTriggerMode.EventSourceMarker or CaptureTriggerMode.Spike })
                {
                    var triggerStop=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var watcherCts=CancellationTokenSource.CreateLinkedTokenSource(token);
                    var combinedStop=Task.WhenAny(triggerStop.Task,jobs[op.Id].Stop.Task);
                    int capSec=Math.Min(Limits.MaximumDurationSeconds,Math.Max(seconds,trigger.MaximumWaitSeconds+trigger.PostTriggerSeconds));
                    var sw=System.Diagnostics.Stopwatch.StartNew();
                    var watcherTask=WatchEventPipeTriggerAsync(target.ProcessId,trigger,sw,triggerStop,watcherCts.Token);
                    try
                    {
                        capture=await new EventPipeCollector(Catalog,Artifacts,targets,new EventPipeSessionFactory(),Limits)
                            .CaptureAsync(op.Id,target,profile,capSec,token,stopRequested:combinedStop,
                                allowEarlyExit:allowEarlyExit,extraProviders:mergedExtra,finalizeQuality:finalizeQuality);
                    }
                    finally
                    {
                        watcherCts.Cancel();
                        try { await watcherTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                    }
                }
                else
                {
                    capture=await new EventPipeCollector(Catalog,Artifacts,targets,new EventPipeSessionFactory(),Limits)
                        .CaptureAsync(op.Id,target,profile,seconds,token,stopRequested:jobs[op.Id].Stop.Task,
                            allowEarlyExit:allowEarlyExit,extraProviders:mergedExtra,finalizeQuality:finalizeQuality);
                }
            }
            if(capture.ArtifactId is not null) await AnalyzeSafelyAsync(capture.Id,token);
            bool completedOk=capture.State==CaptureState.Sealed ||
                (allowEarlyExit && capture.State==CaptureState.Incomplete && capture.ArtifactId is not null &&
                 capture.Reason=="stream_ended_before_requested_duration");
            Catalog.Transition(op.Id,completedOk?OperationState.Completed:OperationState.Failed,capture.Id,completedOk?null:capture.Reason);
            return true;
        });
    }
    public async Task<Operation> StartExecutionAsync(string targetId,long epoch,string planId,
        string key,CancellationToken cancellation,BenchmarkLoadMode? expectedLoad=null,bool allowConcurrent=false,
        QuietGatePolicy? quietGate=null)
    {
        var initial=ResolveTarget(targetId).Identity;
        targetId=initial.Id;
        targets.Verify(initial,epoch);
        if(Catalog.Get(planId).Kind!="plan") throw new LabException("invalid_request","Expected frozen plan ID.");
        var plan=Catalog.Get<ExperimentPlan>(planId); Policies.Validate(plan);
        BenchmarkLoadMode effectiveLoad=expectedLoad??plan.ExpectedLoad??BenchmarkLoadMode.Quiet;
        ValidateLoadMode(effectiveLoad,allowConcurrent);
        QuietGatePolicy? effectiveGate=quietGate??plan.QuietGate;
        effectiveGate?.Validate();
        ulong? affinityMask=effectiveGate is not null && effectiveGate.AffinityMode!=CpuAffinityMode.None
            ? CpuTopology.Current.ResolveMask(effectiveGate.AffinityMode,effectiveGate.AffinityMask)
            : null;
        if(plan.Baseline is not null) await VerifyBaselineAsync(plan.Baseline,cancellation);
        bool hasCapture=Profiles.Resolve(plan.Profile).Providers.Count>0;
        var handshake=await ScenariosAsync(targetId,cancellation);
        if(handshake.Target.Epoch!=epoch) throw new LabException("stale_epoch","Scenario epoch differs from the frozen execution request.");
        if(handshake.Tainted) throw new LabException("target_tainted","Harness is tainted.");
        if(plan.Profile=="quiet-validation"&&handshake.ProbeHelper?.Active==true)
            throw new LabException("observer_mismatch","Quiet validation requires inactive selected probes.");
        if(plan.Profile=="targeted-probes"&&(handshake.ProbeHelper?.Active!=true||string.IsNullOrEmpty(handshake.ProbeHelper.ActivePlanHash)))
            throw new LabException("profile_requires_probes","Targeted-probes execution requires a verified installed probe plan.");
        Tedd.DotNetLab.Transport.Local.ProfilerHandshake? qualifiedNative=null;
        if(OperatingSystem.IsLinux()&&handshake.Runtime?.NativeProfilerPresent==true)
        {
            var native=await ProfilerAsync(targetId,cancellation);
            if(Target(targetId).Capabilities["timing_probes"].State==CapabilityState.Supported) qualifiedNative=native;
        }
        ExecutionQualification.Validate(handshake,plan.Profile,plan.CompilationControl is not null,qualifiedNative,plan.TargetRuntimeVersion);
        var descriptor=handshake.Scenarios.SingleOrDefault(s=>s.Id==plan.ScenarioId)
            ?? throw new LabException("scenario_not_found","Scenario is not registered.");
        if(descriptor.Version!=plan.ScenarioVersion||descriptor.InputHash!=plan.InputHash||plan.Variants.Any(v=>!descriptor.Variants.Contains(v)))
            throw new LabException("invalid_plan","Frozen scenario/input/variants differ from the target.");
        var control=plan.CompilationControl is null?null:await VerifyCompilationControlAsync(plan.CompilationControl,cancellation);
        var compilation=await CompilationRegimeAsync(handshake.Target,handshake.Runtime,plan,descriptor,control,cancellation);
        string observer=compilation is null?Wire.Serialize(new { external="other_observers_unknown",probe=handshake.ProbeHelper }):
            Wire.Serialize(new { external="other_observers_unknown",probe=handshake.ProbeHelper,compilation });
        VerifyBaselineTarget(plan,handshake,descriptor,observer,compilation);
        if(plan.Profile=="targeted-probes"&&!(descriptor.MutationScopes?.Contains(handshake.ProbeHelper!.MethodScope!)??false))
            throw new LabException("scenario_scope_mismatch","Targeted-probes scenario does not declare the selected method scope.");
        string hash=Wire.Hash(new { targetId,epoch,plan_id=planId,plan_hash=Wire.Hash(plan),expected_load=effectiveLoad,allow_concurrent=allowConcurrent,quiet_gate=effectiveGate });
        return Start("execution",handshake.Target,key,hash,async(op,token)=>
        {
            var execution=new ExecutionRecord(Wire.Id("exec"),plan.Id,Wire.Hash(plan),handshake.Target,"running",[],DateTimeOffset.UtcNow);
            long revision=Catalog.Put(execution.Id,"execution",execution).Revision;
            var runIds=new List<string>();
            var collectedMeasurements=new List<Measurement>(plan.Blocks*plan.Variants.Count);
            var random=new DeterministicRandom(plan.Seed);
            Task<Capture>? captureTask=null;
            var captureStop=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? captureId=null;
            using var executionPermit=await AcquireCoordinatedMeasurementAsync(op.Id,"execution",effectiveLoad,allowConcurrent,token);
            var end=DateTimeOffset.UtcNow.AddSeconds(plan.MaximumDurationSeconds);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(plan.MaximumDurationSeconds));
            var noiseCapture=BeginHostNoiseCapture(handshake.Target.ProcessId);
            bool gateActive=effectiveGate?.Enabled==true && effectiveLoad==BenchmarkLoadMode.Quiet;
            var gateTracker=new QuietGateTracker(gateActive?effectiveGate:null,affinityMask);
            try
            {
                if(hasCapture)
                {
                    targets.Verify(handshake.Target,epoch);
                    var collecting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    captureTask=new EventPipeCollector(Catalog,Artifacts,targets,new EventPipeSessionFactory(),Limits)
                        .CaptureAsync(op.Id,handshake.Target,plan.Profile,plan.MaximumDurationSeconds,deadline.Token,
                            stopRequested:captureStop.Task,collecting:collecting);
                    await collecting.Task.WaitAsync(TimeSpan.FromSeconds(10),deadline.Token);
                }
                for(int block=0;block<plan.Blocks;block++)
                {
                    string blockId=execution.Id+"-block-"+block;
                    var order=random.Shuffle(plan.Variants);
                    int attempt=0;
                    while(true)
                    {
                        if(gateActive)
                            await gateTracker.WaitUntilQuietAsync(hostNoiseMonitor,handshake.Target.ProcessId,deadline.Token);
                        var blockProbe=gateActive?hostNoiseMonitor.BeginBlockProbe(handshake.Target.ProcessId,affinityMask):null;
                        var pendingRuns=new List<(RunRecord Run,Measurement Measurement)>(order.Length);
                        for(int arm=0;arm<order.Length;arm++)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            targets.Verify(handshake.Target,epoch);
                            var currentHandshake=await harness.HandshakeAsync(handshake.Target,deadline.Token);
                            if(currentHandshake.Target!=handshake.Target||currentHandshake.Tainted||
                                Wire.Hash(currentHandshake.ProbeHelper)!=Wire.Hash(handshake.ProbeHelper)||Wire.Hash(currentHandshake.Runtime)!=Wire.Hash(handshake.Runtime))
                                throw new LabException("run_identity_changed","Build, runtime, observer, or target identity changed during the frozen execution.");
                            var beforeCompilation=await CompilationRegimeAsync(handshake.Target,currentHandshake.Runtime,plan,descriptor,control,deadline.Token);
                            if(Wire.Hash(beforeCompilation)!=Wire.Hash(compilation)) throw new LabException("run_identity_changed","Compilation regime changed before measurement.");
                            VerifyBaselineTarget(plan,currentHandshake,descriptor,observer,compilation);
                            string runId=Wire.Id("run");
                            var request=new RunRequest(execution.Id,runId,blockId,plan.ScenarioId,order[arm],
                                plan.OperationsPerRun,plan.WarmupBatches,true,!descriptor.IsAsync,epoch,handshake.Target,end,
                                ProcessorAffinityMask:affinityMask,WarmupPolicy:plan.WarmupPolicy);
                            var measurement=await ExecuteMeasuredAsync(request,deadline.Token,executionPermit);
                            Policies.Validate(measurement);
                            if(!measurement.Correct||!measurement.Quiescent||measurement.ExecutionId!=execution.Id||
                                measurement.RunId!=runId||measurement.BlockId!=blockId||measurement.Variant!=order[arm]||
                                measurement.CompletedOperations!=plan.OperationsPerRun||measurement.InputHash!=plan.InputHash||
                                measurement.ScenarioVersion!=plan.ScenarioVersion)
                                throw new LabException("scenario_failed","Measurement identity, correctness, or completed work differs from the frozen request.");
                            var after=await harness.HandshakeAsync(handshake.Target,deadline.Token);
                            if(after.Target!=handshake.Target||after.Tainted||Wire.Hash(after.Runtime)!=Wire.Hash(currentHandshake.Runtime)||
                                Wire.Hash(after.ProbeHelper)!=Wire.Hash(currentHandshake.ProbeHelper))
                                throw new LabException("run_identity_changed","Execution changed its retained runtime or observer identity.");
                            var afterCompilation=await CompilationRegimeAsync(handshake.Target,after.Runtime,plan,descriptor,control,deadline.Token);
                            if(Wire.Hash(afterCompilation)!=Wire.Hash(compilation)) throw new LabException("run_identity_changed","Compilation regime changed during measurement.");
                            var run=new RunRecord(runId,execution.Id,plan.Id,Wire.Hash(plan),block,arm,handshake.Target,
                                descriptor,Profiles.Resolve(plan.Profile).Hash,observer,measurement,handshake.Runtime,compilation);
                            pendingRuns.Add((run,measurement));
                        }
                        if(gateActive && blockProbe is not null)
                        {
                            var blockDelta=hostNoiseMonitor.EndBlockProbe(blockProbe);
                            if(gateTracker.EvaluateBlockContention(block,attempt,blockDelta,out bool shouldRetry) && shouldRetry)
                            {
                                attempt++;
                                continue;
                            }
                        }
                        foreach(var (run,measurement) in pendingRuns)
                        {
                            Catalog.Put(run.Id,"run",run);
                            var artifact=await Artifacts.WriteJsonAsync(op.Id,measurement,"harness/1");
                            Upsert(artifact.Id,"artifact",artifact);
                            Catalog.Put(run.Id+"-measurement","measurement_artifact",new { run_id=run.Id,artifact_id=artifact.Id });
                            runIds.Add(run.Id);
                            collectedMeasurements.Add(measurement);
                            execution=execution with { RunIds=runIds.ToArray() };
                            revision=Catalog.Put(execution.Id,"execution",execution,revision).Revision;
                        }
                        break;
                    }
                    if(block+1<plan.Blocks) RecordHostNoiseInterval(noiseCapture);
                }
                var gateEvidence=(gateActive||affinityMask is >0)?gateTracker.BuildEvidence():null;
                var qualitySummary=FinalizeBenchmarkQuality(op.Id,execution.Id,"execution",effectiveLoad,executionPermit,noiseCapture,
                    BenchmarkQualityEvaluator.ComputeTimingMetrics(collectedMeasurements),quietGate:gateEvidence);
                captureStop.TrySetResult();
                AnalysisIndex? executionAnalysis=null;
                if(captureTask is not null)
                {
                    var capture=await captureTask;
                    captureId=capture.Id;
                    executionPermit.Dispose();
                    executionAnalysis=await AnalyzeSafelyAsync(captureId,token);
                }
                execution=execution with { State="completed",RunIds=runIds.ToArray(),EndedAt=DateTimeOffset.UtcNow,CaptureId=captureId,AnalysisId=executionAnalysis?.Id,BenchmarkQuality=qualitySummary };
                Catalog.Put(execution.Id,"execution",execution,revision);
                Catalog.Transition(op.Id,OperationState.Completed,execution.Id);
                return true;
            }
            catch(Exception e) when(e is not OutOfMemoryException)
            {
                captureStop.TrySetResult();
                if(captureTask is not null)
                {
                    var capture=await captureTask;
                    captureId=capture.Id;
                }
                var gateEvidence=(gateActive||affinityMask is >0)?gateTracker.BuildEvidence():null;
                var qualitySummary=FinalizeBenchmarkQuality(op.Id,execution.Id,"execution",effectiveLoad,executionPermit,noiseCapture,
                    BenchmarkQualityEvaluator.ComputeTimingMetrics(collectedMeasurements),quietGate:gateEvidence);
                string code=e is LabException error?error.Code:e is OperationCanceledException?"target_tainted":"execution_failed";
                Catalog.Put(execution.Id,"execution",execution with { State="failed",RunIds=runIds.ToArray(),
                    EndedAt=DateTimeOffset.UtcNow,Failure=code,CaptureId=captureId,BenchmarkQuality=qualitySummary },revision);
                bool quiescent=e is LabException failure && failure.Code is "scenario_failed" or "permission_denied" or "invalid_measurement";
                Catalog.Transition(op.Id,quiescent?OperationState.Failed:OperationState.Tainted,execution.Id,code,FormatErrorDetail(e));
                return quiescent;
            }
        });
    }
    private static string FormatErrorDetail(Exception e)
    {
        string detail=e is LabException?e.Message:$"{e.GetType().Name}: {e.Message}";
        if(e is not LabException)
        {
            string? topFrame=e.StackTrace?.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if(!string.IsNullOrEmpty(topFrame)) detail+=" | "+topFrame;
        }
        return detail.Length<=2048?detail:detail[..2048];
    }
    private Operation Start(string kind,TargetIdentity target,string key,string hash,Func<Operation,CancellationToken,Task<bool>> action,
        string? recoverySourceOperationId=null)
    {
        lock(gate)
        {
            var operation=Catalog.Accept("local",key,hash,kind,target.Id,Workspace.Policy.Id);
            if(operation.State!=OperationState.Accepted||jobs.ContainsKey(operation.Id)) return operation;
            if(jobs.Count>=Limits.MaximumConcurrentOperations)
            {
                Catalog.Transition(operation.Id,OperationState.Failed,error:"resource_limit");
                throw new LabException("resource_limit","Workspace concurrent-operation cap reached.");
            }
            try
            {
                if(recoverySourceOperationId is null) Catalog.AcquireLease(target.Id,operation.Id);
                else Catalog.AcquireMutationRecoveryLease(target.Id,operation.Id,recoverySourceOperationId);
            }
            catch(LabException e)
            {
                if(e.Code=="lease_conflict") Catalog.ReleaseIdempotencyOnConflict("local",key,operation.Id);
                Catalog.Transition(operation.Id,OperationState.Failed,error:e.Code,errorDetail:e.Message);
                throw;
            }
            var job=new Job();
            jobs[operation.Id]=job;
            Catalog.Transition(operation.Id,OperationState.Running);
            job.Work=Task.Run(async()=>
            {
                bool quiescent=kind is not ("execution" or "mutation" or "mutation_recovery" or "individual_latencies" or "live_benchmark" or "profiler_attach");
                try { RecordControllerResources(operation.Id,"before",true); quiescent=await action(operation,job.Cancellation.Token); }
                catch(Exception e) when(e is not OutOfMemoryException)
                {
                    string code=e is LabException error?error.Code:e is OperationCanceledException?"cancelled":"operation_failed";
                    if(kind=="stack_analysis")
                        Catalog.Put(operation.Id+"-failure","stack_analysis_failure",new { code,error_type=e.GetType().Name,
                            message=e.Message.Length>4096?e.Message[..4096]:e.Message });
                    if(!Lifecycle.Terminal(Catalog.GetOperation(operation.Id).State))
                        Catalog.Transition(operation.Id,kind is "execution" or "mutation" or "mutation_recovery" or "individual_latencies" or "live_benchmark" or "profiler_attach"?OperationState.Tainted:OperationState.Failed,error:code,errorDetail:FormatErrorDetail(e));
                }
                finally
                {
                    RecordControllerResources(operation.Id,"after",quiescent);
                    Catalog.ReleaseLease(target.Id,operation.Id,quiescent);
                    jobs.TryRemove(operation.Id,out _);
                    job.Cancellation.Dispose();
                }
            });
            return Catalog.GetOperation(operation.Id);
        }
    }
    public Operation Status(string operationId) => Catalog.GetOperation(operationId);
    public Operation Cancel(string operationId)
    {
        lock(gate)
        {
            var operation=Status(operationId);
            if(Lifecycle.Terminal(operation.State)) return operation;
            if(!jobs.TryGetValue(operationId,out var job)) throw new LabException("operation_interrupted","Operation has no active worker.");
            Catalog.Transition(operationId,OperationState.CancellationRequested);
            job.Cancellation.Cancel();
            return Status(operationId);
        }
    }
    public Operation StopCapture(string operationId)
    {
        lock(gate)
        {
            var operation=Status(operationId);
            if(operation.Kind!="capture") throw new LabException("invalid_request","Expected a capture operation.");
            if(Lifecycle.Terminal(operation.State)) return operation;
            if(!jobs.TryGetValue(operationId,out var job)) throw new LabException("operation_interrupted","Operation has no active worker.");
            job.Stop.TrySetResult();
            return Status(operationId);
        }
    }
    private async Task<AnalysisIndex?> AnalyzeSafelyAsync(string captureId,CancellationToken cancellation=default)
    {
        try { return await AnalyzeAsync(captureId,cancellation); }
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            Catalog.Put(Wire.Id("analysis-failure"),"analysis_failure",new { capture_id=captureId,
                code=e is LabException error?error.Code:"analysis_failed" });
            return null;
        }
    }
    public async Task<AnalysisIndex> AnalyzeAsync(string captureId,CancellationToken cancellation=default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(Limits.MaximumParserDurationSeconds,Limits.MaximumDurationSeconds)));
        using var permit=await activityScheduler.EnterParserAsync(deadline.Token);
        var capture=Catalog.Get<Capture>(captureId);
        if(capture.ArtifactId is null) throw new LabException("capture_incomplete","Capture has no sealed bytes.");
        var artifact=Catalog.Get<Artifact>(capture.ArtifactId);
        var summary=await ParseTraceAsync(capture,artifact,Wire.Id("trace-parse"),deadline.Token);
        var derived=await Artifacts.WriteJsonAsync(summary.Id,summary,TraceAnalyzer.Version,cancellation:deadline.Token);
        Upsert(derived.Id,"artifact",derived);
        var index=new AnalysisIndex(summary.Id,capture.Id,derived.Id,summary.ParserVersion,summary.Quality);
        Catalog.Put(index.Id,"analysis",index);
        Catalog.Put(index.Id+"-capture","capture_analysis",new { capture_id=captureId,analysis_id=index.Id });
        return index;
    }
    public async Task<TraceSummary> AnalysisAsync(string analysisId)
    {
        var index=Catalog.Get<AnalysisIndex>(analysisId);
        var artifact=Catalog.Get<Artifact>(index.ArtifactId);
        if(artifact.Length>16777216) throw new LabException("resource_limit","Analysis payload exceeds memory policy.");
        return Wire.Deserialize<TraceSummary>(await File.ReadAllTextAsync(await Artifacts.VerifiedPathAsync(artifact)));
    }
    public async Task<MetricResult> MetricAsync(string analysisId,string metric)
    {
        var summary=await AnalysisAsync(analysisId);
        var capture=Catalog.Get<Capture>(summary.CaptureId);
        try { await Artifacts.VerifyAsync(Catalog.Get<Artifact>(summary.ArtifactId).Hash,Catalog.Get<Artifact>(summary.ArtifactId).Length); }
        catch(LabException e) when(e.Code=="artifact_expired")
        { return new(metric,Availability.ArtifactExpired,null,"unknown","capture_process","Raw evidence expired."); }
        return new TraceAnalyzer().Metric(summary,capture,metric);
    }
    private IReadOnlyList<Comparison> CompareElapsed(string executionId)
    {
        var execution=Catalog.Get<ExecutionRecord>(executionId);
        var plan=Catalog.Get<ExperimentPlan>(execution.PlanId);
        if(plan.Variants.Count<2) throw new LabException("not_comparable","Single-variant plans cannot be statistically compared; query their runs or diagnostic capture instead.");
        if(execution.State!="completed") throw new LabException("not_comparable","Execution did not complete its frozen sample budget.");
        if(execution.PlanHash!=Wire.Hash(plan)||execution.RunIds.Count!=plan.Blocks*plan.Variants.Count)
            throw new LabException("not_comparable","Execution/plan integrity or sample budget differs.");
        var runs=execution.RunIds.Select(Catalog.Get<RunRecord>).ToArray();
        var result=new List<Comparison>();
        foreach(string candidate in plan.Variants.Skip(1))
        {
            var pairs=new List<CostPair>();
            var blockers=new List<string>();
            for(int block=0;block<plan.Blocks;block++)
            {
                var b=runs.Single(r=>r.BlockOrdinal==block&&r.Measurement.Variant==plan.Variants[0]);
                var c=runs.Single(r=>r.BlockOrdinal==block&&r.Measurement.Variant==candidate);
                if(b.PlanHash!=execution.PlanHash||c.PlanHash!=execution.PlanHash||b.ProfileHash!=c.ProfileHash||
                    b.Target.RuntimeVersion!=c.Target.RuntimeVersion||b.ObserverState!=c.ObserverState||Wire.Hash(b.Compilation)!=Wire.Hash(c.Compilation)||
                    !b.Measurement.Correct||!c.Measurement.Correct||!b.Measurement.Quiescent||!c.Measurement.Quiescent)
                    blockers.Add("run_fingerprint_or_correctness_mismatch");
                double Value(RunRecord r)=>plan.PrimaryMetric=="scenario.elapsed_ns"?r.Measurement.ElapsedNanoseconds:r.Measurement.NanosecondsPerOperation;
                pairs.Add(new(b.Measurement.BlockId,b.Measurement.BlockId,Value(b),Value(c),b.Id,c.Id));
            }
            string comparisonId="cmp-"+Wire.Hash(new { execution_id=executionId,candidate,algorithm=StatisticalEngine.Version,plan=execution.PlanHash,
                inputs=runs.Select(Wire.Hash).ToArray() });
            try { result.Add(Catalog.Get<Comparison>(comparisonId)); continue; }
            catch(LabException e) when(e.Code=="record_not_found") { }
            // A same-process plan cannot itself establish fresh-process promotion.
            var measurementPairs=new List<(Measurement Baseline,Measurement Candidate)>(plan.Blocks);
            for(int block=0;block<plan.Blocks;block++)
            {
                var b=runs.Single(r=>r.BlockOrdinal==block&&r.Measurement.Variant==plan.Variants[0]);
                var c=runs.Single(r=>r.BlockOrdinal==block&&r.Measurement.Variant==candidate);
                measurementPairs.Add((b.Measurement,c.Measurement));
            }
            var (threadCycles,zeroOverlap)=SummarizeCyclesAndOverlap(pairs,measurementPairs);
            var rawComparison=StatisticalEngine.Paired(pairs,plan.Analysis,plan.IndependentBlocks,false,blockers)
                with { Id=comparisonId,ThreadCycles=threadCycles,ZeroOverlap=zeroOverlap };
            var comparison=rawComparison with { BenchmarkQuality=BenchmarkQualityEvaluator.AnnotateEffectResolution(execution.BenchmarkQuality,rawComparison) };
            Catalog.Put(comparisonId,"comparison",comparison);
            foreach(string runId in comparison.RunIds)
            {
                var reference=Catalog.Get<JsonElement>(runId+"-measurement");
                Catalog.Pin(reference.GetProperty("artifact_id").GetString()!,"comparison_input");
            }
            result.Add(comparison);
        }
        return result;
    }
    public async Task<string> ArtifactSliceAsync(string artifactId,long offset,int count)
    {
        if(offset<0||count is <1 or >48128) throw new LabException("resource_limit","Artifact read budget is invalid.");
        var artifact=Catalog.Get<Artifact>(artifactId);
        if(offset>artifact.Length) throw new LabException("invalid_cursor","Offset exceeds immutable artifact length.");
        await using var file=new FileStream(await Artifacts.VerifiedPathAsync(artifact),FileMode.Open,FileAccess.Read,FileShare.Read);
        file.Position=offset;
        byte[] bytes=new byte[(int)Math.Min(count,artifact.Length-offset)];
        await file.ReadExactlyAsync(bytes);
        return Wire.Serialize(new { artifact_id=artifactId,offset,encoding="base64",data=Convert.ToBase64String(bytes),
            truncated=offset+bytes.Length<artifact.Length,next_offset=offset+bytes.Length<artifact.Length?(long?)(offset+bytes.Length):null });
    }
    public async ValueTask DisposeAsync()
    {
        Job[] active=jobs.Values.ToArray();
        foreach(var job in active) { try { job.Cancellation.Cancel(); } catch(ObjectDisposedException) { } }
        activityScheduler.Close();
        await Task.WhenAll(active.Select(j=>j.Work)).WaitAsync(TimeSpan.FromSeconds(45));
        await traceParser.DisposeAsync();
        Catalog.Dispose();
    }
}

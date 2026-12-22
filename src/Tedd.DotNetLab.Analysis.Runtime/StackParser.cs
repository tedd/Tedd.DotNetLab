using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Tedd.DotNetLab.Contracts;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace Tedd.DotNetLab.Analysis.Runtime;

public record StackParserPolicy(int MaximumEvents=250000,int MaximumSamples=100000,int MaximumDepth=256,int MaximumMethods=10000,
    long MaximumRawBytes=134217728,long MaximumTemporaryBytes=536870912,int MaximumDurationSeconds=300,
    double? StartMilliseconds=null,double? EndMilliseconds=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? ThreadIds=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ThreadNameFilter=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] MarkerWindowFilter? MarkerFilter=null,
    bool ResolveNativeSymbols=true)
{
    public void Validate()
    {
        if(MaximumEvents is <1 or >1000000||MaximumSamples is <1 or >1000000||MaximumDepth is <1 or >1024||MaximumMethods is <1 or >100000||
            MaximumRawBytes is <1 or >536870912||MaximumTemporaryBytes is <1048576 or >2147483648||MaximumDurationSeconds is <1 or >600||
            StartMilliseconds.HasValue!=EndMilliseconds.HasValue||StartMilliseconds is double start&&
            (!double.IsFinite(start)||start<0||!double.IsFinite(EndMilliseconds!.Value)||EndMilliseconds<=start))
            throw new LabException("invalid_plan","Invalid bounded stack-parser policy.");
        if(ThreadIds is { Count:>64 })
            throw new LabException("invalid_plan","At most 64 thread_ids may be filtered at once.");
        if(MarkerFilter is { } mf && (string.IsNullOrWhiteSpace(mf.ProviderName)||!double.IsFinite(mf.PaddingMilliseconds)||mf.PaddingMilliseconds is <0 or >5000))
            throw new LabException("invalid_plan","Invalid marker_filter in stack parser policy.");
    }
}
public record StackParserResult(string CaptureId,string TraceArtifactId,string ProfileHash,string ParserVersion,
    StackParserPolicy Policy,StackEvidence Evidence,EvidenceQuality Quality,long OtherProcessSamples,IReadOnlyDictionary<string,long> IndexedEventCounts,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] AllocationStackEvidence? AllocationEvidence=null,
    string SourceKind="cpu_samples",
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ThreadStackSummary>? Threads=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ThreadStackSlice>? ThreadSlices=null);

public static class StackParser
{
    public const string Version="traceevent-stack/1";
    private sealed class PerThreadBucket(int threadId, string? threadName, bool isAllocation)
    {
        public int ThreadId { get; } = threadId;
        public string? ThreadName { get; set; } = threadName;
        public StackAccumulator Stacks { get; } = new(maximumMethods: 2000, maximumDepth: 256, maximumEdges: 5000);
        public AllocationStackAccumulator? Allocations { get; } = isAllocation ? new(maximumTypes: 500, maximumStacksPerType: 32, maximumFramesPerStack: 16, topStacksPerType: 5) : null;
        public long ActiveSamples;
        public long AllocBytes;
        public long AllocTicks;
    }

    public static StackParserResult Analyze(string raw,string scratch,Capture capture,Artifact artifact,StackParserPolicy policy,CancellationToken cancellation)
    {
        policy.Validate(); Directory.CreateDirectory(scratch);
        bool isAllocation=!capture.Profile.DataClasses.Contains("samples")&&capture.Profile.DataClasses.Contains("allocation_samples");
        var accumulator=new StackAccumulator(policy.MaximumMethods,policy.MaximumDepth);
        var allocationAccumulator=isAllocation?new AllocationStackAccumulator():null;
        var warnings=new HashSet<string>(); long other=0;
        var indexedCounts=new Dictionary<string,long>(); string etlx=Path.Combine(scratch,"trace.etlx");
        var options=new TraceLogOptions { MaxEventCount=policy.MaximumEvents,ShouldResolveSymbols=_=>false,LocalSymbolsOnly=true,
            AlwaysResolveSymbols=false,ConversionLogName=Path.Combine(scratch,"conversion.log"),ContinueOnError=false,
            OnLostEvents=(truncated,lost,total)=> { if(truncated) warnings.Add("stack_conversion_event_cap"); if(lost>0) warnings.Add("stack_conversion_reported_loss"); } };
        using var conversionLog=options.ConversionLog;
        void CheckTemporary()
        {
            cancellation.ThrowIfCancellationRequested();
            if(Directory.EnumerateFiles(scratch).Sum(file=>new FileInfo(file).Length)>policy.MaximumTemporaryBytes)
                throw new LabException("resource_limit","Stack conversion exceeds its temporary byte budget.");
        }
        using(var source=new EventPipeEventSource(raw))
        {
            int processed=0; source.AllEvents+=_=> { if(++processed%1024==0) CheckTemporary(); else cancellation.ThrowIfCancellationRequested(); };
            TraceLog.CreateFromEventTraceLogFile(source,etlx,options);
        }
        CheckTemporary(); using var log=new TraceLog(etlx);

        // Build thread ID -> name lookup from ETLX thread table.
        var threadNames = new Dictionary<int, string>();
        foreach (var thread in log.Threads)
        {
            if (thread.Process?.ProcessID == capture.Target.ProcessId && !string.IsNullOrWhiteSpace(thread.ThreadInfo))
                threadNames[thread.ThreadID] = thread.ThreadInfo;
        }

        // Optional custom marker window extraction.
        List<(double Start, double End)>? markerWindows = null;
        if (policy.MarkerFilter is { } mf)
        {
            markerWindows = new List<(double, double)>();
            foreach (var ev in log.Events)
            {
                if (ev.ProcessID != capture.Target.ProcessId) continue;
                if (!ev.ProviderName.Equals(mf.ProviderName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(mf.EventName) && !ev.EventName.Contains(mf.EventName, StringComparison.OrdinalIgnoreCase)) continue;
                double? dur = TryReadMarkerDurationMs(ev);
                if (mf.MinimumDurationMilliseconds.HasValue && (dur is null || dur.Value < mf.MinimumDurationMilliseconds.Value))
                    continue;
                double start = Math.Max(0, ev.TimeStampRelativeMSec - mf.PaddingMilliseconds);
                double end = ev.TimeStampRelativeMSec + (dur ?? 0) + mf.PaddingMilliseconds;
                markerWindows.Add((start, end));
            }
            if (markerWindows.Count == 0) warnings.Add("no_matching_marker_windows");
        }

        HashSet<int>? allowedThreadIds = policy.ThreadIds is { Count: > 0 } ? new HashSet<int>(policy.ThreadIds) : null;
        var nativeResolver = policy.ResolveNativeSymbols ? new NativeSymbolResolver() : null;
        var perThread = new Dictionary<int, PerThreadBucket>();
        var frameCache=new Dictionary<CodeAddressIndex,SampleFrame>();
        var frames=new List<SampleFrame>(Math.Min(policy.MaximumDepth,64));
        var eventKeyCache=new Dictionary<(string Provider,string Event),string>();

        foreach(var data in log.Events)
        {
            cancellation.ThrowIfCancellationRequested();
            var rawKey=(data.ProviderName,data.EventName);
            ref string? cachedKey=ref CollectionsMarshal.GetValueRefOrAddDefault(eventKeyCache,rawKey,out bool keyExists);
            if(!keyExists) cachedKey=data.ProviderName+"/"+data.EventName;
            string eventKey=cachedKey!;
            ref long countRef=ref CollectionsMarshal.GetValueRefOrNullRef(indexedCounts,eventKey);
            if(!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref countRef)) countRef++;
            else if(indexedCounts.Count<64) indexedCounts.Add(eventKey,1);
            if(isAllocation)
            {
                if(data.ProviderName!="Microsoft-Windows-DotNETRuntime"||data.EventName!="GC/AllocationTick") continue;
            }
            else
            {
                if(data.ProviderName!="Microsoft-DotNETCore-SampleProfiler"||data.EventName is not ("ThreadSample" or "Thread/Sample")) continue;
            }
            if(data.ProcessID!=capture.Target.ProcessId) { other++; continue; }
            if(policy.StartMilliseconds.HasValue&&(data.TimeStampRelativeMSec<policy.StartMilliseconds||data.TimeStampRelativeMSec>=policy.EndMilliseconds)) continue;

            int tid = data.ThreadID;
            threadNames.TryGetValue(tid, out string? tName);
            if (string.IsNullOrEmpty(tName))
            {
                var trThread = data.Thread();
                if (!string.IsNullOrWhiteSpace(trThread?.ThreadInfo)) { tName = trThread.ThreadInfo; threadNames[tid] = tName; }
            }

            if (allowedThreadIds is not null && !allowedThreadIds.Contains(tid)) continue;
            if (!string.IsNullOrWhiteSpace(policy.ThreadNameFilter))
            {
                bool matchesThread = (!string.IsNullOrEmpty(tName) && tName.Contains(policy.ThreadNameFilter, StringComparison.OrdinalIgnoreCase)) ||
                                     tid.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(policy.ThreadNameFilter, StringComparison.OrdinalIgnoreCase);
                if (!matchesThread) continue;
            }
            if (markerWindows is not null && !IsInsideAnyWindow(markerWindows, data.TimeStampRelativeMSec)) continue;

            if(accumulator.ObservedSamples>=policy.MaximumSamples) { warnings.Add("stack_sample_cap"); break; }
            var current=data.CallStack(); frames.Clear(); int depth=0;
            for(;current is not null&&depth++<policy.MaximumDepth;current=current.Caller)
            {
                var code=current.CodeAddress;
                ref SampleFrame? cachedFrame=ref CollectionsMarshal.GetValueRefOrAddDefault(frameCache,code.CodeAddressIndex,out bool frameExists)!;
                if(!frameExists)
                {
                    var method=code.Method;
                    bool named=method is not null&&method.MethodToken!=0&&!string.IsNullOrWhiteSpace(method.FullMethodName);
                    string? module=code.ModuleFile?.Name;
                    string? resolvedName = named ? method!.FullMethodName : null;
                    string resolution = named ? "managed_rundown" : "unresolved";
                    if (!named && nativeResolver is not null)
                    {
                        var modFile = code.ModuleFile;
                        (resolvedName, resolution) = nativeResolver.Resolve(modFile?.FilePath, modFile?.Name, modFile?.ImageBase ?? 0UL, code.Address);
                    }
                    string id="sampled-method-"+Wire.Hash(new { artifact.Hash,process=capture.Target.ProcessId,
                        module_index=code.ModuleFile is null?-1:(int)code.ModuleFile.ModuleFileIndex,
                        token=named?method!.MethodToken:0,name=resolvedName,resolution,address=named?0UL:code.Address });
                    cachedFrame=new(id,resolvedName,module,resolution,code.Address,named?method!.MethodToken:null);
                }
                frames.Add(cachedFrame!);
            }
            accumulator.Add(frames,current is not null);
            long allocAmount = 0;
            string allocType = "unresolved";
            if(allocationAccumulator is not null)
            {
                allocAmount=ReadAllocationBytes(data);
                allocType=ReadAllocationTypeName(data);
                allocationAccumulator.Add(allocType,allocAmount,frames);
            }

            // Track per-thread stats (bounded to 128 distinct threads to avoid unbounded memory on thread-pool storms).
            if (!perThread.TryGetValue(tid, out var bucket) && perThread.Count < 128)
            {
                bucket = new PerThreadBucket(tid, tName, isAllocation);
                perThread[tid] = bucket;
            }
            if (bucket is not null)
            {
                if (bucket.ThreadName is null && tName is not null) bucket.ThreadName = tName;
                try { bucket.Stacks.Add(frames, current is not null); } catch (LabException) { }
                if (frames.Count > 0 && !StackFrameClassifier.IsIdleFrame(frames[0])) bucket.ActiveSamples++;
                if (bucket.Allocations is not null)
                {
                    bucket.AllocBytes += Math.Max(0, allocAmount);
                    bucket.AllocTicks++;
                    bucket.Allocations.Add(allocType, allocAmount, frames);
                }
            }
        }
        var evidence=accumulator.Snapshot(); foreach(string warning in evidence.Warnings) warnings.Add(warning);
        var allocationEvidence=allocationAccumulator?.Snapshot();
        if(allocationEvidence is not null) foreach(string warning in allocationEvidence.Warnings) warnings.Add(warning);
        if(evidence.ObservedSamples==0) warnings.Add("no_observed_stack_samples");
        if(capture.State!=CaptureState.Sealed) warnings.Add("capture_incomplete");
        if(other>0) warnings.Add("other_process_samples_excluded");
        if(capture.Quality?.LossStatus is null or "unknown") warnings.Add("stack_loss_status_unknown");

        // Build per-thread summaries & compact slices for fast query-time thread filtering!
        ThreadStackSummary[]? threadSummaries = null;
        ThreadStackSlice[]? threadSlices = null;
        if (perThread.Count > 0)
        {
            var orderedBuckets = perThread.Values
                .OrderByDescending(b => isAllocation ? b.AllocBytes : b.Stacks.ObservedSamples)
                .ThenByDescending(b => b.Stacks.ObservedSamples)
                .ThenBy(b => b.ThreadId)
                .ToArray();

            threadSummaries = orderedBuckets.Take(64).Select(b =>
            {
                var snap = b.Stacks.Snapshot();
                var topMethods = snap.Methods
                    .OrderByDescending(m => m.SelfCount).ThenByDescending(m => m.InclusiveCount)
                    .Take(8)
                    .Select(m => new ThreadTopMethod(m.Frame.Id, m.Frame.Name ?? $"unresolved!0x{m.Frame.Address:x}", m.SelfCount, m.InclusiveCount))
                    .ToArray();
                ThreadTopAllocation[]? topAllocs = null;
                if (b.Allocations is not null)
                {
                    var allocSnap = b.Allocations.Snapshot();
                    topAllocs = allocSnap.Types.Take(8).Select(t => new ThreadTopAllocation(t.TypeName, t.SampledBytes, t.TickCount)).ToArray();
                }
                double share = evidence.ObservedSamples > 0 ? (double)snap.ObservedSamples / evidence.ObservedSamples : 0;
                return new ThreadStackSummary(b.ThreadId, b.ThreadName, snap.ObservedSamples, Math.Round(share, 4),
                    b.ActiveSamples, b.AllocBytes, b.AllocTicks, topMethods, topAllocs);
            }).ToArray();

            threadSlices = orderedBuckets.Take(16).Select(b =>
            {
                var snap = b.Stacks.Snapshot();
                var methods = snap.Methods.Take(150).ToArray();
                var keptIds = new HashSet<string>(methods.Select(m => m.Frame.Id), StringComparer.Ordinal);
                var edges = snap.Edges?.Where(e => keptIds.Contains(e.CallerId) && keptIds.Contains(e.CalleeId)).Take(300).ToArray();
                return new ThreadStackSlice(b.ThreadId, b.ThreadName, snap.ObservedSamples, methods, edges, b.Allocations?.Snapshot());
            }).ToArray();
        }

        var quality=new EvidenceQuality(warnings.Count>0?"partial":"sampled_capture",capture.Quality?.LossStatus??"unknown",Version,warnings.Order().ToArray(),evidence.SymbolCoverage);
        return new(capture.Id,artifact.Id,capture.Profile.Hash,Version,policy,evidence,quality,other,indexedCounts,
            AllocationEvidence:allocationEvidence,SourceKind:isAllocation?"allocation_samples":"cpu_samples",
            Threads:threadSummaries,ThreadSlices:threadSlices);
    }

    private static bool IsInsideAnyWindow(List<(double Start, double End)> windows, double timeMs)
    {
        for (int i = 0; i < windows.Count; i++)
            if (timeMs >= windows[i].Start && timeMs <= windows[i].End) return true;
        return false;
    }

    internal static double? TryReadMarkerDurationMs(TraceEvent ev)
    {
        foreach (string field in new[] { "DurationMs", "FrameMs", "ElapsedMs", "duration_ms", "frame_ms", "elapsed_ms", "DurationMilliseconds" })
        {
            try
            {
                if (ev.PayloadByName(field) is { } val)
                {
                    double d = Convert.ToDouble(val, System.Globalization.CultureInfo.InvariantCulture);
                    if (double.IsFinite(d) && d >= 0) return d;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
        return null;
    }

    private static long ReadAllocationBytes(TraceEvent data)
    {
        try
        {
            if(data.PayloadByName("AllocationAmount64") is { } a64) return Convert.ToInt64(a64);
            if(data.PayloadByName("AllocationAmount") is { } a32) return Convert.ToInt64(a32);
        }
        catch(Exception e) when(e is not OutOfMemoryException) { }
        return 0;
    }

    private static string ReadAllocationTypeName(TraceEvent data)
    {
        try
        {
            if(data.PayloadByName("TypeName") is string name && !string.IsNullOrWhiteSpace(name)) return name;
        }
        catch(Exception e) when(e is not OutOfMemoryException) { }
        return "unresolved";
    }
}

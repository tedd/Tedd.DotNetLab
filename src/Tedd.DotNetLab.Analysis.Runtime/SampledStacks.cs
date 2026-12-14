using System.Text.Json.Serialization;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Analysis.Runtime;

public record SampleFrame(string Id,string? Name,string? Module,string Resolution,ulong Address,int? MethodToken=null);
public record SampledMethod(SampleFrame Frame,long SelfCount,long InclusiveCount,double SelfShare,double InclusiveShare);
public record SampledCallEdge(string CallerId,string CalleeId,long Count);
public record StackEvidence(long ObservedSamples,long MissingStacks,long TruncatedStacks,long FrameOccurrences,long ResolvedFrameOccurrences,
    double? SymbolCoverage,IReadOnlyList<SampledMethod> Methods,IReadOnlyList<string> Warnings,
    string Convention="leaf_self_and_once_per_sample_inclusive_presence/v1",
    string Meaning="Observed sample counts/shares; not invocation counts, per-call latency, or measured on-CPU duration. Inclusive shares can sum above one.",
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SampledCallEdge>? Edges=null);

public record AllocationCallStack(IReadOnlyList<string> Frames,long SampledBytes,long TickCount);
public record AllocationTypeStackSummary(string TypeName,long SampledBytes,long TickCount,double ByteShare,IReadOnlyList<AllocationCallStack> TopCallStacks);
public record AllocationStackEvidence(long TotalSampledBytes,long TotalTicks,IReadOnlyList<AllocationTypeStackSummary> Types,IReadOnlyList<string> Warnings,
    string Semantics="sampled_trigger_type_not_exact_ledger");

public static class StackFrameClassifier
{
    private static readonly string[] IdleNameFragments =
    [
        "WaitForSignal",
        "IOCompletionPoller",
        "WaitOneNoCheck",
        "Monitor.Wait",
        "Monitor.ObjWait",
        "ManualResetEventSlim.Wait",
        "SemaphoreSlim.Wait",
        "LowLevelLifoSemaphore.Wait",
        "PortableThreadPool+WorkerThread.WorkerThreadStart",
        "PortableThreadPool.WorkerThread",
        "WaitHandle.WaitOne",
        "WaitHandle.WaitAny",
        "WaitHandle.WaitAll",
        "WaitHandle.InternalWaitOne",
        "EventWaitHandle.WaitOne",
        "Thread.Sleep",
        "Thread.Join",
        "Task.SpinThenBlockingWait",
        "Task.InternalWaitCore",
        "NtWaitForSingleObject",
        "NtWaitForMultipleObjects",
        "NtRemoveIoCompletion",
        "GetQueuedCompletionStatus",
        "Socket.Receive",
        "SafeWaitHandle"
    ];

    private static readonly string[] FrameworkPrefixes =
    [
        "System.",
        "Microsoft.",
        "Internal.",
        "Interop+",
        "Tedd.DotNetLab.Harness."
    ];

    private static readonly HashSet<string> FrameworkModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Private.CoreLib",
        "System.Runtime",
        "coreclr",
        "clrjit",
        "ntdll",
        "kernel32",
        "kernelbase",
        "ucrtbase"
    };

    public static bool IsIdleFrame(SampleFrame frame)
    {
        if (string.IsNullOrEmpty(frame.Name)) return false;
        foreach (string fragment in IdleNameFragments)
        {
            if (frame.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsFrameworkFrame(SampleFrame frame)
    {
        if (!string.IsNullOrEmpty(frame.Name))
        {
            foreach (string prefix in FrameworkPrefixes)
            {
                if (frame.Name.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }
        if (!string.IsNullOrEmpty(frame.Module))
        {
            string moduleName = Path.GetFileNameWithoutExtension(frame.Module);
            if (FrameworkModules.Contains(moduleName) ||
                moduleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                moduleName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool MatchesAnyPattern(SampleFrame frame, IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0) return false;
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if ((!string.IsNullOrEmpty(frame.Name) && frame.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(frame.Module) && frame.Module.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}

public sealed class StackAccumulator(int maximumMethods=10000,int maximumDepth=256,int maximumEdges=50000)
{
    private sealed class Counts(SampleFrame frame)
    {
        public SampleFrame Frame { get; }=frame;
        public long Self,Inclusive;
    }
    private readonly Dictionary<string,Counts> methods=new(StringComparer.Ordinal);
    private readonly Dictionary<(string CallerId,string CalleeId),long> edges=new();
    private readonly HashSet<string> warnings=new();
    private long samples,missing,truncated,frames,resolved;
    public long ObservedSamples=>samples;
    public void Add(IReadOnlyList<SampleFrame> stack,bool truncatedInput=false)
    {
        if(maximumMethods is <1 or >100000||maximumDepth is <1 or >1024||maximumEdges is <1 or >500000)
            throw new LabException("resource_limit","Invalid stack attribution limits.");
        samples++;
        if(stack.Count==0) { missing++; warnings.Add("sample_without_retained_stack"); return; }
        if(truncatedInput||stack.Count>maximumDepth) { truncated++; warnings.Add("stack_depth_cap"); }
        var seen=new HashSet<string>(StringComparer.Ordinal);
        int limit=Math.Min(stack.Count,maximumDepth);
        for(int i=0;i<limit;i++)
        {
            var frame=stack[i];
            if(string.IsNullOrEmpty(frame.Id)||frame.Resolution is not ("managed_rundown" or "unresolved"))
                throw new LabException("invalid_stack","Frame identity or resolution convention is invalid.");
            if(frame.Resolution=="managed_rundown"&&string.IsNullOrWhiteSpace(frame.Name))
                throw new LabException("invalid_stack","Resolved frames require retained metadata names.");
            if(frame.Resolution=="unresolved"&&frame.Name is not null)
                throw new LabException("invalid_stack","Unresolved frames cannot contain a guessed symbol name.");
            frames++; if(frame.Resolution=="managed_rundown") resolved++; else warnings.Add("unresolved_stack_frames");
            if(!methods.TryGetValue(frame.Id,out var count))
            {
                if(methods.Count==maximumMethods) throw new LabException("resource_limit","Sampled method cardinality exceeds policy.");
                count=new(frame); methods.Add(frame.Id,count);
            }
            else if(count.Frame.Name!=frame.Name||count.Frame.Module!=frame.Module||count.Frame.Resolution!=frame.Resolution||count.Frame.MethodToken!=frame.MethodToken)
                throw new LabException("invalid_stack","One frame identity has conflicting symbol metadata.");
            if(i==0) count.Self++;
            if(seen.Add(frame.Id)) count.Inclusive++;
        }
        if(limit>1)
        {
            var seenEdges=new HashSet<(string,string)>();
            for(int i=0;i<limit-1;i++)
            {
                var key=(stack[i+1].Id,stack[i].Id);
                if(!seenEdges.Add(key)) continue;
                if(edges.TryGetValue(key,out long existing)) edges[key]=existing+1;
                else if(edges.Count<maximumEdges) edges[key]=1;
                else warnings.Add("stack_edge_cap");
            }
        }
    }
    public StackEvidence Snapshot()
    {
        var edgeList=edges.Count>0
            ?edges.Select(kv=>new SampledCallEdge(kv.Key.CallerId,kv.Key.CalleeId,kv.Value))
                .OrderByDescending(e=>e.Count).ThenBy(e=>e.CallerId,StringComparer.Ordinal).ThenBy(e=>e.CalleeId,StringComparer.Ordinal).ToArray()
            :null;
        return new(samples,missing,truncated,frames,resolved,frames>0?(double)resolved/frames:null,
            methods.Values.Select(m=>new SampledMethod(m.Frame,m.Self,m.Inclusive,samples>0?(double)m.Self/samples:0,samples>0?(double)m.Inclusive/samples:0))
                .OrderByDescending(m=>m.InclusiveCount).ThenByDescending(m=>m.SelfCount).ThenBy(m=>m.Frame.Id,StringComparer.Ordinal).ToArray(),
            warnings.Order().ToArray(),
            Edges:edgeList);
    }
}

public sealed class AllocationStackAccumulator(int maximumTypes=2000,int maximumStacksPerType=128,int maximumFramesPerStack=16,int topStacksPerType=10)
{
    private sealed class StackEntry(string[] frames)
    {
        public string[] Frames { get; }=frames;
        public long Bytes;
        public long Ticks;
    }
    private sealed class TypeEntry(string typeName)
    {
        public string TypeName { get; }=typeName;
        public long Bytes;
        public long Ticks;
        public Dictionary<string,StackEntry> Stacks { get; }=new(StringComparer.Ordinal);
    }
    private readonly Dictionary<string,TypeEntry> types=new(StringComparer.Ordinal);
    private readonly HashSet<string> warnings=new();
    private long totalBytes,totalTicks;

    public void Add(string typeName,long amountBytes,IReadOnlyList<SampleFrame> stack)
    {
        string normalizedType=string.IsNullOrWhiteSpace(typeName)?"unresolved":typeName;
        long bytes=Math.Max(0,amountBytes);
        totalBytes+=bytes;
        totalTicks++;
        if(!types.TryGetValue(normalizedType,out var entry))
        {
            if(types.Count>=maximumTypes) { warnings.Add("allocation_type_cardinality_cap"); return; }
            entry=new(normalizedType);
            types[normalizedType]=entry;
        }
        entry.Bytes+=bytes;
        entry.Ticks++;
        if(stack.Count==0) return;
        int take=Math.Min(stack.Count,maximumFramesPerStack);
        var frameNames=new string[take];
        for(int i=0;i<take;i++)
            frameNames[i]=stack[i].Name??$"unresolved!0x{stack[i].Address:x}";
        string key=string.Join("\n",frameNames);
        if(entry.Stacks.TryGetValue(key,out var stackEntry))
        {
            stackEntry.Bytes+=bytes;
            stackEntry.Ticks++;
        }
        else if(entry.Stacks.Count<maximumStacksPerType)
        {
            entry.Stacks[key]=new(frameNames) { Bytes=bytes,Ticks=1 };
        }
        else
        {
            warnings.Add("allocation_stack_cardinality_cap");
        }
    }

    public AllocationStackEvidence Snapshot()
    {
        var summaries=types.Values
            .OrderByDescending(t=>t.Bytes).ThenByDescending(t=>t.Ticks).ThenBy(t=>t.TypeName,StringComparer.Ordinal)
            .Select(t=>new AllocationTypeStackSummary(
                t.TypeName,
                t.Bytes,
                t.Ticks,
                totalBytes>0?(double)t.Bytes/totalBytes:0,
                t.Stacks.Values
                    .OrderByDescending(s=>s.Bytes).ThenByDescending(s=>s.Ticks)
                    .Take(topStacksPerType)
                    .Select(s=>new AllocationCallStack(s.Frames,s.Bytes,s.Ticks))
                    .ToArray()))
            .ToArray();
        return new(totalBytes,totalTicks,summaries,warnings.Order().ToArray());
    }
}

using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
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

public record ThreadTopMethod(string FrameId,string Name,long SelfCount,long InclusiveCount);
public record ThreadTopAllocation(string TypeName,long SampledBytes,long TickCount);
public record ThreadStackSummary(int ThreadId,string? ThreadName,long SampleCount,double SampleShare,long ActiveSampleCount,
    long AllocationSampledBytes,long AllocationTicks,IReadOnlyList<ThreadTopMethod> TopMethods,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ThreadTopAllocation>? TopAllocations=null);
public record ThreadStackSlice(int ThreadId,string? ThreadName,long ObservedSamples,IReadOnlyList<SampledMethod> Methods,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SampledCallEdge>? Edges=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] AllocationStackEvidence? AllocationEvidence=null);
public record MarkerWindowFilter(string ProviderName,string? EventName=null,double? MinimumDurationMilliseconds=null,double PaddingMilliseconds=2.0);

public static class StackFrameClassifier
{
    private static readonly SearchValues<string> IdleNameSearch = SearchValues.Create(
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
    ], StringComparison.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> FrameworkModules = new[]
    {
        "System.Private.CoreLib",
        "System.Runtime",
        "coreclr",
        "clrjit",
        "ntdll",
        "kernel32",
        "kernelbase",
        "ucrtbase"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> FrameworkModulesLookup =
        FrameworkModules.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsIdleFrame(SampleFrame frame)
    {
        string? name = frame.Name;
        return !string.IsNullOrEmpty(name) && name.AsSpan().ContainsAny(IdleNameSearch);
    }

    public static bool IsFrameworkFrame(SampleFrame frame)
    {
        string? name = frame.Name;
        if (!string.IsNullOrEmpty(name))
        {
            switch (name[0])
            {
                case 'S':
                    if (name.StartsWith("System.", StringComparison.Ordinal)) return true;
                    break;
                case 'M':
                    if (name.StartsWith("Microsoft.", StringComparison.Ordinal)) return true;
                    break;
                case 'I':
                    if (name.StartsWith("Internal.", StringComparison.Ordinal) ||
                        name.StartsWith("Interop+", StringComparison.Ordinal))
                        return true;
                    break;
                case 'T':
                    if (name.StartsWith("Tedd.DotNetLab.Harness.", StringComparison.Ordinal)) return true;
                    break;
            }
        }
        string? module = frame.Module;
        if (!string.IsNullOrEmpty(module))
        {
            ReadOnlySpan<char> moduleName = Path.GetFileNameWithoutExtension(module.AsSpan());
            if (FrameworkModulesLookup.Contains(moduleName) ||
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
        for (int i = 0; i < patterns.Count; i++)
        {
            string pattern = patterns[i];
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
    private sealed class Counts(SampleFrame frame,int index)
    {
        public SampleFrame Frame { get; }=frame;
        public int Index { get; }=index;
        public long Self,Inclusive,LastSeenSample;
    }
    private readonly Dictionary<string,Counts> methods=new(StringComparer.Ordinal);
    private readonly List<Counts> methodList=new();
    private readonly Dictionary<ulong,long> edges=new();
    private readonly HashSet<ulong> seenEdges=new();
    private readonly HashSet<string> warnings=new();
    private int[]? sampleMethodIds;
    private long samples,missing,truncated,frames,resolved;
    public long ObservedSamples=>samples;
    public void Add(IReadOnlyList<SampleFrame> stack,bool truncatedInput=false)
    {
        if(maximumMethods is <1 or >100000||maximumDepth is <1 or >1024||maximumEdges is <1 or >500000)
            throw new LabException("resource_limit","Invalid stack attribution limits.");
        samples++;
        int stackCount=stack.Count;
        if(stackCount==0) { missing++; warnings.Add("sample_without_retained_stack"); return; }
        if(truncatedInput||stackCount>maximumDepth) { truncated++; warnings.Add("stack_depth_cap"); }
        int limit=Math.Min(stackCount,maximumDepth);
        int[] ids=sampleMethodIds??=new int[maximumDepth];
        for(int i=0;i<limit;i++)
        {
            var frame=stack[i];
            if(string.IsNullOrEmpty(frame.Id)||frame.Resolution is not ("managed_rundown" or "native_export" or "native_local_pdb" or "native_module_rva" or "unresolved"))
                throw new LabException("invalid_stack","Frame identity or resolution convention is invalid.");
            bool isResolved=frame.Resolution is "managed_rundown" or "native_export" or "native_local_pdb";
            if(isResolved&&string.IsNullOrWhiteSpace(frame.Name))
                throw new LabException("invalid_stack","Resolved frames require retained metadata names.");
            if(frame.Resolution=="unresolved"&&frame.Name is not null)
                throw new LabException("invalid_stack","Unresolved frames cannot contain a guessed symbol name.");
            frames++;
            if(isResolved) resolved++; else warnings.Add("unresolved_stack_frames");
            ref Counts? countRef=ref CollectionsMarshal.GetValueRefOrAddDefault(methods,frame.Id,out bool exists);
            Counts count;
            if(!exists)
            {
                if(methodList.Count==maximumMethods)
                {
                    methods.Remove(frame.Id);
                    throw new LabException("resource_limit","Sampled method cardinality exceeds policy.");
                }
                count=new(frame,methodList.Count);
                countRef=count;
                methodList.Add(count);
            }
            else
            {
                count=countRef!;
                var existingFrame=count.Frame;
                if(!ReferenceEquals(existingFrame,frame)&&
                    (existingFrame.Name!=frame.Name||existingFrame.Module!=frame.Module||existingFrame.Resolution!=frame.Resolution||existingFrame.MethodToken!=frame.MethodToken))
                    throw new LabException("invalid_stack","One frame identity has conflicting symbol metadata.");
            }
            ids[i]=count.Index;
            if(i==0) count.Self++;
            if(count.LastSeenSample!=samples)
            {
                count.LastSeenSample=samples;
                count.Inclusive++;
            }
        }
        if(limit>1)
        {
            seenEdges.Clear();
            for(int i=0;i<limit-1;i++)
            {
                ulong key=((ulong)(uint)ids[i+1]<<32)|(uint)ids[i];
                if(!seenEdges.Add(key)) continue;
                ref long edgeCount=ref CollectionsMarshal.GetValueRefOrAddDefault(edges,key,out bool edgeExists);
                if(edgeExists)
                {
                    edgeCount++;
                }
                else if(edges.Count<=maximumEdges)
                {
                    edgeCount=1;
                }
                else
                {
                    edges.Remove(key);
                    warnings.Add("stack_edge_cap");
                }
            }
        }
    }
    public StackEvidence Snapshot()
    {
        SampledCallEdge[]? edgeList=null;
        if(edges.Count>0)
        {
            edgeList=new SampledCallEdge[edges.Count];
            int idx=0;
            foreach(var kv in edges)
                edgeList[idx++]=new SampledCallEdge(methodList[(int)(kv.Key>>32)].Frame.Id,methodList[(int)(uint)kv.Key].Frame.Id,kv.Value);
            Array.Sort(edgeList,static (a,b)=>
            {
                int cmp=b.Count.CompareTo(a.Count);
                if(cmp!=0) return cmp;
                cmp=string.CompareOrdinal(a.CallerId,b.CallerId);
                return cmp!=0?cmp:string.CompareOrdinal(a.CalleeId,b.CalleeId);
            });
        }
        var sampledMethods=new SampledMethod[methodList.Count];
        double invSamples=samples>0?1.0/samples:0;
        for(int i=0;i<methodList.Count;i++)
        {
            var m=methodList[i];
            sampledMethods[i]=new SampledMethod(m.Frame,m.Self,m.Inclusive,samples>0?(double)m.Self/samples:0,samples>0?(double)m.Inclusive/samples:0);
        }
        _ = invSamples;
        Array.Sort(sampledMethods,static (a,b)=>
        {
            int cmp=b.InclusiveCount.CompareTo(a.InclusiveCount);
            if(cmp!=0) return cmp;
            cmp=b.SelfCount.CompareTo(a.SelfCount);
            return cmp!=0?cmp:string.CompareOrdinal(a.Frame.Id,b.Frame.Id);
        });
        string[] sortedWarnings;
        if(warnings.Count==0) sortedWarnings=[];
        else
        {
            sortedWarnings=new string[warnings.Count];
            warnings.CopyTo(sortedWarnings);
            Array.Sort(sortedWarnings,StringComparer.Ordinal);
        }
        return new(samples,missing,truncated,frames,resolved,frames>0?(double)resolved/frames:null,
            sampledMethods,sortedWarnings,Edges:edgeList);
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
    private char[] keyBuffer=new char[512];
    private long totalBytes,totalTicks;

    public void Add(string typeName,long amountBytes,IReadOnlyList<SampleFrame> stack)
    {
        string normalizedType=string.IsNullOrWhiteSpace(typeName)?"unresolved":typeName;
        long bytes=Math.Max(0,amountBytes);
        totalBytes+=bytes;
        totalTicks++;
        ref TypeEntry? entryRef=ref CollectionsMarshal.GetValueRefOrAddDefault(types,normalizedType,out bool typeExists);
        TypeEntry entry;
        if(!typeExists)
        {
            if(types.Count>maximumTypes)
            {
                types.Remove(normalizedType);
                warnings.Add("allocation_type_cardinality_cap");
                return;
            }
            entry=new(normalizedType);
            entryRef=entry;
        }
        else
        {
            entry=entryRef!;
        }
        entry.Bytes+=bytes;
        entry.Ticks++;
        int stackCount=stack.Count;
        if(stackCount==0) return;
        int take=Math.Min(stackCount,maximumFramesPerStack);
        int keyLen=BuildStackKey(stack,take);
        ReadOnlySpan<char> keySpan=keyBuffer.AsSpan(0,keyLen);
        var lookup=entry.Stacks.GetAlternateLookup<ReadOnlySpan<char>>();
        if(lookup.TryGetValue(keySpan,out var stackEntry))
        {
            stackEntry.Bytes+=bytes;
            stackEntry.Ticks++;
        }
        else if(entry.Stacks.Count<maximumStacksPerType)
        {
            var frameNames=new string[take];
            for(int i=0;i<take;i++)
                frameNames[i]=stack[i].Name??$"unresolved!0x{stack[i].Address:x}";
            entry.Stacks[new string(keySpan)]=new(frameNames) { Bytes=bytes,Ticks=1 };
        }
        else
        {
            warnings.Add("allocation_stack_cardinality_cap");
        }
    }

    private int BuildStackKey(IReadOnlyList<SampleFrame> stack,int take)
    {
        int pos=0;
        for(int i=0;i<take;i++)
        {
            if(i>0)
            {
                EnsureKeyCapacity(pos+1);
                keyBuffer[pos++]='\n';
            }
            string? name=stack[i].Name;
            if(name is not null)
            {
                EnsureKeyCapacity(pos+name.Length);
                name.AsSpan().CopyTo(keyBuffer.AsSpan(pos));
                pos+=name.Length;
            }
            else
            {
                // "unresolved!0x" (13) + up to 16 hex chars = 29 chars max
                EnsureKeyCapacity(pos+29);
                "unresolved!0x".AsSpan().CopyTo(keyBuffer.AsSpan(pos));
                pos+=13;
                stack[i].Address.TryFormat(keyBuffer.AsSpan(pos),out int written,"x");
                pos+=written;
            }
        }
        return pos;
    }

    private void EnsureKeyCapacity(int required)
    {
        if(required<=keyBuffer.Length) return;
        int next=keyBuffer.Length*2;
        while(next<required) next*=2;
        Array.Resize(ref keyBuffer,next);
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

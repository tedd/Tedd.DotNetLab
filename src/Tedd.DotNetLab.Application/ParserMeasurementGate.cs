using System.Diagnostics;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record ParserMeasurementState(int ActiveMeasurements,bool ParserActive,int Queued,int UncertainMeasurements,bool Closed,int ActiveConcurrentMeasurements=0);
public sealed class ParserMeasurementGate(Func<TargetIdentity,bool>? targetGone=null,int maximumQueuedActivities=64,CoordinationLedger? ledger=null)
{
    public int MaximumQueuedActivities { get; }=maximumQueuedActivities is >=1 and <=1024?maximumQueuedActivities:throw new ArgumentOutOfRangeException(nameof(maximumQueuedActivities));
    internal CoordinationLedger Ledger { get; }=ledger??CoordinationLedger.Default;
    private readonly long processStartTicks=CoordinationLedger.TryCurrentProcessStartTicks();
    private readonly object sync=new(); private readonly LinkedList<Waiter> queue=new();
    private readonly Dictionary<Lease,TargetIdentity> uncertain=new();
    private int readers,concurrentMeasurements; private bool writer,closed;
    private CoordinationHolder? activeHolder;
    private readonly CancellationTokenSource closing=new();
    private sealed class Waiter(bool parser)
    {
        public bool Parser { get; }=parser; public LinkedListNode<Waiter>? Node;
        public TaskCompletionSource<Lease> Completion { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public sealed class Lease : IDisposable
    {
        private readonly ParserMeasurementGate owner; private readonly bool parser; private bool released,retained;
        internal MachineMutex? Machine;
        internal IDisposable? ConcurrentHandle;
        internal CoordinationHolder? OwnHolder;
        public bool Concurrent { get; }
        public string Mode => Concurrent ? "concurrent" : "exclusive";
        public string? OperationId { get; internal set; }
        public long QueueWaitMilliseconds { get; internal set; }
        public bool Contended { get; internal set; }
        public CoordinationHolder? WaitedForHolder { get; internal set; }
        public long AcquiredUtcTicks { get; internal set; }
        internal Lease(ParserMeasurementGate owner,bool parser,bool concurrent=false,string? operationId=null)
        {
            this.owner=owner; this.parser=parser; Concurrent=concurrent; OperationId=operationId;
        }
        public void RetainForUncertainTarget(TargetIdentity target)
        {
            lock(owner.sync)
            {
                if(parser||released) throw new InvalidOperationException("Only an active measurement lease can retain uncertain quiescence.");
                retained=true; owner.uncertain[this]=target;
            }
            _=Task.Run(async()=>
            {
                while(true)
                {
                    lock(owner.sync) { if(released) return; }
                    await Task.Delay(100); owner.ReapExitedTargets();
                }
            });
        }
        public void Dispose()
        {
            lock(owner.sync)
            {
                if(released||retained) return; Release(); owner.Pump();
            }
        }
        internal void Release()
        {
            if(released) return; released=true;
            if(OwnHolder is not null)
            {
                if(ReferenceEquals(owner.activeHolder,OwnHolder)) owner.activeHolder=null;
                owner.Ledger.ClearActiveHolder(OwnHolder.ProcessId,OwnHolder.ProcessStartUtcTicks,OwnHolder.OperationId);
            }
            ConcurrentHandle?.Dispose();
            Machine?.Dispose();
            if(Concurrent) owner.concurrentMeasurements--;
            else if(parser) owner.writer=false;
            else owner.readers--;
        }
    }
    public ParserMeasurementState State { get { lock(sync) return new(readers,writer,queue.Count,uncertain.Count,closed,concurrentMeasurements); } }
    public CoordinationHolder? ActiveHolder
    {
        get
        {
            lock(sync)
            {
                if(activeHolder is not null) return activeHolder;
            }
            return Ledger.ReadActiveHolder();
        }
    }
    public int ActiveConcurrentRuns => Math.Max(State.ActiveConcurrentMeasurements, Ledger.CountActiveConcurrent());
    public Task<Lease> EnterMeasurementAsync(CancellationToken cancellation=default)=>EnterAsync(false,null,null,BenchmarkLoadMode.Quiet,cancellation);
    public Task<Lease> EnterMeasurementAsync(string? operationId,string? operationKind,BenchmarkLoadMode expectedLoad,CancellationToken cancellation=default)=>
        EnterAsync(false,operationId,operationKind,expectedLoad,cancellation);
    public Task<Lease> EnterParserAsync(CancellationToken cancellation=default)=>EnterAsync(true,null,"parser",BenchmarkLoadMode.Quiet,cancellation);
    public Task<Lease> EnterConcurrentMeasurementAsync(string? operationId,string? operationKind,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        lock(sync)
        {
            if(closed) throw new LabException("controller_stopping","Activity scheduler is closed.");
            concurrentMeasurements++;
        }
        var lease=new Lease(this,parser:false,concurrent:true,operationId:operationId)
        {
            AcquiredUtcTicks=DateTimeOffset.UtcNow.UtcTicks,
            ConcurrentHandle=Ledger.RegisterConcurrent(operationId,operationKind)
        };
        return Task.FromResult(lease);
    }
    private async Task<Lease> EnterAsync(bool parser,string? operationId,string? operationKind,BenchmarkLoadMode expectedLoad,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var waitWatch=Stopwatch.StartNew();
        var waiter=new Waiter(parser);
        bool contended=false;
        CoordinationHolder? waitedFor=null;
        lock(sync)
        {
            if(closed) throw new LabException("controller_stopping","Activity scheduler is closed.");
            if(queue.Count>=MaximumQueuedActivities) throw new LabException("resource_limit","Parser/measurement activity queue is full.");
            if(writer||readers>0||queue.Count>0)
            {
                contended=true;
                waitedFor=activeHolder;
            }
            waiter.Node=queue.AddLast(waiter); Pump();
        }
        using var registration=cancellation.Register(()=>
        {
            lock(sync)
            {
                if(waiter.Node is null) return;
                queue.Remove(waiter.Node); waiter.Node=null; waiter.Completion.TrySetCanceled(cancellation); Pump();
            }
        });
        while(!waiter.Completion.Task.IsCompleted)
        {
            await Task.WhenAny(waiter.Completion.Task,Task.Delay(100,cancellation));
            ReapExitedTargets();
        }
        var lease=await waiter.Completion.Task;
        if(cancellation.IsCancellationRequested) { lease.Dispose(); cancellation.ThrowIfCancellationRequested(); }
        try
        {
            var externalBefore=Ledger.ReadActiveHolder();
            if(externalBefore is not null && (externalBefore.ProcessId!=Environment.ProcessId || externalBefore.OperationId!=operationId))
            {
                contended=true;
                waitedFor??=externalBefore;
            }
            long mutexWaitStart=Stopwatch.GetTimestamp();
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation,closing.Token);
            lease.Machine=await MachineMutex.AcquireAsync(MachineMutex.MeasurementName,linked.Token);
            double mutexWaitMs=Stopwatch.GetElapsedTime(mutexWaitStart).TotalMilliseconds;
            if(mutexWaitMs>=15) contended=true;
            waitWatch.Stop();
            lease.OperationId=operationId;
            lease.QueueWaitMilliseconds=contended?waitWatch.ElapsedMilliseconds:0;
            lease.Contended=contended;
            lease.WaitedForHolder=contended?waitedFor:null;
            var acquiredAt=DateTimeOffset.UtcNow;
            lease.AcquiredUtcTicks=acquiredAt.UtcTicks;
            var holder=new CoordinationHolder(Environment.ProcessId,processStartTicks,operationId,operationKind,expectedLoad,"exclusive",acquiredAt);
            lock(sync) { lease.OwnHolder=holder; activeHolder=holder; }
            Ledger.WriteActiveHolder(holder);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private void Pump()
    {
        if(closed||writer||readers>0) return;
        while(queue.First is { } node)
        {
            if(node.Value.Parser&&readers>0) return;
            queue.RemoveFirst(); node.Value.Node=null;
            if(node.Value.Parser) writer=true; else readers++;
            node.Value.Completion.SetResult(new Lease(this,node.Value.Parser));
            return;
        }
    }
    private void ReapExitedTargets()
    {
        KeyValuePair<Lease,TargetIdentity>[] snapshot; lock(sync) snapshot=uncertain.ToArray();
        foreach(var pair in snapshot)
        {
            if(!(targetGone??HasExited)(pair.Value)) continue;
            lock(sync) { if(uncertain.Remove(pair.Key)) { pair.Key.Release(); Pump(); } }
        }
    }
    private static bool HasExited(TargetIdentity target)
    {
        try { using var process=Process.GetProcessById(target.ProcessId); return process.HasExited||ProcessIdentity.StartTimeUtcTicks(process)!=target.StartTimeUtcTicks; }
        catch(ArgumentException) { return true; }
        catch(LabException error) { return error.Code=="target_gone"; }
        catch(Exception error) when(error is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
    public void AcknowledgeQuiescence(TargetIdentity target)
    {
        lock(sync)
        {
            foreach(var pair in uncertain.Where(pair=>pair.Value.Id==target.Id&&pair.Value.ProcessId==target.ProcessId&&pair.Value.StartTimeUtcTicks==target.StartTimeUtcTicks).ToArray())
            { uncertain.Remove(pair.Key); pair.Key.Release(); }
            Pump();
        }
    }
    public void Close()
    {
        lock(sync)
        {
            closed=true;
            closing.Cancel();
            while(queue.First is { } node)
            {
                queue.RemoveFirst(); node.Value.Node=null;
                node.Value.Completion.TrySetException(new LabException("controller_stopping","Activity scheduler is closed."));
            }
        }
    }
}

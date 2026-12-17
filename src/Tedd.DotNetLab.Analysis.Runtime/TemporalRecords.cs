using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Analysis.Runtime;

public record GcObservation(int RuntimeInstance,int Number,int Generation,string Reason,string Type,double Time,bool Start,string? RecordIdentity=null);
public record SuspensionObservation(int RuntimeInstance,double Time,bool Start,string Reason="unknown",string? RecordIdentity=null);
public record SuspensionInterval(int RuntimeInstance,double? StartMilliseconds,double? EndMilliseconds,string Reason,string Completeness)
{
    public bool IsGc=>Reason is "SuspendForGC" or "SuspendForGCPrep";
}
public record TemporalResult(IReadOnlyList<GcCycle> GcCycles,IReadOnlyList<SuspensionInterval> Suspensions,IReadOnlyList<string> Warnings);
public record RunWindow(string Id,string AnalysisId,string CaptureId,string RunId,string ExecutionId,string BlockId,
    Availability Availability,string BoundarySource,long StartTicks,long EndTicks,long Frequency,double? StartMilliseconds,
    double? EndMilliseconds,ClockMapping? ClockMapping,MetricResult GcSuspensionOverlap,int OverlappingGcCycles,
    IReadOnlyList<string> Warnings,string Algorithm="target-clock-window/v1",double ResidualToleranceMilliseconds=1,
    string Meaning="Half-open target-side execution interval; GC overlap is process-level correlation, not method attribution.",
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ClockFitFailure? ClockFitFailure=null);

public static class TemporalReconstruction
{
    public static TemporalResult Reconstruct(IReadOnlyList<GcObservation> gc,IReadOnlyList<SuspensionObservation> pauses)
    {
        if(gc.Count+pauses.Count>1000000)
            throw new LabException("invalid_interval","Temporal input must be bounded, finite, and nonnegative.");

        bool gcHasIdentity=false,gcSorted=true;
        double prevGcTime=-1; bool prevGcStart=true;
        for(int i=0;i<gc.Count;i++)
        {
            var v=gc[i];
            if(!double.IsFinite(v.Time)||v.Time<0)
                throw new LabException("invalid_interval","Temporal input must be bounded, finite, and nonnegative.");
            if(v.RecordIdentity is not null) gcHasIdentity=true;
            if(i>0&&(v.Time<prevGcTime||(v.Time==prevGcTime&&v.Start&&!prevGcStart))) gcSorted=false;
            prevGcTime=v.Time; prevGcStart=v.Start;
        }

        bool pauseHasIdentity=false,pauseSorted=true;
        double prevPauseTime=-1; bool prevPauseStart=true;
        for(int i=0;i<pauses.Count;i++)
        {
            var v=pauses[i];
            if(!double.IsFinite(v.Time)||v.Time<0)
                throw new LabException("invalid_interval","Temporal input must be bounded, finite, and nonnegative.");
            if(v.RecordIdentity is not null) pauseHasIdentity=true;
            if(i>0&&(v.Time<prevPauseTime||(v.Time==prevPauseTime&&v.Start&&!prevPauseStart))) pauseSorted=false;
            prevPauseTime=v.Time; prevPauseStart=v.Start;
        }

        var warnings=new HashSet<string>();

        IReadOnlyList<GcObservation> gcOrdered=gc;
        if(gcHasIdentity||!gcSorted)
        {
            var list=new List<GcObservation>(gc.Count);
            if(gcHasIdentity)
            {
                var seen=new Dictionary<string,GcObservation>();
                for(int i=0;i<gc.Count;i++)
                {
                    var row=gc[i];
                    string? key=row.RecordIdentity;
                    if(key is null) { list.Add(row); continue; }
                    if(seen.TryGetValue(key,out var previous))
                    {
                        if(previous==row) { warnings.Add("known_duplicate_record"); continue; }
                        warnings.Add("conflicting_record_identity");
                    }
                    else seen[key]=row;
                    list.Add(row);
                }
            }
            else
            {
                for(int i=0;i<gc.Count;i++) list.Add(gc[i]);
            }
            if(!gcSorted)
            {
                list.Sort(static (a,b)=>
                {
                    int cmp=a.Time.CompareTo(b.Time);
                    return cmp!=0?cmp:b.Start.CompareTo(a.Start);
                });
            }
            gcOrdered=list;
        }

        var cycles=new List<GcCycle>(gcOrdered.Count/2+1);
        var active=new Dictionary<(int,int),int>();
        for(int i=0;i<gcOrdered.Count;i++)
        {
            var value=gcOrdered[i];
            var key=(value.RuntimeInstance,value.Number);
            if(value.Start)
            {
                if(active.ContainsKey(key)) warnings.Add("duplicate_gc_start");
                active[key]=cycles.Count;
                cycles.Add(new(value.RuntimeInstance,value.Number,value.Generation,value.Reason,value.Type,value.Time,null));
            }
            else if(active.Remove(key,out int index)) cycles[index]=cycles[index] with { EndMilliseconds=value.Time };
            else warnings.Add("unmatched_gc_end");
        }
        if(active.Count>0) warnings.Add("unmatched_gc_start");

        IReadOnlyList<SuspensionObservation> pausesOrdered=pauses;
        if(pauseHasIdentity||!pauseSorted)
        {
            var list=new List<SuspensionObservation>(pauses.Count);
            if(pauseHasIdentity)
            {
                var seen=new Dictionary<string,SuspensionObservation>();
                for(int i=0;i<pauses.Count;i++)
                {
                    var row=pauses[i];
                    string? key=row.RecordIdentity;
                    if(key is null) { list.Add(row); continue; }
                    if(seen.TryGetValue(key,out var previous))
                    {
                        if(previous==row) { warnings.Add("known_duplicate_record"); continue; }
                        warnings.Add("conflicting_record_identity");
                    }
                    else seen[key]=row;
                    list.Add(row);
                }
            }
            else
            {
                for(int i=0;i<pauses.Count;i++) list.Add(pauses[i]);
            }
            if(!pauseSorted)
            {
                list.Sort(static (a,b)=>
                {
                    int cmp=a.Time.CompareTo(b.Time);
                    return cmp!=0?cmp:b.Start.CompareTo(a.Start);
                });
            }
            pausesOrdered=list;
        }

        var suspensions=new List<SuspensionInterval>(pausesOrdered.Count/2+1);
        var suspended=new Dictionary<int,SuspensionObservation>();
        for(int i=0;i<pausesOrdered.Count;i++)
        {
            var value=pausesOrdered[i];
            if(value.Start)
            {
                if(suspended.TryGetValue(value.RuntimeInstance,out var previous))
                {
                    suspensions.Add(new(previous.RuntimeInstance,previous.Time,null,previous.Reason,"overlapping_start_missing_end"));
                    warnings.Add("overlapping_runtime_suspension");
                }
                suspended[value.RuntimeInstance]=value;
            }
            else if(suspended.Remove(value.RuntimeInstance,out var start))
                suspensions.Add(new(value.RuntimeInstance,start.Time,value.Time,start.Reason,"complete"));
            else { suspensions.Add(new(value.RuntimeInstance,null,value.Time,"unknown","missing_start")); warnings.Add("unmatched_suspension_end"); }
        }
        foreach(var start in suspended.Values) { suspensions.Add(new(start.RuntimeInstance,start.Time,null,start.Reason,"missing_end")); warnings.Add("unmatched_suspension_start"); }

        bool suspSorted=true;
        for(int i=1;i<suspensions.Count;i++)
        {
            double? a=suspensions[i-1].StartMilliseconds??suspensions[i-1].EndMilliseconds;
            double? b=suspensions[i].StartMilliseconds??suspensions[i].EndMilliseconds;
            if(Nullable.Compare(a,b)>0) { suspSorted=false; break; }
        }
        if(!suspSorted)
        {
            suspensions.Sort(static (a,b)=>Nullable.Compare(a.StartMilliseconds??a.EndMilliseconds,b.StartMilliseconds??b.EndMilliseconds));
        }

        string[] sortedWarnings;
        if(warnings.Count==0) sortedWarnings=[];
        else
        {
            sortedWarnings=new string[warnings.Count];
            warnings.CopyTo(sortedWarnings);
            Array.Sort(sortedWarnings,StringComparer.Ordinal);
        }
        return new(cycles,suspensions,sortedWarnings);
    }
}

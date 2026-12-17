using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Analysis.Runtime;

public record CounterWindow(string Name,string? Source,string? Series,string? Kind,string Unit,Availability Status,double? Value,string Aggregation,
    double StartMilliseconds,double EndMilliseconds,double CoveredMilliseconds,int Observations,int ResetIntervals,
    IReadOnlyList<string> Warnings,Provenance? Provenance=null,string Version="counter-window/v1",string Scope="process_contextual",
    string Meaning="Aggregates retained observations over covered intervals; not exact attribution to a scenario or invocation.");

public static class CounterAnalyzer
{
    public static CounterWindow Analyze(IReadOnlyList<CounterPoint> input,string name,double start,double end,
        string? kind=null,string? source=null,string? series=null,EvidenceQuality? quality=null,TimeInterval? traceBounds=null,Provenance? provenance=null)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>256||!double.IsFinite(start)||!double.IsFinite(end)||start<0||end<=start)
            throw new LabException("invalid_interval","Counter query requires a name and finite positive trace interval.");
        var points=new List<CounterPoint>();
        bool sorted=true;
        double prevTime=double.NegativeInfinity;
        for(int i=0;i<input.Count;i++)
        {
            var p=input[i];
            if(p.Name!=name) continue;
            if(kind is not null&&p.Kind!=kind) continue;
            if(source is not null&&p.Source!=source) continue;
            if(series is not null&&p.Series!=series) continue;
            if(p.TimeMilliseconds<prevTime) sorted=false;
            prevTime=p.TimeMilliseconds;
            points.Add(p);
        }
        if(!sorted&&points.Count>1)
            points.Sort(static (a,b)=>a.TimeMilliseconds.CompareTo(b.TimeMilliseconds));

        var warnings=new HashSet<string>(); int resets=0; string aggregation="unavailable",unit="unknown"; double covered=0;
        CounterWindow Result(Availability status,double? value=null)
        {
            string[] w;
            if(warnings.Count==0) w=[];
            else { w=new string[warnings.Count]; warnings.CopyTo(w); Array.Sort(w,StringComparer.Ordinal); }
            return new(name,source,series,kind,unit,status,value,aggregation,start,end,covered,points.Count,resets,w,provenance);
        }
        if(points.Count==0) return Result(Availability.NotCollected);

        var first=points[0];
        source=first.Source; series=first.Series; kind=first.Kind; unit=first.Unit;
        string scope=first.Scope, observation=first.Observation;
        double maxInterval=0;
        bool invalidObs=false;
        for(int i=0;i<points.Count;i++)
        {
            var p=points[i];
            if(p.Source!=source||p.Series!=series||p.Kind!=kind||p.Unit!=unit||p.Scope!=scope||p.Observation!=observation)
            {
                warnings.Add("ambiguous_counter_series_or_semantics");
                return Result(Availability.Invalid);
            }
            if(!double.IsFinite(p.Value)||!double.IsFinite(p.TimeMilliseconds)||!double.IsFinite(p.IntervalSeconds)||p.IntervalSeconds<=0)
                invalidObs=true;
            if(i>0&&p.TimeMilliseconds==points[i-1].TimeMilliseconds)
                invalidObs=true;
            if(p.IntervalSeconds>maxInterval) maxInterval=p.IntervalSeconds;
        }
        if(invalidObs)
        { warnings.Add("invalid_or_duplicate_counter_observations"); return Result(Availability.Invalid); }
        if(kind is not ("gauge" or "cumulative_counter" or "interval_increment" or "rate")) return Result(Availability.NotSupported);
        double resolution=maxInterval*1000;
        if(end-start+1e-6<resolution) { warnings.Add("insufficient_temporal_resolution"); return Result(Availability.Partial); }
        if(traceBounds is not null&&(start<traceBounds.Start||end>traceBounds.End)) warnings.Add("outside_retained_trace_bounds");
        if(quality is not null&&(quality.Coverage=="partial"||quality.LossStatus!="none_reported")) warnings.Add("capture_quality_limits_counter_coverage");
        if(kind=="gauge"&&observation=="instantaneous")
        {
            aggregation="reported_gauge_sample_mean/v1"; warnings.Add("instantaneous_samples_do_not_establish_time_weighted_mean");
            double gaugeSum=0; int gaugeCount=0;
            for(int i=0;i<points.Count;i++)
            {
                var p=points[i];
                if(p.TimeMilliseconds>=start&&p.TimeMilliseconds<end) { gaugeSum+=p.Value; gaugeCount++; }
            }
            return Result(Availability.Partial,gaugeCount>0?gaugeSum/gaugeCount:null);
        }
        double sum=0;
        double[] iStarts=System.Buffers.ArrayPool<double>.Shared.Rent(points.Count);
        double[] iEnds=System.Buffers.ArrayPool<double>.Shared.Rent(points.Count);
        int intervalCount=0;
        try
        {
            if(kind=="cumulative_counter")
            {
                aggregation="observed_nonnegative_differences/v1";
                for(int i=0;i<points.Count;i++)
                    if(points[i].Value<0) { warnings.Add("negative_monotonic_total"); return Result(Availability.Invalid); }
                for(int i=1;i<points.Count;i++)
                {
                    var before=points[i-1]; var after=points[i];
                    if(before.TimeMilliseconds<start-1e-6||after.TimeMilliseconds>end+1e-6) continue;
                    if(after.Value<before.Value) { resets++; warnings.Add("counter_reset_interval_excluded"); continue; }
                    sum+=after.Value-before.Value;
                    iStarts[intervalCount]=before.TimeMilliseconds;
                    iEnds[intervalCount]=after.TimeMilliseconds;
                    intervalCount++;
                }
            }
            else
            {
                aggregation=kind switch { "gauge"=>"duration_weighted_reported_interval_means/v1","rate"=>"duration_weighted_interval_rates/v1",_=>"sum_complete_interval_increments/v1" };
                if(kind=="gauge"&&observation!="interval_mean"||kind=="rate"&&observation!="interval_rate_per_second")
                { warnings.Add("unsupported_observation_semantics"); return Result(Availability.NotSupported); }
                if(kind=="interval_increment")
                {
                    for(int i=0;i<points.Count;i++)
                        if(points[i].Value<0) { warnings.Add("negative_interval_increment"); return Result(Availability.Invalid); }
                }
                double lastRight=double.NegativeInfinity;
                for(int i=0;i<points.Count;i++)
                {
                    var point=points[i];
                    double left=point.TimeMilliseconds-point.IntervalSeconds*1000,right=point.TimeMilliseconds;
                    if(left<start-1e-6||right>end+1e-6) continue; // Never prorate a coarse observation into an unobserved subinterval.
                    if(intervalCount>0&&left<lastRight-1e-6) { warnings.Add("overlapping_counter_intervals"); return Result(Availability.Invalid); }
                    lastRight=right;
                    iStarts[intervalCount]=left;
                    iEnds[intervalCount]=right;
                    intervalCount++;
                    sum+=kind=="interval_increment"?point.Value:point.Value*point.IntervalSeconds;
                }
            }
            covered=Intervals.UnionOverlapSorted(iStarts.AsSpan(0,intervalCount),iEnds.AsSpan(0,intervalCount),start,end);
        }
        finally
        {
            System.Buffers.ArrayPool<double>.Shared.Return(iStarts);
            System.Buffers.ArrayPool<double>.Shared.Return(iEnds);
        }
        if(covered<=0) { warnings.Add("no_complete_observation_interval"); return Result(resets>0?Availability.Invalid:Availability.Partial); }
        if(covered<end-start-1e-6) warnings.Add("incomplete_counter_window_coverage");
        double aggregate=kind is "gauge" or "rate"?sum/(covered/1000):sum;
        if(!double.IsFinite(aggregate)) { warnings.Add("nonfinite_counter_aggregate"); return Result(Availability.Invalid); }
        return Result(warnings.Count==0?Availability.Available:Availability.Partial,aggregate);
    }
}

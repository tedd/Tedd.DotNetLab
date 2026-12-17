using System.Buffers;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Analysis.Runtime;

public record TimeInterval(double Start, double End, string Reason = "gc");
public record ClockPoint(long TargetTicks, double TraceMilliseconds);
public record ClockFitFailure(int PairCount,string Failure,double? ToleranceMilliseconds,
    double? EstimatedMillisecondsPerTick=null,double? MaximumResidualMilliseconds=null,ClockPoint? WorstObservedPair=null,
    string Algorithm="affine-clock-fit-diagnostics/v1");
public record ClockMapping(long AnchorTicks, double AnchorMilliseconds, double MillisecondsPerTick, double MaximumResidualMilliseconds)
{
    public double Map(long ticks) => AnchorMilliseconds + (ticks - AnchorTicks) * MillisecondsPerTick;
}
public static class Intervals
{
    public static double UnionOverlap(IEnumerable<TimeInterval> input, double start, double end)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || end < start)
            throw new LabException("invalid_interval", "Invalid half-open interval.");

        int initialCap = input is ICollection<TimeInterval> col ? Math.Max(col.Count, 16)
            : input is IReadOnlyCollection<TimeInterval> rcol ? Math.Max(rcol.Count, 16) : 64;
        double[] starts = ArrayPool<double>.Shared.Rent(initialCap);
        double[] ends = ArrayPool<double>.Shared.Rent(initialCap);
        try
        {
            int count = 0;
            bool sorted = true;
            double prevStart = double.NegativeInfinity;

            void Process(TimeInterval value)
            {
                double vs = value.Start, ve = value.End;
                if (!double.IsFinite(vs) || !double.IsFinite(ve) || ve < vs)
                    throw new LabException("invalid_interval", "Invalid retained interval.");
                double cs = vs > start ? vs : start;
                double ce = ve < end ? ve : end;
                if (ce <= cs) return;
                if (count == starts.Length)
                {
                    int next = starts.Length * 2;
                    double[] nextStarts = ArrayPool<double>.Shared.Rent(next);
                    double[] nextEnds = ArrayPool<double>.Shared.Rent(next);
                    starts.AsSpan(0, count).CopyTo(nextStarts);
                    ends.AsSpan(0, count).CopyTo(nextEnds);
                    ArrayPool<double>.Shared.Return(starts);
                    ArrayPool<double>.Shared.Return(ends);
                    starts = nextStarts;
                    ends = nextEnds;
                }
                if (cs < prevStart) sorted = false;
                prevStart = cs;
                starts[count] = cs;
                ends[count] = ce;
                count++;
            }

            if (input is IReadOnlyList<TimeInterval> list)
            {
                for (int i = 0; i < list.Count; i++) Process(list[i]);
            }
            else
            {
                foreach (var value in input) Process(value);
            }

            if (count == 0) return 0;
            if (!sorted && count > 1)
                starts.AsSpan(0, count).Sort(ends.AsSpan(0, count));

            double total = 0, left = starts[0], right = ends[0];
            for (int i = 1; i < count; i++)
            {
                double s = starts[i], e = ends[i];
                if (s <= right)
                {
                    if (e > right) right = e;
                }
                else
                {
                    total += right - left;
                    left = s;
                    right = e;
                }
            }
            return total + right - left;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(starts);
            ArrayPool<double>.Shared.Return(ends);
        }
    }
    internal static double UnionOverlapSorted(ReadOnlySpan<double> rawStarts, ReadOnlySpan<double> rawEnds, double start, double end)
    {
        double total = 0, left = 0, right = 0;
        bool first = true;
        for (int i = 0; i < rawStarts.Length; i++)
        {
            double cs = rawStarts[i] > start ? rawStarts[i] : start;
            double ce = rawEnds[i] < end ? rawEnds[i] : end;
            if (ce <= cs) continue;
            if (first) { left = cs; right = ce; first = false; }
            else if (cs <= right) { if (ce > right) right = ce; }
            else { total += right - left; left = cs; right = ce; }
        }
        return first ? 0 : total + right - left;
    }
    public static ClockMapping Fit(IReadOnlyList<ClockPoint> points, double toleranceMilliseconds)=>Fit(points,toleranceMilliseconds,out _);
    public static ClockMapping Fit(IReadOnlyList<ClockPoint> points,double toleranceMilliseconds,out ClockFitFailure? failure)
    {
        failure=null;
        int n=points.Count;
        if(!double.IsFinite(toleranceMilliseconds)||toleranceMilliseconds<=0)
        {
            failure=new(n,"invalid_tolerance",double.IsFinite(toleranceMilliseconds)?toleranceMilliseconds:null);
            throw new LabException("clock_mapping_invalid", "Clock tolerance must be finite and positive.");
        }
        if(n<2)
        {
            failure=new(n,"insufficient_pairs",toleranceMilliseconds);
            throw new LabException("clock_mapping_invalid", "At least two finite clock pairs are required.");
        }
        long anchor = points[0].TargetTicks;
        double traceAnchor = points[0].TraceMilliseconds;
        double sumX = 0, sumY = 0;
        for(int i=0;i<n;i++)
        {
            var p=points[i];
            if(p.TargetTicks<0||!double.IsFinite(p.TraceMilliseconds))
            {
                failure=new(n,"invalid_pair",toleranceMilliseconds);
                throw new LabException("clock_mapping_invalid", "At least two finite clock pairs are required.");
            }
            sumX += p.TargetTicks - anchor;
            sumY += p.TraceMilliseconds - traceAnchor;
        }
        double mx = sumX / n;
        double my = sumY / n;
        double sumxx = 0, sumxy = 0;
        for(int i=0;i<n;i++)
        {
            var p=points[i];
            double dx = (p.TargetTicks - anchor) - mx;
            double dy = (p.TraceMilliseconds - traceAnchor) - my;
            sumxx += dx * dx;
            sumxy += dx * dy;
        }
        if (sumxx <= 0)
        {
            failure=new(n,"no_tick_separation",toleranceMilliseconds);
            throw new LabException("clock_mapping_invalid", "Clock pairs have no target time separation.");
        }
        double slope = sumxy / sumxx;
        double intercept = traceAnchor + my - slope * mx;
        double residual=double.NegativeInfinity; ClockPoint? worst=null;
        for(int i=0;i<n;i++)
        {
            var point=points[i];
            double current=Math.Abs(point.TraceMilliseconds-intercept-(point.TargetTicks-anchor)*slope);
            if(!double.IsFinite(current)) { residual=double.NaN; worst=null; break; }
            if(current>residual) { residual=current; worst=point; }
        }
        if (!double.IsFinite(slope)||!double.IsFinite(intercept)||!double.IsFinite(residual)||slope <= 0 || residual > toleranceMilliseconds)
        {
            string reason=!double.IsFinite(slope)||!double.IsFinite(intercept)||!double.IsFinite(residual)?"nonfinite_fit":
                slope<=0?"nonpositive_slope":"excessive_residual";
            failure=new(n,reason,toleranceMilliseconds,double.IsFinite(slope)?slope:null,double.IsFinite(residual)?residual:null,worst);
            throw new LabException("clock_mapping_invalid", "Clock correlation residual or slope is invalid.");
        }
        return new(anchor, intercept, slope, residual);
    }
}

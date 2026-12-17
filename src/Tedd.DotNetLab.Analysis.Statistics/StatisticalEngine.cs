using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;

namespace Tedd.DotNetLab.Analysis.Statistics;

public record CostPair(string BlockId,string ClusterId,double Baseline,double Candidate,string BaselineRunId="",string CandidateRunId="");
public record Estimate(double Mean,double StandardError,double DegreesOfFreedom,Interval Interval,string Estimator,int IndependentUnits);
public record PairedCluster(string Id,IReadOnlyList<double> Baseline,IReadOnlyList<double> Candidate);
public record BootstrapResult(double Difference,Interval Interval,string Estimator,int Clusters,int Resamples,
    string RandomAlgorithm,ulong Seed,bool EquivalenceInferenceSupported = false);

public static class StatisticalEngine
{
    public const string Version="paired-log-ratio/v2";
    public static double Sum(IEnumerable<double> values)
    {
        if(values is double[] arr) return SumSpan(arr);
        if(values is List<double> list) return SumSpan(CollectionsMarshal.AsSpan(list));
        double total=0,compensation=0;
        foreach(double value in values)
        {
            double y=value-compensation, next=total+y;
            compensation=(next-total)-y; total=next;
        }
        return total;
    }
    private static double SumSpan(ReadOnlySpan<double> values)
    {
        double total=0,compensation=0;
        for(int i=0;i<values.Length;i++)
        {
            double y=values[i]-compensation, next=total+y;
            compensation=(next-total)-y; total=next;
        }
        return total;
    }
    public static double Mean(IReadOnlyList<double> values)
    {
        Validate(values);
        int count=values.Count;
        double invCount=1.0/count;
        double total=0,compensation=0;
        if(values is double[] arr)
        {
            for(int i=0;i<arr.Length;i++)
            {
                double y=(arr[i]/count)-compensation, next=total+y;
                compensation=(next-total)-y; total=next;
            }
            return total;
        }
        if(values is List<double> list)
        {
            ReadOnlySpan<double> span=CollectionsMarshal.AsSpan(list);
            for(int i=0;i<span.Length;i++)
            {
                double y=(span[i]/count)-compensation, next=total+y;
                compensation=(next-total)-y; total=next;
            }
            return total;
        }
        for(int i=0;i<count;i++)
        {
            double y=(values[i]/count)-compensation, next=total+y;
            compensation=(next-total)-y; total=next;
        }
        _ = invCount;
        return total;
    }
    internal static (double Mean,double Se) Moments(IReadOnlyList<double> values)
    {
        double mean=Mean(values);
        int count=values.Count;
        if(count<2) return(mean,0);
        double scale=0;
        if(values is double[] arr)
        {
            for(int i=0;i<arr.Length;i++)
            {
                double d=Math.Abs(arr[i]-mean);
                if(d>scale) scale=d;
            }
            if(scale==0) return(mean,0);
            double total=0,compensation=0;
            for(int i=0;i<arr.Length;i++)
            {
                double z=(arr[i]-mean)/scale;
                double y=(z*z)-compensation, next=total+y;
                compensation=(next-total)-y; total=next;
            }
            return(mean,scale*Math.Sqrt((total/(count-1))/count));
        }
        for(int i=0;i<count;i++)
        {
            double d=Math.Abs(values[i]-mean);
            if(d>scale) scale=d;
        }
        if(scale==0) return(mean,0);
        double sumSq=0,comp=0;
        for(int i=0;i<count;i++)
        {
            double z=(values[i]-mean)/scale;
            double y=(z*z)-comp, next=sumSq+y;
            comp=(next-sumSq)-y; sumSq=next;
        }
        return(mean,scale*Math.Sqrt((sumSq/(count-1))/count));
    }
    private static void Validate(IReadOnlyList<double> values)
    {
        int count=values.Count;
        if(count==0||count>1000000)
            throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
        if(values is double[] arr)
        {
            for(int i=0;i<arr.Length;i++)
                if(!double.IsFinite(arr[i]))
                    throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
            return;
        }
        if(values is List<double> list)
        {
            ReadOnlySpan<double> span=CollectionsMarshal.AsSpan(list);
            for(int i=0;i<span.Length;i++)
                if(!double.IsFinite(span[i]))
                    throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
            return;
        }
        for(int i=0;i<count;i++)
            if(!double.IsFinite(values[i]))
                throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
    }
    public static double Quantile(IReadOnlyList<double> values,double p)
    {
        Validate(values);
        if(!double.IsFinite(p)||p<0||p>1) throw new LabException("invalid_statistical_input","Invalid quantile probability.");
        int n=values.Count;
        double[] rented=ArrayPool<double>.Shared.Rent(n);
        try
        {
            Span<double> work=rented.AsSpan(0,n);
            CopyToSpan(values,work);
            work.Sort();
            return QuantileFromSorted(work,p);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double QuantileFromSorted(ReadOnlySpan<double> sorted,double p)
    {
        double h=(sorted.Length-1)*p;
        int lower=(int)Math.Floor(h), upper=(int)Math.Ceiling(h);
        double fraction=h-lower;
        return sorted[lower]*(1-fraction)+sorted[upper]*fraction;
    }
    private static void CopyToSpan(IReadOnlyList<double> source,Span<double> destination)
    {
        if(source is double[] arr) { arr.AsSpan().CopyTo(destination); return; }
        if(source is List<double> list) { CollectionsMarshal.AsSpan(list).CopyTo(destination); return; }
        for(int i=0;i<source.Count;i++) destination[i]=source[i];
    }
    public static Comparison Paired(IReadOnlyList<CostPair> pairs,AnalysisPolicy policy,bool independent=true,
        bool freshConfirmation=false,IReadOnlyList<string>? blockers=null)
    {
        Policies.Validate(policy);
        double alpha=policy.AlphaFamily/policy.FamilySize;
        int n=pairs.Count;
        int runIdCount=0;
        for(int i=0;i<n;i++)
        {
            if(pairs[i].BaselineRunId.Length>0) runIdCount++;
            if(pairs[i].CandidateRunId.Length>0) runIdCount++;
        }
        var runIds=runIdCount==0?[]:new string[runIdCount];
        if(runIdCount>0)
        {
            int pos=0;
            for(int i=0;i<n;i++)
            {
                var p=pairs[i];
                if(p.BaselineRunId.Length>0) runIds[pos++]=p.BaselineRunId;
                if(p.CandidateRunId.Length>0) runIds[pos++]=p.CandidateRunId;
            }
        }
        double? baselineMean=null,candidateMean=null;
        int distinctClusters=-1;
        Comparison Result(EffectClass effect,string quality,string[] reasons,double? ratio=null,double? change=null,
            double? se=null,double? df=null,Interval? difference=null,Interval? equivalence=null,
            double? differenceP=null,double? tostP=null,bool passed=false,bool promotion=false)
        {
            double? speedup=ratio is >0 && double.IsFinite(1.0/ratio.Value)?1.0/ratio.Value:null;
            int units=0;
            if(independent)
            {
                if(distinctClusters<0)
                {
                    var cs=new HashSet<string>(n);
                    for(int i=0;i<n;i++) cs.Add(pairs[i].ClusterId);
                    distinctClusters=cs.Count;
                }
                units=distinctClusters;
            }
            return new(Wire.Id("cmp"),Version,effect,quality,units,ratio,change,se,df,difference,equivalence,
                differenceP,tostP,passed,alpha,promotion,reasons,runIds,BaselineMean:baselineMean,CandidateMean:candidateMean,SpeedupRatio:speedup);
        }
        if(blockers is {Count:>0}) return Result(EffectClass.NotComparable,"blocked",blockers.ToArray());
        if(n==0||n>100000)
            return Result(EffectClass.Invalid,"invalid",["nonpositive_or_nonfinite_cost"]);
        for(int i=0;i<n;i++)
        {
            var p=pairs[i];
            if(!double.IsFinite(p.Baseline)||!double.IsFinite(p.Candidate)||p.Baseline<=0||p.Candidate<=0)
                return Result(EffectClass.Invalid,"invalid",["nonpositive_or_nonfinite_cost"]);
        }
        var seenBlocks=new HashSet<string>(n);
        for(int i=0;i<n;i++)
        {
            if(!seenBlocks.Add(pairs[i].BlockId))
                return Result(EffectClass.Invalid,"invalid",["duplicate_block"]);
        }
        var seenClusters=new HashSet<string>(n);
        for(int i=0;i<n;i++) seenClusters.Add(pairs[i].ClusterId);
        distinctClusters=seenClusters.Count;
        if(distinctClusters!=n)
            return Result(EffectClass.NotComparable,"blocked",["dependent_cluster_rows"]);

        double[] logs=ArrayPool<double>.Shared.Rent(n);
        try
        {
            double bSum=0,bComp=0,cSum=0,cComp=0;
            for(int i=0;i<n;i++)
            {
                var p=pairs[i];
                double by=(p.Baseline/n)-bComp, bNext=bSum+by; bComp=(bNext-bSum)-by; bSum=bNext;
                double cy=(p.Candidate/n)-cComp, cNext=cSum+cy; cComp=(cNext-cSum)-cy; cSum=cNext;
                logs[i]=Math.Log(p.Candidate)-Math.Log(p.Baseline);
            }
            baselineMean=bSum;
            candidateMean=cSum;
            var (mean,se)=MomentsSpan(logs.AsSpan(0,n));
            double ratio=Math.Exp(mean),change=100*(ratio-1);
            if(!double.IsFinite(ratio)||ratio==0) return Result(EffectClass.Invalid,"invalid",["effect_outside_finite_range"]);
            if(!independent||n<policy.MinimumBlocks)
                return Result(EffectClass.Inconclusive,"descriptive_only",["insufficient_independent_evidence"],ratio,change,se);
            if(se==0) return Result(EffectClass.Inconclusive,"descriptive_only",["degenerate_variance"],ratio,change,se);
            double df=n-1;
            double criticalDifference=StudentT.Quantile(1-alpha/2,df),criticalEquivalence=StudentT.Quantile(1-alpha,df);
            var difference=new Interval(Math.Exp(mean-criticalDifference*se),Math.Exp(mean+criticalDifference*se),1-alpha);
            var equivalence=new Interval(Math.Exp(mean-criticalEquivalence*se),Math.Exp(mean+criticalEquivalence*se),1-2*alpha);
            if(!double.IsFinite(difference.Upper)||difference.Lower==0)
                return Result(EffectClass.Invalid,"invalid",["interval_outside_finite_range"],ratio,change,se,df);
            if(difference.Lower==difference.Upper||equivalence.Lower==equivalence.Upper)
                return Result(EffectClass.Inconclusive,"descriptive_only",["measurement_resolution_floor"],ratio,change,se,df);
            double pVal=2*StudentT.Survival(Math.Abs(mean/se),df);
            double tost=Math.Max(StudentT.Survival((mean-Math.Log(policy.EquivalenceLowerRatio))/se,df),
                StudentT.Cdf((mean-Math.Log(policy.EquivalenceUpperRatio))/se,df));
            bool passed=tost<alpha && equivalence.Lower>policy.EquivalenceLowerRatio && equivalence.Upper<policy.EquivalenceUpperRatio;
            var effect=difference.Upper<policy.UsefulImprovementRatio ? EffectClass.Improved :
                difference.Lower>policy.MeaningfulRegressionRatio ? EffectClass.Regressed :
                passed ? EffectClass.EquivalentWithinMargin : EffectClass.Inconclusive;
            return Result(effect,"usable",effect==EffectClass.Inconclusive?["effect_not_resolved_at_declared_margin"]:[],
                ratio,change,se,df,difference,equivalence,pVal,tost,passed,
                freshConfirmation && effect==EffectClass.Improved);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(logs);
        }
    }
    internal static (double Mean,double Se) MomentsSpan(ReadOnlySpan<double> values)
    {
        int count=values.Length;
        if(count==0||count>1000000)
            throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
        double mean=0,comp=0;
        for(int i=0;i<count;i++)
        {
            double v=values[i];
            if(!double.IsFinite(v))
                throw new LabException("invalid_statistical_input","Expected bounded finite observations.");
            double y=(v/count)-comp, next=mean+y;
            comp=(next-mean)-y; mean=next;
        }
        if(count<2) return(mean,0);
        double scale=0;
        for(int i=0;i<count;i++)
        {
            double d=Math.Abs(values[i]-mean);
            if(d>scale) scale=d;
        }
        if(scale==0) return(mean,0);
        double total=0,sqComp=0;
        for(int i=0;i<count;i++)
        {
            double z=(values[i]-mean)/scale;
            double y=(z*z)-sqComp, next=total+y;
            sqComp=(next-total)-y; total=next;
        }
        return(mean,scale*Math.Sqrt((total/(count-1))/count));
    }
    public static Estimate AdditivePaired(IReadOnlyList<double> baseline,IReadOnlyList<double> candidate,double alpha=.05)
    {
        Validate(baseline); Validate(candidate);
        if(baseline.Count!=candidate.Count||baseline.Count<2||alpha<=0||alpha>=.5)
            throw new LabException("invalid_statistical_input","Paired additive observations or alpha are invalid.");
        var differences=baseline.Zip(candidate,(b,c)=>c-b).ToArray();
        var (mean,se)=Moments(differences);
        if(se==0) throw new LabException("degenerate_variance","Additive inference requires nonzero variance.");
        double df=baseline.Count-1,half=StudentT.Quantile(1-alpha/2,df)*se;
        return new(mean,se,df,new(mean-half,mean+half,1-alpha),"paired-additive/v1",baseline.Count);
    }
    public static Estimate WelchLog(IReadOnlyList<double> baseline,IReadOnlyList<double> candidate,double alpha=.05)
    {
        Validate(baseline); Validate(candidate);
        if(baseline.Count<2||candidate.Count<2||baseline.Concat(candidate).Any(v=>v<=0)||alpha<=0||alpha>=.5)
            throw new LabException("invalid_statistical_input","Positive unpaired samples and valid alpha are required.");
        var b=Moments(baseline.Select(x=>Math.Log(x)).ToArray());
        var c=Moments(candidate.Select(x=>Math.Log(x)).ToArray());
        double vb=b.Se*b.Se,vc=c.Se*c.Se,se=Math.Sqrt(vb+vc);
        if(se==0) throw new LabException("degenerate_variance","Welch inference requires nonzero variance.");
        double df=(vb+vc)*(vb+vc)/(vb*vb/(baseline.Count-1)+vc*vc/(candidate.Count-1));
        double mean=c.Mean-b.Mean,half=StudentT.Quantile(1-alpha/2,df)*se;
        return new(mean,se,df,new(Math.Exp(mean-half),Math.Exp(mean+half),1-alpha),"welch-log-cost/v1",baseline.Count+candidate.Count);
    }
    public static BootstrapResult ClusterQuantile(IReadOnlyList<PairedCluster> clusters,double p,ulong seed,
        int resamples=10000,double alpha=.05,bool independent=true,CancellationToken cancellation=default)
    {
        if(!independent||clusters.Count<10||clusters.Select(c=>c.Id).Distinct().Count()!=clusters.Count)
            throw new LabException("insufficient_independent_evidence","At least ten independent paired clusters are required.");
        if(resamples is <1000 or >100000||!double.IsFinite(alpha)||!double.IsFinite(p)||alpha<=0||alpha>=.5||p<0||p>1)
            throw new LabException("invalid_plan","Invalid bootstrap configuration.");
        int clusterCount=clusters.Count;
        int totalBaseline=0,totalCandidate=0;
        for(int c=0;c<clusterCount;c++)
        {
            var cluster=clusters[c];
            Validate(cluster.Baseline);
            Validate(cluster.Candidate);
            totalBaseline+=cluster.Baseline.Count;
            totalCandidate+=cluster.Candidate.Count;
        }
        if(totalBaseline+totalCandidate>100000)
            throw new LabException("resource_limit","Bootstrap observations exceed policy.");

        double[] baseVals=ArrayPool<double>.Shared.Rent(totalBaseline);
        int[] baseCids=ArrayPool<int>.Shared.Rent(totalBaseline);
        double[] candVals=ArrayPool<double>.Shared.Rent(totalCandidate);
        int[] candCids=ArrayPool<int>.Shared.Rent(totalCandidate);
        int[] baseCounts=ArrayPool<int>.Shared.Rent(clusterCount);
        int[] candCounts=ArrayPool<int>.Shared.Rent(clusterCount);
        int[] weights=ArrayPool<int>.Shared.Rent(clusterCount);
        byte[]? baseBlockCounts=null;
        byte[]? candBlockCounts=null;
        try
        {
            int bPos=0,cPos=0;
            for(int c=0;c<clusterCount;c++)
            {
                var bList=clusters[c].Baseline;
                int bLen=bList.Count;
                baseCounts[c]=bLen;
                CopyToSpan(bList,baseVals.AsSpan(bPos,bLen));
                baseCids.AsSpan(bPos,bLen).Fill(c);
                bPos+=bLen;

                var cList=clusters[c].Candidate;
                int cLen=cList.Count;
                candCounts[c]=cLen;
                CopyToSpan(cList,candVals.AsSpan(cPos,cLen));
                candCids.AsSpan(cPos,cLen).Fill(c);
                cPos+=cLen;
            }

            Span<double> baseSpan=baseVals.AsSpan(0,totalBaseline);
            Span<int> baseCidSpan=baseCids.AsSpan(0,totalBaseline);
            baseSpan.Sort(baseCidSpan);

            Span<double> candSpan=candVals.AsSpan(0,totalCandidate);
            Span<int> candCidSpan=candCids.AsSpan(0,totalCandidate);
            candSpan.Sort(candCidSpan);

            double pointEstimate=QuantileFromSorted(candSpan,p)-QuantileFromSorted(baseSpan,p);

            const int BlockShift=6; // 64 elements per block
            int baseBlocks=(totalBaseline+63)>>BlockShift;
            int candBlocks=(totalCandidate+63)>>BlockShift;
            bool useBaseBlocks=(long)baseBlocks*clusterCount<=262144;
            bool useCandBlocks=(long)candBlocks*clusterCount<=262144;
            if(useBaseBlocks)
            {
                int len=baseBlocks*clusterCount;
                baseBlockCounts=ArrayPool<byte>.Shared.Rent(len);
                Span<byte> bHist=baseBlockCounts.AsSpan(0,len);
                bHist.Clear();
                for(int i=0;i<totalBaseline;i++)
                    bHist[(i>>BlockShift)*clusterCount+baseCidSpan[i]]++;
            }
            if(useCandBlocks)
            {
                int len=candBlocks*clusterCount;
                candBlockCounts=ArrayPool<byte>.Shared.Rent(len);
                Span<byte> cHist=candBlockCounts.AsSpan(0,len);
                cHist.Clear();
                for(int i=0;i<totalCandidate;i++)
                    cHist[(i>>BlockShift)*clusterCount+candCidSpan[i]]++;
            }

            ReadOnlySpan<byte> baseHistSpan=useBaseBlocks?baseBlockCounts.AsSpan(0,baseBlocks*clusterCount):default;
            ReadOnlySpan<byte> candHistSpan=useCandBlocks?candBlockCounts.AsSpan(0,candBlocks*clusterCount):default;
            Span<int> weightSpan=weights.AsSpan(0,clusterCount);

            var random=new DeterministicRandom(seed);
            var estimates=new double[resamples];
            for(int sample=0;sample<resamples;sample++)
            {
                cancellation.ThrowIfCancellationRequested();
                weightSpan.Clear();
                int selBase=0,selCand=0;
                for(int j=0;j<clusterCount;j++)
                {
                    int idx=random.Index(clusterCount);
                    weightSpan[idx]++;
                    selBase+=baseCounts[idx];
                    selCand+=candCounts[idx];
                }
                double candQ=WeightedQuantile(candSpan,candCidSpan,candHistSpan,clusterCount,weightSpan,selCand,p);
                double baseQ=WeightedQuantile(baseSpan,baseCidSpan,baseHistSpan,clusterCount,weightSpan,selBase,p);
                estimates[sample]=candQ-baseQ;
            }

            estimates.AsSpan().Sort();
            return new(pointEstimate,new(QuantileFromSorted(estimates,alpha/2),QuantileFromSorted(estimates,1-alpha/2),1-alpha),
                "paired-cluster-quantile-percentile/v1",clusterCount,resamples,"splitmix64/rejection-v1",seed);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(baseVals);
            ArrayPool<int>.Shared.Return(baseCids);
            ArrayPool<double>.Shared.Return(candVals);
            ArrayPool<int>.Shared.Return(candCids);
            ArrayPool<int>.Shared.Return(baseCounts);
            ArrayPool<int>.Shared.Return(candCounts);
            ArrayPool<int>.Shared.Return(weights);
            if(baseBlockCounts is not null) ArrayPool<byte>.Shared.Return(baseBlockCounts);
            if(candBlockCounts is not null) ArrayPool<byte>.Shared.Return(candBlockCounts);
        }
    }

    private static double WeightedQuantile(
        ReadOnlySpan<double> sortedValues,
        ReadOnlySpan<int> clusterIds,
        ReadOnlySpan<byte> blockCounts,
        int clusterCount,
        ReadOnlySpan<int> weights,
        int totalSelected,
        double p)
    {
        double h=(totalSelected-1)*p;
        int lower=(int)Math.Floor(h), upper=(int)Math.Ceiling(h);
        double fraction=h-lower;
        int n=sortedValues.Length;

        if(p<=0.5)
        {
            int cum=0;
            int startIdx=0;
            if(!blockCounts.IsEmpty)
            {
                int blocks=(n+63)>>6;
                ref int wRef=ref MemoryMarshal.GetReference(weights);
                ref byte hRef=ref MemoryMarshal.GetReference(blockCounts);
                for(int b=0;b<blocks;b++)
                {
                    int bw=0;
                    int rowOffset=b*clusterCount;
                    for(int c=0;c<clusterCount;c++)
                        bw+=Unsafe.Add(ref wRef,c)*Unsafe.Add(ref hRef,rowOffset+c);
                    if(cum+bw>lower)
                    {
                        startIdx=b<<6;
                        break;
                    }
                    cum+=bw;
                }
            }
            for(int i=startIdx;i<n;i++)
            {
                int w=weights[clusterIds[i]];
                if(w==0) continue;
                cum+=w;
                if(cum>lower)
                {
                    double vLower=sortedValues[i];
                    if(cum>upper) return vLower*(1-fraction)+vLower*fraction;
                    for(int j=i+1;j<n;j++)
                    {
                        if(weights[clusterIds[j]]>0)
                            return vLower*(1-fraction)+sortedValues[j]*fraction;
                    }
                    return vLower;
                }
            }
            return sortedValues[n-1];
        }
        else
        {
            int fromEndUpper=totalSelected-1-upper;
            int fromEndLower=totalSelected-1-lower;
            int cumFromEnd=0;
            int startIdx=n-1;
            if(!blockCounts.IsEmpty)
            {
                int blocks=(n+63)>>6;
                ref int wRef=ref MemoryMarshal.GetReference(weights);
                ref byte hRef=ref MemoryMarshal.GetReference(blockCounts);
                for(int b=blocks-1;b>=0;b--)
                {
                    int bw=0;
                    int rowOffset=b*clusterCount;
                    for(int c=0;c<clusterCount;c++)
                        bw+=Unsafe.Add(ref wRef,c)*Unsafe.Add(ref hRef,rowOffset+c);
                    if(cumFromEnd+bw>fromEndUpper)
                    {
                        int end=((b+1)<<6)-1;
                        startIdx=end<n?end:n-1;
                        break;
                    }
                    cumFromEnd+=bw;
                }
            }
            for(int i=startIdx;i>=0;i--)
            {
                int w=weights[clusterIds[i]];
                if(w==0) continue;
                cumFromEnd+=w;
                if(cumFromEnd>fromEndUpper)
                {
                    double vUpper=sortedValues[i];
                    if(cumFromEnd>fromEndLower) return vUpper*(1-fraction)+vUpper*fraction;
                    for(int j=i-1;j>=0;j--)
                    {
                        if(weights[clusterIds[j]]>0)
                            return sortedValues[j]*(1-fraction)+vUpper*fraction;
                    }
                    return vUpper;
                }
            }
            return sortedValues[0];
        }
    }
    public static double Interaction(double cost00,double cost10,double cost01,double cost11,bool logScale=false)
    {
        double[] values=[cost00,cost10,cost01,cost11]; Validate(values);
        if(logScale && values.Any(v=>v<=0)) throw new LabException("invalid_statistical_input","Log interactions require positive costs.");
        if(logScale) values=values.Select(x=>Math.Log(x)).ToArray();
        return Sum([values[3],-values[1],-values[2],values[0]]);
    }
}

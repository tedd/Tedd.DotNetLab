using System.Buffers;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;

namespace Tedd.DotNetLab.Analysis.Statistics;

public static class ObjectiveEngine
{
    public const string Version="paired-objective-vector/v1";
    public static MetricEffect Evaluate(MetricPolicy policy,AnalysisPolicy analysis,IReadOnlyList<MetricPair> pairs,
        bool independent,IReadOnlyList<string>? blockers=null,IReadOnlyList<string>? descriptiveReasons=null)
    {
        Policies.Validate(policy); Policies.Validate(analysis);
        var definition=Metrics.Define(policy.Metric);
        bool ratio=policy.Scale==EffectScale.PositiveRatio;
        string estimator=ratio?StatisticalEngine.Version:"paired-additive/v1";
        double alpha=analysis.AlphaFamily/analysis.FamilySize;
        int n=pairs.Count;
        var ids=n==0?[]:new string[n*2];
        for(int i=0;i<n;i++)
        {
            ids[i*2]=pairs[i].BaselineRunId;
            ids[i*2+1]=pairs[i].CandidateRunId;
        }
        string[] assumptions=[independent?"independent_blocks_declared_by_plan":"independence_not_established","fixed_family_and_sample_budget","no_posthoc_exclusions",
            ratio?"t_model_for_paired_log_costs":"t_model_for_paired_absolute_differences",
            "intervals_describe_the_declared_estimand_not_distributional_equivalence"];
        double? baselineMean=null,candidateMean=null;
        int distinctClusters=-1;
        MetricEffect Result(Availability availability,EffectClass effect,string quality,IReadOnlyList<string> reasons,
            double? estimate=null,double? se=null,double? df=null,Interval? difference=null,Interval? equivalence=null,
            double? p=null,double? tost=null,bool equivalent=false,bool noninferior=false)
        {
            double? speedup=null;
            if(ratio&&estimate is >0)
            {
                double raw=policy.Direction==MetricDirection.LowerIsBetter?1.0/estimate.Value:estimate.Value;
                if(double.IsFinite(raw)) speedup=raw;
            }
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
            return new(policy.Metric,policy.Unit,policy.ObservationKind,definition.Scope,policy,estimator,availability,effect,quality,
                units,estimate,ratio?"ratio":policy.Unit,se,ratio?"log_ratio":"absolute_difference",df,
                difference,equivalence,p,tost,equivalent,noninferior,analysis.AlphaFamily,alpha,analysis.FamilySize,reasons,assumptions,ids,
                baselineMean,candidateMean,speedup);
        }
        if(blockers is {Count:>0}) return Result(Availability.Invalid,EffectClass.NotComparable,"blocked",blockers.Distinct().ToArray());
        if(n==0||n>100000) return Result(Availability.Invalid,EffectClass.Invalid,"invalid",["empty_or_oversized_metric_input"]);
        var seenBlocks=new HashSet<string>(n);
        for(int i=0;i<n;i++)
            if(!seenBlocks.Add(pairs[i].BlockId))
                return Result(Availability.Invalid,EffectClass.Invalid,"invalid",["duplicate_block"]);
        var seenClusters=new HashSet<string>(n);
        for(int i=0;i<n;i++) seenClusters.Add(pairs[i].ClusterId);
        distinctClusters=seenClusters.Count;
        if(distinctClusters!=n)
            return Result(Availability.Partial,EffectClass.NotComparable,"blocked",["dependent_cluster_rows"]);
        bool hasUnavailable=false;
        for(int i=0;i<n;i++)
        {
            var b=pairs[i].Baseline; var c=pairs[i].Candidate;
            if(b.Metric!=policy.Metric||b.Unit!=policy.Unit||b.ObservationKind!=policy.ObservationKind||b.Scope!=definition.Scope||
               c.Metric!=policy.Metric||c.Unit!=policy.Unit||c.ObservationKind!=policy.ObservationKind||c.Scope!=definition.Scope)
                return Result(Availability.Invalid,EffectClass.NotComparable,"blocked",["metric_unit_scope_or_estimand_mismatch"]);
            if(b.Status!=Availability.Available||c.Status!=Availability.Available) hasUnavailable=true;
        }
        if(hasUnavailable)
        {
            var states=new HashSet<Availability>();
            var unavailableReasons=new List<string>();
            var seenReasonStates=new HashSet<Availability>();
            for(int i=0;i<n;i++)
            {
                var bs=pairs[i].Baseline.Status; var cs=pairs[i].Candidate.Status;
                states.Add(bs); states.Add(cs);
                if(bs!=Availability.Available&&seenReasonStates.Add(bs)) unavailableReasons.Add("metric_unavailable:"+bs);
                if(cs!=Availability.Available&&seenReasonStates.Add(cs)) unavailableReasons.Add("metric_unavailable:"+cs);
            }
            Availability status=states.Count==1?states.First():Availability.Partial;
            return Result(status,EffectClass.NotComparable,policy.DescriptiveOnly?"descriptive_only":"blocked",unavailableReasons);
        }
        for(int i=0;i<n;i++)
        {
            var bv=pairs[i].Baseline.Value; var cv=pairs[i].Candidate.Value;
            if(bv is null||!double.IsFinite(bv.Value)||bv.Value<0||(ratio&&bv.Value<=0)||
               cv is null||!double.IsFinite(cv.Value)||cv.Value<0||(ratio&&cv.Value<=0))
                return Result(Availability.Invalid,EffectClass.Invalid,"invalid",[ratio?"nonpositive_or_nonfinite_cost":"invalid_absolute_cost"]);
        }
        double[] contrasts=ArrayPool<double>.Shared.Rent(n);
        try
        {
            double bSum=0,bComp=0,cSum=0,cComp=0;
            for(int i=0;i<n;i++)
            {
                double bv=pairs[i].Baseline.Value!.Value;
                double cv=pairs[i].Candidate.Value!.Value;
                double by=(bv/n)-bComp, bNext=bSum+by; bComp=(bNext-bSum)-by; bSum=bNext;
                double cy=(cv/n)-cComp, cNext=cSum+cy; cComp=(cNext-cSum)-cy; cSum=cNext;
                double contrast=ratio?Math.Log(cv)-Math.Log(bv):cv-bv;
                if(!double.IsFinite(contrast))
                {
                    baselineMean=bSum; candidateMean=cSum;
                    return Result(Availability.Invalid,EffectClass.Invalid,"invalid",["contrast_outside_finite_range"]);
                }
                contrasts[i]=contrast;
            }
            baselineMean=bSum;
            candidateMean=cSum;
            var (mean,se)=StatisticalEngine.MomentsSpan(contrasts.AsSpan(0,n));
            double estimate=ratio?Math.Exp(mean):mean;
            if(!double.IsFinite(estimate)||ratio&&estimate==0||!double.IsFinite(se))
                return Result(Availability.Invalid,EffectClass.Invalid,"invalid",["effect_outside_finite_range"]);
            if(descriptiveReasons is {Count:>0}) return Result(Availability.Available,EffectClass.Inconclusive,"descriptive_only",descriptiveReasons,estimate,se);
            if(policy.DescriptiveOnly) return Result(Availability.Available,EffectClass.Inconclusive,"descriptive_only",["predeclared_descriptive_objective"],estimate,se);
            if(!independent||n<policy.MinimumBlocks)
                return Result(Availability.Available,EffectClass.Inconclusive,"descriptive_only",["insufficient_independent_evidence"],estimate,se);
            if(se==0)
            {
                // Exact zero-difference across all independent blocks on deterministic allocation / GC-count
                // guardrails establishes exact equivalence within the declared margin without a synthetic epsilon.
                if(!ratio && mean==0 && IsExactDeterministicCountMetric(policy.Metric) &&
                    policy.EquivalenceLower < 0 && policy.EquivalenceUpper > 0)
                {
                    double exactDf=n-1;
                    var zeroDiff=new Interval(0,0,1-alpha);
                    var zeroEquiv=new Interval(0,0,1-2*alpha);
                    bool exactNonInferior=policy.Direction==MetricDirection.LowerIsBetter
                        ?0<policy.MeaningfulRegression
                        :0>policy.MeaningfulRegression;
                    return Result(Availability.Available,EffectClass.EquivalentWithinMargin,"usable",
                        ["exact_zero_difference_all_blocks"],0,0,exactDf,zeroDiff,zeroEquiv,1.0,0.0,true,exactNonInferior);
                }
                return Result(Availability.Available,EffectClass.Inconclusive,"descriptive_only",["degenerate_variance"],estimate,se);
            }
            double df=n-1;
            double differenceCritical=StudentT.Quantile(1-alpha/2,df),equivalenceCritical=StudentT.Quantile(1-alpha,df);
            double Transform(double value)=>ratio?Math.Exp(value):value;
            var difference=new Interval(Transform(mean-differenceCritical*se),Transform(mean+differenceCritical*se),1-alpha);
            var equivalence=new Interval(Transform(mean-equivalenceCritical*se),Transform(mean+equivalenceCritical*se),1-2*alpha);
            if(!double.IsFinite(difference.Lower)||!double.IsFinite(difference.Upper)||!double.IsFinite(equivalence.Lower)||!double.IsFinite(equivalence.Upper)||(ratio&&difference.Lower==0))
                return Result(Availability.Invalid,EffectClass.Invalid,"invalid",["interval_outside_finite_range"],estimate,se,df);
            if(difference.Lower==difference.Upper||equivalence.Lower==equivalence.Upper)
                return Result(Availability.Available,EffectClass.Inconclusive,"descriptive_only",["measurement_resolution_floor"],estimate,se,df);
            double lower=ratio?Math.Log(policy.EquivalenceLower):policy.EquivalenceLower;
            double upper=ratio?Math.Log(policy.EquivalenceUpper):policy.EquivalenceUpper;
            double p=2*StudentT.Survival(Math.Abs(mean/se),df);
            double tost=Math.Max(StudentT.Survival((mean-lower)/se,df),StudentT.Cdf((mean-upper)/se,df));
            bool equivalent=tost<alpha&&equivalence.Lower>policy.EquivalenceLower&&equivalence.Upper<policy.EquivalenceUpper;
            bool improved=policy.Direction==MetricDirection.LowerIsBetter?difference.Upper<policy.UsefulImprovement:difference.Lower>policy.UsefulImprovement;
            bool regressed=policy.Direction==MetricDirection.LowerIsBetter?difference.Lower>policy.MeaningfulRegression:difference.Upper<policy.MeaningfulRegression;
            bool noninferior=policy.Direction==MetricDirection.LowerIsBetter?difference.Upper<policy.MeaningfulRegression:difference.Lower>policy.MeaningfulRegression;
            EffectClass effect=improved?EffectClass.Improved:regressed?EffectClass.Regressed:equivalent?EffectClass.EquivalentWithinMargin:EffectClass.Inconclusive;
            return Result(Availability.Available,effect,"usable",effect==EffectClass.Inconclusive?["effect_not_resolved_at_declared_margin"]:[],
                estimate,se,df,difference,equivalence,p,tost,equivalent,noninferior);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(contrasts);
        }
    }

    public static (bool Eligible,IReadOnlyList<string> Reasons) Promotion(IReadOnlyList<MetricEffect> effects,bool freshConfirmation)
    {
        if(effects.Count==0) throw new LabException("invalid_request","An objective vector requires its primary effect.");
        var reasons=new List<string>(); var primary=effects[0];
        if(effects.Any(effect=>effect.AlphaFamily!=primary.AlphaFamily||effect.FamilySize!=primary.FamilySize||effect.AlphaLocal!=primary.AlphaLocal)||
            primary.FamilySize<effects.Count(effect=>!effect.Policy.DescriptiveOnly))
            reasons.Add("inconsistent_or_incomplete_objective_family");
        if(!freshConfirmation) reasons.Add("fresh_normal_build_confirmation_required");
        if(primary.EffectClass!=EffectClass.Improved||primary.Quality!="usable"||primary.Availability!=Availability.Available)
            reasons.Add("primary_benefit_not_established");
        foreach(var guardrail in effects.Skip(1).Where(effect=>!effect.Policy.DescriptiveOnly))
            if(!guardrail.NonInferiorityPassed)
                reasons.Add((guardrail.EffectClass==EffectClass.Regressed?"guardrail_regressed:":"guardrail_unknown_or_unresolved:")+guardrail.Metric);
        return(reasons.Count==0,reasons);
    }
    public static ParetoRelation Pareto(IReadOnlyList<MetricEffect> effects)
    {
        if(effects.Count==0||effects.Any(effect=>effect.DifferenceInterval is null||effect.Quality!="usable"||effect.Availability!=Availability.Available)||
            effects.Select(effect=>(effect.AlphaFamily,effect.AlphaLocal,effect.FamilySize)).Distinct().Count()!=1||effects[0].FamilySize<effects.Count)
            return ParetoRelation.Unresolved;
        bool candidate=true,baseline=true,candidateStrict=false,baselineStrict=false;
        foreach(var effect in effects)
        {
            double center=effect.Policy.Scale==EffectScale.PositiveRatio?1:0;
            var interval=effect.DifferenceInterval!;
            bool lower=effect.Policy.Direction==MetricDirection.LowerIsBetter;
            bool candidateNoWorse=lower?interval.Upper<=center:interval.Lower>=center;
            bool baselineNoWorse=lower?interval.Lower>=center:interval.Upper<=center;
            candidate&=candidateNoWorse; baseline&=baselineNoWorse;
            candidateStrict|=lower?interval.Upper<center:interval.Lower>center;
            baselineStrict|=lower?interval.Lower>center:interval.Upper<center;
        }
        return candidate&&candidateStrict?ParetoRelation.CandidateDominates:baseline&&baselineStrict?ParetoRelation.BaselineDominates:ParetoRelation.Unresolved;
    }

    private static bool IsExactDeterministicCountMetric(string metric) => metric is
        "allocation.process_bytes" or
        "allocation.thread_bytes" or
        "scenario.process_allocation_bytes_per_operation" or
        "scenario.thread_allocation_bytes_per_operation" or
        "gc.gen0_collections" or
        "gc.gen1_collections" or
        "gc.gen2_collections";
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Artifacts;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Harness;

namespace Tedd.DotNetLab.Application;

public sealed partial class LabService
{
    private sealed record ResolvedBuildTarget(
        string Label,
        string Kind, // "harness" or "cli"
        string Identity,
        NormalBuild? NormalBuild,
        string? EntryPath,
        string? WorkingDirectory,
        bool IsManagedDll,
        string? Variant,
        IReadOnlyList<string>? CommandArgs,
        IReadOnlyDictionary<string, string>? Environment,
        string? OutputFormat,
        string? OutputRegex);

    private sealed record ScenarioBlockObservation(
        double MeanNsPerOp,
        double? CyclesPerOp,
        double? AllocatedBytesPerOp,
        double? InlineReferenceNsPerOp);

    public Operation StartCompareBuilds(
        BuildTargetSpec baseline,
        BuildTargetSpec candidate,
        string idempotencyKey,
        BuildTargetSpec? reference = null,
        BuildComparisonMode mode = BuildComparisonMode.Screen,
        string? scenarioFilter = null,
        IReadOnlyList<string>? scenarioIds = null,
        int? blocks = null,
        int? operationsPerRun = null,
        int warmupBatches = 3,
        ulong seed = 42,
        int maximumDurationSeconds = 300,
        BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet,
        bool allowConcurrent = false,
        QuietGatePolicy? quietGate = null,
        WarmupPolicy? warmupPolicy = null,
        string? repository = null)
    {
        if (!RuntimeSupport.ControllerSupported)
            throw new LabException("capability_unsupported", "Build comparison requires a compatible Windows x64 or Linux x64/arm64 controller runtime.");
        ValidateLoadMode(expectedLoad, allowConcurrent);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new LabException("invalid_request", "Field 'idempotency_key' must be 1..128 characters.");
        if (!Enum.IsDefined(mode))
            throw new LabException("invalid_plan", "Field 'mode' must be 'screen' or 'confirmatory'.");
        int effectiveBlocks = blocks ?? (mode == BuildComparisonMode.Confirmatory ? 10 : 4);
        int minBlocks = mode == BuildComparisonMode.Confirmatory ? 5 : 2;
        int maxBlocks = mode == BuildComparisonMode.Confirmatory ? 100 : 50;
        if (effectiveBlocks < minBlocks || effectiveBlocks > maxBlocks)
            throw new LabException("invalid_plan", $"Field 'blocks' must be in [{minBlocks}, {maxBlocks}] for mode '{mode.ToString().ToLowerInvariant()}'.");
        if (operationsPerRun is < 1 or > 100_000_000)
            throw new LabException("invalid_plan", "Field 'operations_per_run' must be in [1, 100000000].");
        if (warmupBatches is < 0 or > 1000)
            throw new LabException("invalid_plan", "Field 'warmup_batches' must be in [0, 1000].");
        if (maximumDurationSeconds < 5 || maximumDurationSeconds > Limits.MaximumDurationSeconds)
            throw new LabException("invalid_plan", $"Field 'maximum_duration_seconds' must be in [5, {Limits.MaximumDurationSeconds}].");
        if (scenarioIds is { Count: > 100 })
            throw new LabException("resource_limit", "At most 100 scenarios can be selected per compare_builds run.");

        var effectiveGate = quietGate ?? (expectedLoad == BenchmarkLoadMode.Quiet
            ? new QuietGatePolicy(Enabled: true, AffinityMode: CpuAffinityMode.SingleCcdPhysical, MaxWaitSeconds: 10, MaxRetriesPerBlock: 2)
            : new QuietGatePolicy(Enabled: false));
        effectiveGate.Validate();

        var effectiveWarmup = warmupPolicy ?? new WarmupPolicy(
            Mode: WarmupMode.AutoSettle,
            MinimumWarmupMilliseconds: mode == BuildComparisonMode.Confirmatory ? 400 : 200,
            MaximumWarmupMilliseconds: 4000,
            MinimumWarmupBatches: Math.Max(3, warmupBatches),
            MaximumWarmupBatches: 40,
            SettleQuietBatches: 2,
            ConvergenceTolerance: 0.05,
            RequireJitQuiescence: true);
        effectiveWarmup.Validate();

        var resolvedBase = ResolveBuildTarget(baseline, "baseline");
        var resolvedCand = ResolveBuildTarget(candidate, "candidate");
        var resolvedRef = reference is not null ? ResolveBuildTarget(reference, "reference") : null;
        string targetKind = resolvedBase.Kind == "cli" || resolvedCand.Kind == "cli" ? "cli" : "harness";
        if (targetKind == "cli")
        {
            resolvedBase = resolvedBase with { Kind = "cli" };
            resolvedCand = resolvedCand with { Kind = "cli" };
        }
        string? normalizedRepo = NormalizeRepository(repository) ?? DefaultRepository;

        string requestHash = Wire.Hash(new
        {
            baseline = resolvedBase.Identity, candidate = resolvedCand.Identity, reference = resolvedRef?.Identity,
            targetKind, mode, scenarioFilter, scenarioIds, effectiveBlocks, operationsPerRun, warmupBatches,
            seed, maximumDurationSeconds, expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup, normalizedRepo
        });
        string scopeId = "build-cmp-" + Wire.Hash(new { requestHash, idempotencyKey })[..24];
        var leaseTarget = new TargetIdentity(scopeId, 0, 0, scopeId, RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);

        return Start("compare_builds", leaseTarget, idempotencyKey, requestHash, async (op, cancellation) =>
        {
            var result = await ExecuteBuildComparisonCoreAsync(
                op.Id, resolvedBase, resolvedCand, resolvedRef, targetKind, mode,
                scenarioFilter, scenarioIds, effectiveBlocks, operationsPerRun ?? 1000, warmupBatches,
                seed, maximumDurationSeconds, expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup,
                normalizedRepo, cancellation);
            Catalog.Put(result.Id, "build_comparison_result", result);
            Catalog.Transition(op.Id, OperationState.Completed, result.Id);
            return true;
        });
    }

    internal async Task<BuildComparisonResult> ExecuteBuildComparisonCoreAsync(
        string operationId,
        BuildTargetSpec baseline,
        BuildTargetSpec candidate,
        BuildTargetSpec? reference,
        BuildComparisonMode mode,
        string? scenarioFilter,
        IReadOnlyList<string>? scenarioIds,
        int blocks,
        int operationsPerRun,
        int warmupBatches,
        ulong seed,
        int maximumDurationSeconds,
        BenchmarkLoadMode expectedLoad,
        bool allowConcurrent,
        QuietGatePolicy effectiveGate,
        WarmupPolicy effectiveWarmup,
        string? normalizedRepo,
        CancellationToken cancellation)
    {
        var resolvedBase = ResolveBuildTarget(baseline, "baseline");
        var resolvedCand = ResolveBuildTarget(candidate, "candidate");
        var resolvedRef = reference is not null ? ResolveBuildTarget(reference, "reference") : null;
        string targetKind = resolvedBase.Kind == "cli" || resolvedCand.Kind == "cli" ? "cli" : "harness";
        if (targetKind == "cli")
        {
            resolvedBase = resolvedBase with { Kind = "cli" };
            resolvedCand = resolvedCand with { Kind = "cli" };
        }
        return await ExecuteBuildComparisonCoreAsync(operationId, resolvedBase, resolvedCand, resolvedRef, targetKind, mode,
            scenarioFilter, scenarioIds, blocks, operationsPerRun, warmupBatches, seed, maximumDurationSeconds,
            expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup, normalizedRepo, cancellation);
    }

    private async Task<BuildComparisonResult> ExecuteBuildComparisonCoreAsync(
        string operationId,
        ResolvedBuildTarget resolvedBase,
        ResolvedBuildTarget resolvedCand,
        ResolvedBuildTarget? resolvedRef,
        string targetKind,
        BuildComparisonMode mode,
        string? scenarioFilter,
        IReadOnlyList<string>? scenarioIds,
        int blocks,
        int operationsPerRun,
        int warmupBatches,
        ulong seed,
        int maximumDurationSeconds,
        BenchmarkLoadMode expectedLoad,
        bool allowConcurrent,
        QuietGatePolicy effectiveGate,
        WarmupPolicy effectiveWarmup,
        string? normalizedRepo,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(maximumDurationSeconds));

        ulong? affinityMask = effectiveGate.AffinityMode != CpuAffinityMode.None
            ? CpuTopology.Current.ResolveMask(effectiveGate.AffinityMode, effectiveGate.AffinityMask)
            : null;
        bool gateActive = effectiveGate.Enabled && expectedLoad == BenchmarkLoadMode.Quiet;
        var gateTracker = new QuietGateTracker(gateActive ? effectiveGate : null, affinityMask);
        var noiseCapture = BeginHostNoiseCapture(targetProcessId: null);
        var random = new DeterministicRandom(seed);

        long totalQueueWaitMs = 0;
        bool anyContended = false;
        CoordinationHolder? firstWaitedHolder = null;
        long firstAcquiredUtcTicks = DateTimeOffset.UtcNow.UtcTicks;

        var baseObsByScenario = new Dictionary<string, List<ScenarioBlockObservation>>(StringComparer.Ordinal);
        var candObsByScenario = new Dictionary<string, List<ScenarioBlockObservation>>(StringComparer.Ordinal);
        var refObsByScenario = new Dictionary<string, List<ScenarioBlockObservation>>(StringComparer.Ordinal);
        var scenarioOrder = new List<string>();
        var rawBlockLog = new List<object>(blocks);
        var allMeasurements = new List<Measurement>();

        // For harness mode, discover matched scenario list once up front from baseline build.
        IReadOnlyList<ScenarioDescriptor>? harnessScenarios = null;
        if (targetKind == "harness")
        {
            var discovered = await DiscoverHarnessBuildScenariosAsync(operationId + "-disc", resolvedBase, deadline.Token);
            harnessScenarios = FilterScenarios(discovered, scenarioFilter, scenarioIds);
            if (harnessScenarios.Count == 0)
                throw new LabException("scenario_not_found", "No harness scenarios matched the requested scenario_filter / scenario_ids.");
            if (harnessScenarios.Count > 100)
                throw new LabException("resource_limit", $"Matched {harnessScenarios.Count} scenarios; narrow scenario_filter to <= 100 scenarios.");
            foreach (var s in harnessScenarios)
            {
                scenarioOrder.Add(s.Id);
                baseObsByScenario[s.Id] = new List<ScenarioBlockObservation>(blocks);
                candObsByScenario[s.Id] = new List<ScenarioBlockObservation>(blocks);
                if (resolvedRef is not null) refObsByScenario[s.Id] = new List<ScenarioBlockObservation>(blocks);
            }
        }

        int completedBlocks = 0;
        for (int block = 0; block < blocks; block++)
        {
            using var blockPermit = await AcquireCoordinatedMeasurementAsync(operationId, "compare_builds", expectedLoad, allowConcurrent, deadline.Token);
            if (block == 0) firstAcquiredUtcTicks = blockPermit.AcquiredUtcTicks;
            totalQueueWaitMs += blockPermit.QueueWaitMilliseconds;
            anyContended |= blockPermit.Contended;
            firstWaitedHolder ??= blockPermit.WaitedForHolder;

            var arms = new List<string> { "baseline", "candidate" };
            if (resolvedRef is not null) arms.Add("reference");
            var order = random.Shuffle(arms.ToArray());

            int attempt = 0;
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (gateActive)
                    await gateTracker.WaitUntilQuietAsync(hostNoiseMonitor, null, deadline.Token);
                var blockProbe = gateActive ? hostNoiseMonitor.BeginBlockProbe(null, affinityMask) : null;

                var blockBase = new Dictionary<string, ScenarioBlockObservation>(StringComparer.Ordinal);
                var blockCand = new Dictionary<string, ScenarioBlockObservation>(StringComparer.Ordinal);
                var blockRef = new Dictionary<string, ScenarioBlockObservation>(StringComparer.Ordinal);
                var blockMeasurements = new List<Measurement>();

                foreach (string arm in order)
                {
                    var spec = arm switch { "baseline" => resolvedBase, "candidate" => resolvedCand, _ => resolvedRef! };
                    if (spec.Kind == "harness" && harnessScenarios is not null)
                    {
                        var (obs, meas) = await RunHarnessBuildArmAsync(operationId, block, attempt, arm, spec, harnessScenarios,
                            operationsPerRun, warmupBatches, effectiveWarmup, affinityMask, maximumDurationSeconds, blockPermit, deadline.Token);
                        blockMeasurements.AddRange(meas);
                        var targetDict = arm switch { "baseline" => blockBase, "candidate" => blockCand, _ => blockRef };
                        foreach (var kv in obs) targetDict[kv.Key] = kv.Value;
                    }
                    else
                    {
                        var obs = await RunCliBuildArmAsync(spec, scenarioFilter, scenarioIds, affinityMask, deadline.Token);
                        var targetDict = arm switch { "baseline" => blockBase, "candidate" => blockCand, _ => blockRef };
                        foreach (var kv in obs) targetDict[kv.Key] = kv.Value;
                    }
                    RecordHostNoiseInterval(noiseCapture);
                }

                if (gateActive && blockProbe is not null)
                {
                    var delta = hostNoiseMonitor.EndBlockProbe(blockProbe);
                    if (gateTracker.EvaluateBlockContention(block, attempt, delta, out bool shouldRetry) && shouldRetry)
                    {
                        attempt++;
                        continue;
                    }
                }

                // Commit accepted block
                var commonIds = blockBase.Keys.Intersect(blockCand.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (commonIds.Length == 0)
                    throw new LabException("not_comparable", "Baseline and candidate produced no overlapping scenario IDs.");

                foreach (string sid in commonIds)
                {
                    if (!baseObsByScenario.ContainsKey(sid))
                    {
                        if (scenarioOrder.Count >= 100) continue;
                        scenarioOrder.Add(sid);
                        baseObsByScenario[sid] = new List<ScenarioBlockObservation>(blocks);
                        candObsByScenario[sid] = new List<ScenarioBlockObservation>(blocks);
                    }
                    baseObsByScenario[sid].Add(blockBase[sid]);
                    candObsByScenario[sid].Add(blockCand[sid]);

                    if (blockRef.TryGetValue(sid, out var rObs))
                    {
                        if (!refObsByScenario.ContainsKey(sid)) refObsByScenario[sid] = new List<ScenarioBlockObservation>(blocks);
                        refObsByScenario[sid].Add(rObs);
                    }
                    else if (blockBase[sid].InlineReferenceNsPerOp is double inlineRef && inlineRef > 0)
                    {
                        if (!refObsByScenario.ContainsKey(sid)) refObsByScenario[sid] = new List<ScenarioBlockObservation>(blocks);
                        refObsByScenario[sid].Add(new ScenarioBlockObservation(inlineRef, null, null, null));
                    }
                }
                allMeasurements.AddRange(blockMeasurements);
                rawBlockLog.Add(new { block, attempt, order, baseline = blockBase, candidate = blockCand, reference = blockRef.Count > 0 ? blockRef : null });
                completedBlocks++;
                break;
            }
        }

        // Compute per-scenario statistical rows
        var rows = new List<ScenarioComparisonRow>(scenarioOrder.Count);
        int improvedCount = 0, regressedCount = 0, equivalentCount = 0, inconclusiveCount = 0;
        var statsPolicy = new AnalysisPolicy(
            AlphaFamily: 0.05,
            FamilySize: mode == BuildComparisonMode.Confirmatory ? Math.Max(1, scenarioOrder.Count) : 1,
            MinimumBlocks: 10);

        Comparison? headlineComparison = null;
        foreach (string sid in scenarioOrder)
        {
            var bList = baseObsByScenario[sid];
            var cList = candObsByScenario[sid];
            int n = Math.Min(bList.Count, cList.Count);
            if (n == 0) continue;

            double[] bNs = bList.Take(n).Select(o => o.MeanNsPerOp).ToArray();
            double[] cNs = cList.Take(n).Select(o => o.MeanNsPerOp).ToArray();
            var costPairs = Enumerable.Range(0, n)
                .Select(i => new CostPair($"{operationId}-b{i}", $"{operationId}-b{i}", bNs[i], cNs[i], $"{operationId}-b{i}-base-{sid}", $"{operationId}-b{i}-cand-{sid}"))
                .ToArray();

            var cmp = ComputePairedComparison(costPairs, statsPolicy, independent: mode == BuildComparisonMode.Confirmatory, freshConfirmation: mode == BuildComparisonMode.Confirmatory);
            if (headlineComparison is null || (cmp.Ratio is double r1 && headlineComparison.Ratio is double r0 && Math.Abs(r1 - 1.0) > Math.Abs(r0 - 1.0)))
                headlineComparison = cmp;

            double baseMean = bNs.Average();
            double candMean = cNs.Average();
            bool zeroOverlap = bNs.Max() < cNs.Min() || cNs.Max() < bNs.Min();
            double? speedup = candMean > 0 ? Math.Round(baseMean / candMean, 4) : null;

            // Thread cycles summary
            CycleComparisonSummary? cycleSummary = null;
            var pairedCycles = bList.Take(n).Zip(cList.Take(n))
                .Where(p => p.First.CyclesPerOp is > 0 && p.Second.CyclesPerOp is > 0)
                .Select(p => (Base: p.First.CyclesPerOp!.Value, Cand: p.Second.CyclesPerOp!.Value)).ToArray();
            if (pairedCycles.Length > 0)
            {
                double bCycMean = pairedCycles.Average(p => p.Base);
                double cCycMean = pairedCycles.Average(p => p.Cand);
                double cycRatio = bCycMean > 0 ? cCycMean / bCycMean : 1.0;
                bool cycZeroOverlap = pairedCycles.Max(p => p.Base) < pairedCycles.Min(p => p.Cand) ||
                                      pairedCycles.Max(p => p.Cand) < pairedCycles.Min(p => p.Base);
                cycleSummary = new CycleComparisonSummary(
                    Math.Round(bCycMean, 3), Math.Round(cCycMean, 3),
                    Math.Round(cycRatio, 5), Math.Round((cycRatio - 1.0) * 100.0, 3),
                    cycZeroOverlap, pairedCycles.Length);
            }

            double? bAlloc = bList.Take(n).All(o => o.AllocatedBytesPerOp.HasValue) ? Math.Round(bList.Take(n).Average(o => o.AllocatedBytesPerOp!.Value), 3) : null;
            double? cAlloc = cList.Take(n).All(o => o.AllocatedBytesPerOp.HasValue) ? Math.Round(cList.Take(n).Average(o => o.AllocatedBytesPerOp!.Value), 3) : null;
            double? allocDelta = bAlloc.HasValue && cAlloc.HasValue ? Math.Round(cAlloc.Value - bAlloc.Value, 3) : null;

            double? refMean = null, baseVsRef = null, candVsRef = null;
            if (refObsByScenario.TryGetValue(sid, out var rList) && rList.Count > 0)
            {
                refMean = Math.Round(rList.Average(o => o.MeanNsPerOp), 3);
                if (refMean.Value > 0)
                {
                    baseVsRef = Math.Round(baseMean / refMean.Value, 4);
                    candVsRef = Math.Round(candMean / refMean.Value, 4);
                }
            }

            switch (cmp.EffectClass)
            {
                case EffectClass.Improved: improvedCount++; break;
                case EffectClass.Regressed: regressedCount++; break;
                case EffectClass.EquivalentWithinMargin: equivalentCount++; break;
                default: inconclusiveCount++; break;
            }

            rows.Add(new ScenarioComparisonRow(
                sid, cmp.EffectClass, cmp.Quality, cmp.IndependentBlocks,
                Math.Round(baseMean, 3), Math.Round(candMean, 3),
                cmp.Ratio is double r ? Math.Round(r, 5) : null,
                cmp.ChangePercent is double ch ? Math.Round(ch, 3) : null,
                speedup, cmp.DifferenceP, cmp.DifferenceIntervalRatio,
                zeroOverlap, cycleSummary, bAlloc, cAlloc, allocDelta,
                refMean, baseVsRef, candVsRef, cmp.ReasonCodes));
        }

        // Order: regressions first, then largest absolute change.
        rows = rows.OrderByDescending(r => r.EffectClass == EffectClass.Regressed ? 2 : r.EffectClass == EffectClass.Improved ? 1 : 0)
            .ThenByDescending(r => Math.Abs(r.ChangePercent ?? 0.0))
            .ThenBy(r => r.ScenarioId, StringComparer.Ordinal)
            .ToList();

        var gateEvidence = (gateActive || affinityMask is > 0) ? gateTracker.BuildEvidence() : null;
        string resultId = Wire.Id("build-cmp");
        var qualitySummary = FinalizeConfirmationQuality(operationId, resultId, expectedLoad, totalQueueWaitMs, anyContended,
            firstWaitedHolder, firstAcquiredUtcTicks, noiseCapture, allMeasurements, gateEvidence);
        if (qualitySummary is not null && headlineComparison is not null)
        {
            qualitySummary = BenchmarkQualityEvaluator.AnnotateEffectResolution(qualitySummary, headlineComparison);
        }

        var artifact = await Artifacts.WriteJsonAsync(operationId, new
        {
            result_id = resultId,
            mode,
            target_kind = targetKind,
            baseline = resolvedBase.Identity,
            candidate = resolvedCand.Identity,
            reference = resolvedRef?.Identity,
            blocks = rawBlockLog,
            rows
        }, "build-comparison/v1");
        Upsert(artifact.Id, "artifact", artifact);
        Catalog.Pin(artifact.Id, "build_comparison");

        bool promotionEligible = mode == BuildComparisonMode.Confirmatory &&
                                 completedBlocks >= 10 &&
                                 regressedCount == 0 &&
                                 improvedCount > 0 &&
                                 qualitySummary?.Rating is not "unreliable";

        return new BuildComparisonResult(
            resultId, operationId, mode, targetKind,
            resolvedBase.Identity, resolvedCand.Identity, resolvedRef?.Identity,
            blocks, completedBlocks, rows.Count,
            improvedCount, regressedCount, equivalentCount, inconclusiveCount,
            promotionEligible, artifact.Id, rows, qualitySummary, gateEvidence,
            DateTimeOffset.UtcNow, normalizedRepo);
    }

    internal static Comparison ComputePairedComparison(IReadOnlyList<CostPair> costPairs, AnalysisPolicy policy, bool independent, bool freshConfirmation)
    {
        if (costPairs.Count >= policy.MinimumBlocks)
            return StatisticalEngine.Paired(costPairs, policy, independent, freshConfirmation);

        // Screening-scale paired log-ratio t-summary (2..9 blocks): descriptive/screening only, never promotion-eligible.
        int n = costPairs.Count;
        string[] runIds = costPairs.SelectMany(p => new[] { p.BaselineRunId, p.CandidateRunId }).Where(id => !string.IsNullOrEmpty(id)).ToArray();
        if (n < 2 || costPairs.Any(p => p.Baseline <= 0 || p.Candidate <= 0 || !double.IsFinite(p.Baseline) || !double.IsFinite(p.Candidate)))
        {
            return new Comparison(Wire.Id("cmp"), "paired_log_ratio_screen/v1", EffectClass.Inconclusive, "screening_only", n,
                null, null, null, null, null, null, null, null, false, policy.AlphaFamily / policy.FamilySize, false,
                ["screening_insufficient_blocks"], runIds);
        }
        double[] diffs = costPairs.Select(p => Math.Log(p.Candidate / p.Baseline)).ToArray();
        double mean = diffs.Average();
        double ratio = Math.Exp(mean);
        double pct = (ratio - 1.0) * 100.0;
        double baseMean = costPairs.Average(p => p.Baseline);
        double candMean = costPairs.Average(p => p.Candidate);
        double varSum = diffs.Sum(d => (d - mean) * (d - mean));
        double se = Math.Sqrt(varSum / (n - 1) / n);
        double alpha = policy.AlphaFamily / policy.FamilySize;
        var reasons = new List<string> { "screening_only_under_10_blocks" };
        if (se == 0)
        {
            var effClass = ratio <= policy.UsefulImprovementRatio ? EffectClass.Improved
                : ratio >= policy.MeaningfulRegressionRatio ? EffectClass.Regressed
                : ratio >= policy.EquivalenceLowerRatio && ratio <= policy.EquivalenceUpperRatio ? EffectClass.EquivalentWithinMargin
                : EffectClass.Inconclusive;
            return new Comparison(Wire.Id("cmp"), "paired_log_ratio_screen/v1", effClass, "screening_only", n,
                ratio, pct, 0, n - 1, new Interval(ratio, ratio, 1.0 - alpha), null, 0, null,
                effClass == EffectClass.EquivalentWithinMargin, alpha, false, reasons, runIds,
                BaselineMean: baseMean, CandidateMean: candMean, SpeedupRatio: candMean > 0 ? baseMean / candMean : null);
        }
        // Conservative Student-t critical value approximation for small df (df = 1..8) at alpha=0.05 two-sided.
        double[] tCrit95 = [0, 12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262];
        int df = n - 1;
        double tCrit = df < tCrit95.Length ? tCrit95[df] : 2.262;
        double lo = Math.Exp(mean - tCrit * se);
        double hi = Math.Exp(mean + tCrit * se);
        double tStat = Math.Abs(mean) / se;
        // Approximate two-sided p via regularized normal/t bound for SNR & display
        double approxP = Math.Clamp(2.0 * Math.Exp(-0.5 * Math.Min(40.0, tStat * tStat * (df / (df + 2.0)))), 1e-12, 1.0);
        EffectClass cls = hi < 1.0 && ratio <= policy.UsefulImprovementRatio ? EffectClass.Improved
            : lo > 1.0 && ratio >= policy.MeaningfulRegressionRatio ? EffectClass.Regressed
            : lo >= policy.EquivalenceLowerRatio && hi <= policy.EquivalenceUpperRatio ? EffectClass.EquivalentWithinMargin
            : EffectClass.Inconclusive;
        return new Comparison(Wire.Id("cmp"), "paired_log_ratio_screen/v1", cls, "screening_only", n,
            ratio, pct, se, df, new Interval(lo, hi, 0.95), null, approxP, null,
            cls == EffectClass.EquivalentWithinMargin, alpha, false, reasons, runIds,
            BaselineMean: baseMean, CandidateMean: candMean, SpeedupRatio: candMean > 0 ? baseMean / candMean : null);
    }

    public object QueryBuildComparison(string resultId, string? scenarioFilter = null, bool onlyChanged = false, int limit = 50, string? cursor = null)
    {
        if (limit is < 1 or > 200) throw new LabException("resource_limit", "Field 'limit' must be in [1, 200].");
        var result = Record<BuildComparisonResult>(resultId, "build_comparison_result");
        IEnumerable<ScenarioComparisonRow> query = result.Rows;
        if (!string.IsNullOrEmpty(scenarioFilter))
            query = query.Where(r => MatchesGlobOrSubstring(r.ScenarioId, scenarioFilter));
        if (onlyChanged)
            query = query.Where(r => r.EffectClass is EffectClass.Improved or EffectClass.Regressed);
        var filtered = query.ToArray();
        int offset = string.IsNullOrWhiteSpace(cursor) ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        if (offset < 0 || offset > filtered.Length) throw new LabException("invalid_cursor", "Invalid pagination cursor.");
        var pageRows = filtered.Skip(offset).Take(limit).ToArray();
        string? nextCursor = offset + pageRows.Length < filtered.Length ? (offset + pageRows.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        return new
        {
            result_id = result.Id,
            mode = result.Mode,
            target_kind = result.TargetKind,
            baseline_identity = result.BaselineIdentity,
            candidate_identity = result.CandidateIdentity,
            reference_identity = result.ReferenceIdentity,
            completed_blocks = result.CompletedBlocks,
            scenario_count = result.ScenarioCount,
            matched_rows = filtered.Length,
            improved_count = result.ImprovedCount,
            regressed_count = result.RegressedCount,
            equivalent_count = result.EquivalentCount,
            inconclusive_count = result.InconclusiveCount,
            promotion_eligible = result.PromotionEligible,
            benchmark_quality = result.BenchmarkQuality,
            quiet_gate = result.QuietGate,
            artifact_id = result.ArtifactId,
            rows = pageRows,
            truncated = nextCursor is not null,
            next_cursor = nextCursor
        };
    }

    private ResolvedBuildTarget ResolveBuildTarget(BuildTargetSpec spec, string defaultLabel)
    {
        string label = string.IsNullOrWhiteSpace(spec.Label) ? defaultLabel : spec.Label.Trim();
        bool forceCli = spec.CommandArgs is not null || spec.OutputFormat is not null || spec.OutputRegex is not null;

        if (!string.IsNullOrWhiteSpace(spec.BuildId))
        {
            var nb = Record<NormalBuild>(spec.BuildId, "normal_build");
            return new ResolvedBuildTarget(label, forceCli ? "cli" : "harness",
                $"normal_build:{nb.Id}:{nb.ContentHash[..12]}", nb, null, spec.WorkingDirectory,
                true, spec.Variant, spec.CommandArgs, spec.Environment, spec.OutputFormat, spec.OutputRegex);
        }

        string? entryPath = null;
        if (!string.IsNullOrWhiteSpace(spec.ExecutablePath))
        {
            if (!Path.IsPathFullyQualified(spec.ExecutablePath) || !File.Exists(spec.ExecutablePath))
                throw new LabException("invalid_path", $"{label}.executable_path must be an existing fully qualified file.");
            entryPath = Path.GetFullPath(spec.ExecutablePath);
        }
        else if (!string.IsNullOrWhiteSpace(spec.Directory))
        {
            if (!Path.IsPathFullyQualified(spec.Directory) || !Directory.Exists(spec.Directory))
                throw new LabException("invalid_path", $"{label}.directory must be an existing fully qualified directory.");
            string dir = Path.GetFullPath(spec.Directory);
            if (!string.IsNullOrWhiteSpace(spec.EntryAssembly))
            {
                entryPath = Path.Combine(dir, spec.EntryAssembly);
                if (!File.Exists(entryPath))
                    throw new LabException("invalid_path", $"{label}.entry_assembly '{spec.EntryAssembly}' not found in '{dir}'.");
            }
            else
            {
                var configs = Directory.GetFiles(dir, "*.runtimeconfig.json", SearchOption.TopDirectoryOnly);
                var candidates = configs
                    .Select(c => c[..^".runtimeconfig.json".Length] + ".dll")
                    .Where(File.Exists)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (candidates.Length == 1)
                    entryPath = candidates[0];
                else if (candidates.Length == 0)
                    throw new LabException("invalid_build", $"No managed .dll with adjacent .runtimeconfig.json found in '{dir}'. Specify executable_path or entry_assembly.");
                else
                    throw new LabException("invalid_build", $"Multiple managed entry assemblies found in '{dir}': {string.Join(", ", candidates.Select(Path.GetFileName))}. Specify entry_assembly or executable_path.");
            }
        }
        else
        {
            throw new LabException("invalid_request", $"Target '{label}' must specify one of build_id, directory, or executable_path.");
        }

        if (spec.WorkingDirectory is not null && (!Path.IsPathFullyQualified(spec.WorkingDirectory) || !Directory.Exists(spec.WorkingDirectory)))
            throw new LabException("invalid_path", $"{label}.working_directory must be an existing fully qualified directory.");

        bool isManagedDll = entryPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(Path.ChangeExtension(entryPath, ".runtimeconfig.json"));
        string kind = (forceCli || !isManagedDll) ? "cli" : "harness";
        string hash = ComputeBuildIdentityHash(entryPath);
        string identity = $"{Path.GetFileName(entryPath)}@{hash[..12]} ({entryPath})";
        string workDir = spec.WorkingDirectory ?? Path.GetDirectoryName(entryPath)!;

        return new ResolvedBuildTarget(label, kind, identity, null, entryPath, workDir, isManagedDll,
            spec.Variant, spec.CommandArgs, spec.Environment, spec.OutputFormat, spec.OutputRegex);
    }

    private static string ComputeBuildIdentityHash(string entryPath)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] entryBytes = File.ReadAllBytes(entryPath);
        sha.AppendData(entryBytes);
        string dir = Path.GetDirectoryName(entryPath)!;
        // Include sizes + names of adjacent managed DLLs (bounded) for reproducible build provenance.
        foreach (string dll in Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase).Take(64))
        {
            var info = new FileInfo(dll);
            sha.AppendData(Encoding.UTF8.GetBytes($"{Path.GetFileName(dll)}:{info.Length}:{info.LastWriteTimeUtc.Ticks}|"));
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static IReadOnlyList<ScenarioDescriptor> FilterScenarios(
        IReadOnlyList<ScenarioDescriptor> scenarios, string? scenarioFilter, IReadOnlyList<string>? scenarioIds)
    {
        IEnumerable<ScenarioDescriptor> q = scenarios;
        if (scenarioIds is { Count: > 0 })
        {
            var wanted = new HashSet<string>(scenarioIds, StringComparer.Ordinal);
            q = q.Where(s => wanted.Contains(s.Id));
        }
        if (!string.IsNullOrWhiteSpace(scenarioFilter))
        {
            q = q.Where(s => MatchesGlobOrSubstring(s.Id, scenarioFilter));
        }
        return q.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
    }

    internal static bool MatchesGlobOrSubstring(string value, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return true;
        if (!pattern.Contains('*') && !pattern.Contains('?'))
            return value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(value, regexPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    }

    private async Task<IReadOnlyList<ScenarioDescriptor>> DiscoverHarnessBuildScenariosAsync(
        string workKey, ResolvedBuildTarget target, CancellationToken cancellation)
    {
        string? stagedDir = null;
        try
        {
            string entryPath;
            string workDir;
            if (target.NormalBuild is not null)
            {
                stagedDir = await StageBuildAsync(target.NormalBuild, Wire.Id("cmp-disc"), cancellation);
                entryPath = Path.Combine(stagedDir, target.NormalBuild.EntryAssembly);
                workDir = target.WorkingDirectory ?? stagedDir;
            }
            else
            {
                entryPath = target.EntryPath!;
                workDir = target.WorkingDirectory!;
            }
            var (start, _, tempDir) = CreateOwnedHarnessStartInfo(entryPath, workDir, target.Environment, multiScenario: false, workKey);
            using var process = new Process { StartInfo = start };
            using var outputCancel = new CancellationTokenSource();
            Task? stdoutDrain = null, stderrDrain = null;
            bool started = false;
            try
            {
                if (!process.Start()) throw new LabException("process_start_failed", "Build discovery harness process could not start.");
                started = true;
                stderrDrain = DrainOutputAsync(process.StandardError, outputCancel.Token);
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                startup.CancelAfter(TimeSpan.FromSeconds(15));
                var ready = Wire.Deserialize<TargetIdentity>(await BoundedLineAsync(process.StandardOutput, startup.Token));
                stdoutDrain = DrainOutputAsync(process.StandardOutput, outputCancel.Token);
                var handshake = await harness.HandshakeAsync(ready, startup.Token);
                await process.StandardInput.WriteLineAsync("shutdown");
                process.StandardInput.Close();
                await process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                return handshake.Scenarios;
            }
            finally
            {
                try { if (started && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                outputCancel.Cancel();
                foreach (var t in new[] { stdoutDrain, stderrDrain })
                    if (t is not null) { try { await t; } catch (Exception e) when (e is OperationCanceledException or IOException or LabException) { } }
                if (Directory.Exists(tempDir)) await OwnedDirectoryCleanup.DeleteAsync(Catalog.Root, tempDir);
            }
        }
        finally
        {
            if (stagedDir is not null) await RemoveOwnedLaunchDirectoryAsync(stagedDir);
        }
    }

    private async Task<(Dictionary<string, ScenarioBlockObservation> Observations, List<Measurement> Measurements)>
        RunHarnessBuildArmAsync(
            string operationId, int block, int attempt, string armLabel, ResolvedBuildTarget target,
            IReadOnlyList<ScenarioDescriptor> scenarios, int operationsPerRun, int warmupBatches,
            WarmupPolicy warmupPolicy, ulong? affinityMask, int maximumDurationSeconds,
            ParserMeasurementGate.Lease permit, CancellationToken cancellation)
    {
        var observations = new Dictionary<string, ScenarioBlockObservation>(StringComparer.Ordinal);
        var measurements = new List<Measurement>(scenarios.Count);
        string? stagedDir = null;
        try
        {
            string entryPath;
            string workDir;
            if (target.NormalBuild is not null)
            {
                stagedDir = await StageBuildAsync(target.NormalBuild, Wire.Id("cmp-arm"), cancellation);
                entryPath = Path.Combine(stagedDir, target.NormalBuild.EntryAssembly);
                workDir = target.WorkingDirectory ?? stagedDir;
            }
            else
            {
                entryPath = target.EntryPath!;
                workDir = target.WorkingDirectory!;
            }

            // Batch non-FreshProcess scenarios into one process per arm per block; launch fresh processes for FreshProcess scenarios.
            var batchable = scenarios.Where(s => s.ResetLevel != ResetLevel.FreshProcess).ToArray();
            var freshOnly = scenarios.Where(s => s.ResetLevel == ResetLevel.FreshProcess).ToArray();

            if (batchable.Length > 0)
            {
                await ExecuteHarnessProcessBatchAsync(operationId, block, attempt, armLabel, entryPath, workDir, target,
                    batchable, operationsPerRun, warmupBatches, warmupPolicy, affinityMask, maximumDurationSeconds,
                    permit, observations, measurements, cancellation);
            }
            foreach (var fresh in freshOnly)
            {
                await ExecuteHarnessProcessBatchAsync(operationId, block, attempt, armLabel, entryPath, workDir, target,
                    [fresh], operationsPerRun, warmupBatches, warmupPolicy, affinityMask, maximumDurationSeconds,
                    permit, observations, measurements, cancellation);
            }
            return (observations, measurements);
        }
        finally
        {
            if (stagedDir is not null) await RemoveOwnedLaunchDirectoryAsync(stagedDir);
        }
    }

    private async Task ExecuteHarnessProcessBatchAsync(
        string operationId, int block, int attempt, string armLabel,
        string entryPath, string workDir, ResolvedBuildTarget target,
        IReadOnlyList<ScenarioDescriptor> scenarios, int operationsPerRun, int warmupBatches,
        WarmupPolicy warmupPolicy, ulong? affinityMask, int maximumDurationSeconds,
        ParserMeasurementGate.Lease permit,
        Dictionary<string, ScenarioBlockObservation> observations, List<Measurement> measurements,
        CancellationToken cancellation)
    {
        var (start, _, tempDir) = CreateOwnedHarnessStartInfo(entryPath, workDir, target.Environment,
            multiScenario: scenarios.Count > 1, $"{operationId}-b{block}-a{attempt}-{armLabel}");
        using var process = new Process { StartInfo = start };
        using var outputCancel = new CancellationTokenSource();
        Task? stdoutDrain = null, stderrDrain = null;
        bool started = false;
        try
        {
            if (!process.Start()) throw new LabException("process_start_failed", $"Owned harness process for '{armLabel}' could not start.");
            started = true;
            CpuTopology.TryApplyProcessAffinity(process, affinityMask);
            stderrDrain = DrainOutputAsync(process.StandardError, outputCancel.Token);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            var ready = Wire.Deserialize<TargetIdentity>(await BoundedLineAsync(process.StandardOutput, startup.Token));
            stdoutDrain = DrainOutputAsync(process.StandardOutput, outputCancel.Token);
            var handshake = await harness.HandshakeAsync(ready, startup.Token);

            foreach (var s in scenarios)
            {
                var matched = handshake.Scenarios.SingleOrDefault(x => x.Id == s.Id);
                if (matched is null) continue;
                string chosenVariant = !string.IsNullOrWhiteSpace(target.Variant) && matched.Variants.Contains(target.Variant)
                    ? target.Variant
                    : matched.Variants.Contains(armLabel)
                        ? armLabel
                        : matched.Variants[0];

                var req = new Tedd.DotNetLab.Contracts.RunRequest(
                    operationId, Wire.Id("cmp-run"), $"{operationId}-block-{block}", matched.Id, chosenVariant,
                    operationsPerRun, warmupBatches, true, !matched.IsAsync, 0, ready,
                    DateTimeOffset.UtcNow.AddSeconds(maximumDurationSeconds),
                    ProcessorAffinityMask: affinityMask,
                    WarmupPolicy: warmupPolicy);
                var m = await ExecuteMeasuredAsync(req, cancellation, permit);
                if (!m.Correct || !m.Quiescent)
                    throw new LabException("scenario_failed", $"Scenario '{matched.Id}' ({armLabel}) failed: {m.Failure ?? "correctness/quiescence failed"}.");
                measurements.Add(m);

                double? cyclesPerOp = m.Telemetry?.ThreadCpuCycles is long cyc && m.CompletedOperations > 0
                    ? (double)cyc / m.CompletedOperations : null;
                double allocBytesPerOp = (double)(m.ThreadAllocationBytes ?? m.ProcessAllocationBytes) / Math.Max(1L, m.CompletedOperations);
                observations[matched.Id] = new ScenarioBlockObservation(m.NanosecondsPerOperation, cyclesPerOp, allocBytesPerOp, null);
            }

            await process.StandardInput.WriteLineAsync("shutdown");
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        }
        finally
        {
            try { if (started && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            outputCancel.Cancel();
            foreach (var t in new[] { stdoutDrain, stderrDrain })
                if (t is not null) { try { await t; } catch (Exception e) when (e is OperationCanceledException or IOException or LabException) { } }
            if (Directory.Exists(tempDir)) await OwnedDirectoryCleanup.DeleteAsync(Catalog.Root, tempDir);
        }
    }

    private async Task<Dictionary<string, ScenarioBlockObservation>> RunCliBuildArmAsync(
        ResolvedBuildTarget target, string? scenarioFilter, IReadOnlyList<string>? scenarioIds,
        ulong? affinityMask, CancellationToken cancellation)
    {
        string? stagedDir = null;
        try
        {
            string entryPath;
            string workDir;
            if (target.NormalBuild is not null)
            {
                stagedDir = await StageBuildAsync(target.NormalBuild, Wire.Id("cmp-cli"), cancellation);
                entryPath = Path.Combine(stagedDir, target.NormalBuild.EntryAssembly);
                workDir = target.WorkingDirectory ?? stagedDir;
            }
            else
            {
                entryPath = target.EntryPath!;
                workDir = target.WorkingDirectory!;
            }

            ProcessStartInfo start;
            if (target.IsManagedDll)
            {
                string configPath = Path.ChangeExtension(entryPath, ".runtimeconfig.json");
                var (runtimeVersion, rollForward) = ReadRuntimeConfig(configPath);
                start = RuntimeSupport.StartInfo(runtimeVersion, rollForward, out _);
                start.ArgumentList.Add(entryPath);
            }
            else
            {
                start = new ProcessStartInfo(entryPath) { UseShellExecute = false };
            }
            start.WorkingDirectory = workDir;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            if (target.CommandArgs is not null)
            {
                foreach (string arg in target.CommandArgs)
                {
                    string expanded = !string.IsNullOrEmpty(scenarioFilter) ? arg.Replace("{scenario}", scenarioFilter, StringComparison.Ordinal) : arg;
                    start.ArgumentList.Add(expanded);
                }
            }
            if (target.Environment is not null)
            {
                foreach (var kv in target.Environment)
                    start.Environment[kv.Key] = kv.Value;
            }
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["CORECLR_ENABLE_PROFILING"] = "0";
            start.Environment["DOTNET_ENABLE_PROFILING"] = "0";

            using var process = new Process { StartInfo = start };
            var stdoutBuf = new StringBuilder();
            var stderrBuf = new StringBuilder();
            using var outputCancel = new CancellationTokenSource();
            Task? stdoutDrain = null, stderrDrain = null;
            bool started = false;
            try
            {
                if (!process.Start()) throw new LabException("process_start_failed", $"CLI benchmark process '{target.Label}' could not start.");
                started = true;
                CpuTopology.TryApplyProcessAffinity(process, affinityMask);
                stdoutDrain = DrainCaptureAsync(process.StandardOutput, stdoutBuf, outputCancel.Token);
                stderrDrain = DrainCaptureAsync(process.StandardError, stderrBuf, outputCancel.Token);
                await process.WaitForExitAsync(cancellation);
                await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (process.ExitCode != 0)
                {
                    string tail = stderrBuf.Length > 512 ? stderrBuf.ToString()[^512..] : stderrBuf.ToString();
                    throw new LabException("scenario_failed", $"CLI benchmark '{target.Label}' exited with code {process.ExitCode}: {tail.Trim()}");
                }
            }
            finally
            {
                try { if (started && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                outputCancel.Cancel();
                foreach (var t in new[] { stdoutDrain, stderrDrain })
                    if (t is not null) { try { await t; } catch (Exception e) when (e is OperationCanceledException or IOException or LabException) { } }
            }

            var parsed = CliBenchmarkParser.Parse(stdoutBuf.ToString(), target.OutputFormat, target.OutputRegex);
            if (parsed.Count == 0)
                throw new LabException("invalid_measurement", $"Could not parse any scenario measurements from '{target.Label}' stdout (format={target.OutputFormat ?? "auto"}).");

            var wantedSet = scenarioIds is { Count: > 0 } ? new HashSet<string>(scenarioIds, StringComparer.Ordinal) : null;
            var dict = new Dictionary<string, ScenarioBlockObservation>(StringComparer.Ordinal);
            foreach (var sample in parsed)
            {
                if (wantedSet is not null && !wantedSet.Contains(sample.ScenarioId)) continue;
                if (!string.IsNullOrWhiteSpace(scenarioFilter) && !MatchesGlobOrSubstring(sample.ScenarioId, scenarioFilter)) continue;
                dict[sample.ScenarioId] = new ScenarioBlockObservation(sample.MeanNsPerOp, sample.CyclesPerOp, sample.AllocatedBytesPerOp, sample.ReferenceMeanNsPerOp);
            }
            return dict;
        }
        finally
        {
            if (stagedDir is not null) await RemoveOwnedLaunchDirectoryAsync(stagedDir);
        }
    }

    private (ProcessStartInfo Start, string ResolvedRuntime, string TempDir) CreateOwnedHarnessStartInfo(
        string entryPath, string workDir, IReadOnlyDictionary<string, string>? extraEnv, bool multiScenario, string workKey)
    {
        string configPath = Path.ChangeExtension(entryPath, ".runtimeconfig.json");
        var (runtimeVersion, rollForward) = ReadRuntimeConfig(configPath);
        var start = RuntimeSupport.StartInfo(runtimeVersion, rollForward, out string resolvedRuntime);
        start.WorkingDirectory = workDir;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.ArgumentList.Add(entryPath);
        start.ArgumentList.Add("--harness");
        start.ArgumentList.Add(Catalog.Root);
        start.Environment.Clear();
        foreach (string envKey in new[] { "SystemRoot", "WINDIR", "ComSpec", "PATH", "DOTNET_ROLL_FORWARD", "DOTNET_ROLL_FORWARD_TO_PRERELEASE" })
            if (Environment.GetEnvironmentVariable(envKey) is { } val) start.Environment[envKey] = val;
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv) start.Environment[kv.Key] = kv.Value;
        }
        string tempDir = Path.Combine(Catalog.Root, "incoming", workKey + "-tmp");
        Directory.CreateDirectory(tempDir);
        start.Environment["TEMP"] = tempDir;
        start.Environment["TMP"] = tempDir;
        if (OperatingSystem.IsLinux())
        {
            string ipc = Path.GetFullPath(Path.GetTempPath());
            if (Encoding.UTF8.GetByteCount(ipc) <= 48) start.Environment["TMPDIR"] = ipc;
        }
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["CORECLR_ENABLE_PROFILING"] = "0";
        start.Environment["DOTNET_ENABLE_PROFILING"] = "0";
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        if (multiScenario) start.Environment["DOTNETLAB_OWNED_MULTI_SCENARIO"] = "1";
        return (start, resolvedRuntime, tempDir);
    }
}

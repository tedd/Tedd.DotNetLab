using System.Text.Json;
using Tedd.DotNetLab.Analysis.Statistics;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Harness;

namespace Tedd.DotNetLab.Application;

public sealed partial class LabService
{
    public async Task<Operation> StartScreenAsync(
        string idempotencyKey,
        string? targetId = null,
        int? processId = null,
        string? scenarioId = null,
        string baselineVariant = "baseline",
        string candidateVariant = "candidate",
        BuildTargetSpec? baseline = null,
        BuildTargetSpec? candidate = null,
        BuildTargetSpec? reference = null,
        string? scenarioFilter = null,
        IReadOnlyList<string>? scenarioIds = null,
        int blocks = 5,
        int? operationsPerRun = null,
        int warmupBatches = 3,
        ulong seed = 42,
        int maximumDurationSeconds = 120,
        BenchmarkLoadMode expectedLoad = BenchmarkLoadMode.Quiet,
        bool allowConcurrent = false,
        QuietGatePolicy? quietGate = null,
        WarmupPolicy? warmupPolicy = null,
        string? repository = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new LabException("invalid_request", "Field 'idempotency_key' must be 1..128 characters.");
        ValidateLoadMode(expectedLoad, allowConcurrent);
        if (blocks is < 2 or > 25)
            throw new LabException("invalid_plan", "Field 'blocks' for screen must be in [2, 25].");
        if (operationsPerRun is < 1 or > 100_000_000)
            throw new LabException("invalid_plan", "Field 'operations_per_run' must be in [1, 100000000].");
        if (warmupBatches is < 0 or > 1000)
            throw new LabException("invalid_plan", "Field 'warmup_batches' must be in [0, 1000].");
        if (maximumDurationSeconds < 5 || maximumDurationSeconds > Math.Min(300, Limits.MaximumDurationSeconds))
            throw new LabException("invalid_plan", $"Field 'maximum_duration_seconds' must be in [5, {Math.Min(300, Limits.MaximumDurationSeconds)}].");

        bool isTwoBuilds = baseline is not null || candidate is not null;
        bool isLiveTarget = targetId is not null || processId is not null;
        if (isTwoBuilds == isLiveTarget)
            throw new LabException("invalid_request", "Provide either (target_id or process_id + scenario_id) for live screening OR (baseline + candidate) for two-build screening.");

        var effectiveGate = quietGate ?? (expectedLoad == BenchmarkLoadMode.Quiet
            ? new QuietGatePolicy(Enabled: true, AffinityMode: CpuAffinityMode.SingleCcdPhysical, MaxWaitSeconds: 8, MaxRetriesPerBlock: 2)
            : new QuietGatePolicy(Enabled: false));
        effectiveGate.Validate();

        var effectiveWarmup = warmupPolicy ?? new WarmupPolicy(
            Mode: WarmupMode.AutoSettle,
            MinimumWarmupMilliseconds: 200,
            MaximumWarmupMilliseconds: 3000,
            MinimumWarmupBatches: Math.Max(3, warmupBatches),
            MaximumWarmupBatches: 40,
            SettleQuietBatches: 2,
            ConvergenceTolerance: 0.05,
            RequireJitQuiescence: true);
        effectiveWarmup.Validate();

        string? normalizedRepo = NormalizeRepository(repository) ?? DefaultRepository;

        if (isTwoBuilds)
        {
            if (baseline is null || candidate is null)
                throw new LabException("invalid_request", "Two-build screen requires both 'baseline' and 'candidate'.");
            string requestHash = Wire.Hash(new { baseline, candidate, reference, scenarioFilter, scenarioIds, blocks, operationsPerRun, warmupBatches, seed, maximumDurationSeconds, expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup, normalizedRepo });
            string scopeId = "screen-" + Wire.Hash(new { requestHash, idempotencyKey })[..24];
            var leaseTarget = new TargetIdentity(scopeId, 0, 0, scopeId, RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);
            return Start("screen", leaseTarget, idempotencyKey, requestHash, async (op, token) =>
            {
                var cmp = await ExecuteBuildComparisonCoreAsync(op.Id, baseline, candidate, reference, BuildComparisonMode.Screen,
                    scenarioFilter, scenarioIds, blocks, operationsPerRun ?? 1000, warmupBatches, seed, maximumDurationSeconds,
                    expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup, normalizedRepo, token);
                Catalog.Put(cmp.Id, "build_comparison_result", cmp);
                var screen = new ScreenResult(
                    Wire.Id("screen"), op.Id, "two_builds", null, cmp.CompletedBlocks, operationsPerRun ?? 1000,
                    PromotionEligible: false, ComparisonResultId: cmp.Id, cmp.Rows, cmp.BenchmarkQuality, cmp.QuietGate,
                    cmp.ArtifactId, DateTimeOffset.UtcNow, normalizedRepo);
                Catalog.Put(screen.Id, "screen_result", screen);
                Catalog.Transition(op.Id, OperationState.Completed, screen.Id);
                return true;
            });
        }

        // Live two-variant screen
        if (string.IsNullOrWhiteSpace(scenarioId))
            throw new LabException("invalid_request", "Field 'scenario_id' is required for live target screening.");
        var resolvedTarget = ResolveTarget(targetId, processId);
        var handshake = await ScenariosAsync(resolvedTarget.Identity.Id, cancellation);
        var scenario = handshake.Scenarios.SingleOrDefault(s => s.Id == scenarioId)
            ?? throw new LabException("scenario_not_found", $"Scenario '{scenarioId}' is not registered on target '{handshake.Target.Id}'.");
        if (!scenario.Variants.Contains(baselineVariant) || !scenario.Variants.Contains(candidateVariant))
            throw new LabException("invalid_plan", $"Scenario '{scenarioId}' must register both baseline_variant ('{baselineVariant}') and candidate_variant ('{candidateVariant}'). Available: {string.Join(", ", scenario.Variants)}.");
        if (baselineVariant == candidateVariant)
            throw new LabException("invalid_plan", "baseline_variant and candidate_variant must differ.");

        string liveHash = Wire.Hash(new
        {
            target = handshake.Target.Id, epoch = handshake.Target.Epoch, scenarioId, baselineVariant, candidateVariant,
            blocks, operationsPerRun, warmupBatches, seed, maximumDurationSeconds, expectedLoad, allowConcurrent, effectiveGate, effectiveWarmup, normalizedRepo
        });

        return Start("screen", handshake.Target, idempotencyKey, liveHash, async (op, token) =>
        {
            using var permit = await AcquireCoordinatedMeasurementAsync(op.Id, "screen", expectedLoad, allowConcurrent, token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(maximumDurationSeconds));

            ulong? affinityMask = effectiveGate.AffinityMode != CpuAffinityMode.None
                ? CpuTopology.Current.ResolveMask(effectiveGate.AffinityMode, effectiveGate.AffinityMask)
                : null;
            bool gateActive = effectiveGate.Enabled && expectedLoad == BenchmarkLoadMode.Quiet;
            var gateTracker = new QuietGateTracker(gateActive ? effectiveGate : null, affinityMask);
            var noiseCapture = BeginHostNoiseCapture(handshake.Target.ProcessId);

            int effOps = operationsPerRun ?? await CalibrateScreenOperationsAsync(op.Id, handshake.Target, scenario, baselineVariant, affinityMask, permit, deadline.Token);

            var random = new DeterministicRandom(seed);
            var baselineMeasurements = new List<Measurement>(blocks);
            var candidateMeasurements = new List<Measurement>(blocks);
            var allMeasurements = new List<Measurement>(blocks * 2);

            for (int block = 0; block < blocks; block++)
            {
                var order = random.Shuffle(new[] { baselineVariant, candidateVariant });
                int attempt = 0;
                while (true)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (gateActive)
                        await gateTracker.WaitUntilQuietAsync(hostNoiseMonitor, handshake.Target.ProcessId, deadline.Token);
                    var blockProbe = gateActive ? hostNoiseMonitor.BeginBlockProbe(handshake.Target.ProcessId, affinityMask) : null;
                    Measurement? mBase = null, mCand = null;
                    foreach (string variant in order)
                    {
                        var req = new Tedd.DotNetLab.Contracts.RunRequest(
                            op.Id, Wire.Id("screen-run"), $"{op.Id}-block-{block}", scenario.Id, variant,
                            effOps, warmupBatches, true, !scenario.IsAsync, handshake.Target.Epoch, handshake.Target,
                            DateTimeOffset.UtcNow.AddSeconds(maximumDurationSeconds),
                            ProcessorAffinityMask: affinityMask,
                            WarmupPolicy: effectiveWarmup);
                        var m = await ExecuteMeasuredAsync(req, deadline.Token, permit);
                        if (!m.Correct || !m.Quiescent)
                            throw new LabException("scenario_failed", $"Screen run failed for variant '{variant}': {m.Failure ?? "validation failed"}.");
                        if (variant == baselineVariant) mBase = m; else mCand = m;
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
                    baselineMeasurements.Add(mBase!);
                    candidateMeasurements.Add(mCand!);
                    allMeasurements.Add(mBase!);
                    allMeasurements.Add(mCand!);
                    break;
                }
            }

            double[] baseNs = baselineMeasurements.Select(m => m.NanosecondsPerOperation).ToArray();
            double[] candNs = candidateMeasurements.Select(m => m.NanosecondsPerOperation).ToArray();
            var costPairs = baselineMeasurements.Zip(candidateMeasurements)
                .Select((p, i) => new CostPair($"{op.Id}-b{i}", $"{op.Id}-b{i}", p.First.NanosecondsPerOperation, p.Second.NanosecondsPerOperation, p.First.RunId, p.Second.RunId))
                .ToArray();
            var pairMeasurements = baselineMeasurements.Zip(candidateMeasurements).Select(p => (p.First, p.Second)).ToArray();
            var cmp = ComputePairedComparison(costPairs, new AnalysisPolicy(), independent: false, freshConfirmation: false);
            var (cycleSummary, zeroOverlap) = SummarizeCyclesAndOverlap(costPairs, pairMeasurements);

            double baseMean = baseNs.Average();
            double candMean = candNs.Average();
            double baseAlloc = baselineMeasurements.Average(m => (double)(m.ThreadAllocationBytes ?? m.ProcessAllocationBytes) / Math.Max(1L, m.CompletedOperations));
            double candAlloc = candidateMeasurements.Average(m => (double)(m.ThreadAllocationBytes ?? m.ProcessAllocationBytes) / Math.Max(1L, m.CompletedOperations));

            var row = new ScenarioComparisonRow(
                scenario.Id, cmp.EffectClass, cmp.Quality, cmp.IndependentBlocks,
                Math.Round(baseMean, 3), Math.Round(candMean, 3),
                cmp.Ratio is double r ? Math.Round(r, 5) : null,
                cmp.ChangePercent is double ch ? Math.Round(ch, 3) : null,
                candMean > 0 ? Math.Round(baseMean / candMean, 4) : null,
                cmp.DifferenceP, cmp.DifferenceIntervalRatio,
                zeroOverlap ?? false, cycleSummary,
                Math.Round(baseAlloc, 3), Math.Round(candAlloc, 3), Math.Round(candAlloc - baseAlloc, 3),
                null, null, null, cmp.ReasonCodes);

            string screenId = Wire.Id("screen");
            var gateEvidence = (gateActive || affinityMask is > 0) ? gateTracker.BuildEvidence() : null;
            var qualitySummary = FinalizeBenchmarkQuality(op.Id, screenId, "screen", expectedLoad, permit, noiseCapture,
                BenchmarkQualityEvaluator.ComputeTimingMetrics(allMeasurements), quietGate: gateEvidence);
            if (qualitySummary is not null)
                qualitySummary = BenchmarkQualityEvaluator.AnnotateEffectResolution(qualitySummary, cmp);

            var artifact = await Artifacts.WriteJsonAsync(op.Id, new
            {
                screen_id = screenId,
                scenario_id = scenario.Id,
                baseline_variant = baselineVariant,
                candidate_variant = candidateVariant,
                operations_per_run = effOps,
                baseline = baselineMeasurements,
                candidate = candidateMeasurements,
                row
            }, "screen-result/v1");
            Upsert(artifact.Id, "artifact", artifact);
            Catalog.Pin(artifact.Id, "screen");

            var result = new ScreenResult(
                screenId, op.Id, "live_target", scenario.Id, blocks, effOps,
                PromotionEligible: false, ComparisonResultId: null, [row],
                qualitySummary, gateEvidence, artifact.Id, DateTimeOffset.UtcNow, normalizedRepo);
            Catalog.Put(result.Id, "screen_result", result);
            Catalog.Transition(op.Id, OperationState.Completed, result.Id);
            return true;
        });
    }

    private async Task<int> CalibrateScreenOperationsAsync(
        string operationId, TargetIdentity target, ScenarioDescriptor scenario, string variant,
        ulong? affinityMask, ParserMeasurementGate.Lease permit, CancellationToken cancellation)
    {
        int ops = 16;
        const double targetMs = 20.0;
        for (int step = 0; step < 8; step++)
        {
            var req = new Tedd.DotNetLab.Contracts.RunRequest(
                operationId, Wire.Id("screen-cal"), $"{operationId}-cal-{step}", scenario.Id, variant,
                ops, 1, true, !scenario.IsAsync, target.Epoch, target, DateTimeOffset.UtcNow.AddSeconds(15),
                ProcessorAffinityMask: affinityMask);
            var m = await ExecuteMeasuredAsync(req, cancellation, permit);
            double elapsedMs = m.ElapsedNanoseconds / 1_000_000.0;
            if (elapsedMs >= targetMs || ops >= 10_000_000)
                return ops;
            if (elapsedMs <= 0.01)
                ops = Math.Min(10_000_000, ops * 16);
            else
            {
                double scale = Math.Clamp(targetMs / elapsedMs, 2.0, 16.0);
                ops = Math.Min(10_000_000, Math.Max(ops * 2, (int)Math.Round(ops * scale)));
            }
        }
        return ops;
    }
}

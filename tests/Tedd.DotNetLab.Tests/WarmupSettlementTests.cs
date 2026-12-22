using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Harness;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class WarmupSettlementTests
{
    private static readonly TargetIdentity TestTarget = new("test-warmup", 1, 1, "test-warmup", "10.0.12", "X64");

    private sealed class SteadyWorkScenario : ISynchronousScenario
    {
        private long acc;
        public ScenarioDescriptor Describe() => new("steady-warmup", "1", "hash-w", ResetLevel.LogicalState, ThreadAffinity.Any, false, "ops", ["baseline", "candidate"]);
        public void Prepare(ScenarioContext c) { }
        public void Reset(ResetContext c) => acc = 0;
        public long ExecuteBatch(int operations)
        {
            long sum = 0;
            for (int i = 0; i < operations; i++)
                sum += (i * 31L) ^ (i >> 3);
            acc += sum;
            return operations;
        }
        public ValidationResult Validate() => new(acc != 0);
        public void Cleanup() { }
    }

    [Fact, Case("UT-WARMUP-SETTLE-001", "FR-WARMUP-SETTLE", "M1", "Unit")]
    public async Task ScenarioRunner_AutoSettleWarmupAndAffinityMask_RecordsWarmupSettlementEvidence()
    {
        var registry = new ScenarioRegistry();
        var scenario = new SteadyWorkScenario();
        registry.Register(scenario);
        var runner = new ScenarioRunner(registry, TestTarget, "ws");

        var warmupPolicy = new WarmupPolicy(
            Mode: WarmupMode.AutoSettle,
            MinimumWarmupMilliseconds: 120,
            MaximumWarmupMilliseconds: 3000,
            MinimumWarmupBatches: 4,
            MaximumWarmupBatches: 80,
            SettleQuietBatches: 2,
            ConvergenceTolerance: 0.25,
            RequireJitQuiescence: true);

        var req = new RunRequest("exec-w", "run-w", "block-w", scenario.Describe().Id, "baseline",
            20_000, 1, true, true, 0, TestTarget, DateTimeOffset.UtcNow.AddMinutes(2),
            ProcessorAffinityMask: 1UL, WarmupPolicy: warmupPolicy);

        var m = await runner.ExecuteAsync(req, CancellationToken.None);
        Assert.True(m.Correct);
        Assert.NotNull(m.WarmupSettlement);
        Assert.True(m.WarmupSettlement!.BatchesExecuted >= 4);
        Assert.True(m.WarmupSettlement.WarmupElapsedMilliseconds >= 100.0);
        Assert.True(m.WarmupSettlement.JitMethodsCompiled >= 0);
    }

    [Fact, Case("UT-WARMUP-LIVE-001", "FR-WARMUP-SETTLE", "M1", "Unit")]
    public async Task LiveBenchmarkRunner_RecordsWarmupSettlementWhenEnabled()
    {
        var registry = new ScenarioRegistry();
        var scenario = new SteadyWorkScenario();
        registry.Register(scenario);
        var runner = new ScenarioRunner(registry, TestTarget, "ws");

        var policy = new LiveBenchmarkPolicy(
            OperationsPerIteration: 10_000,
            MeasurementIterations: 6,
            MinimumWarmupIterations: 6,
            MaximumWarmupIterations: 25,
            WarmupTolerance: 0.25,
            MinimumWarmupMilliseconds: 80,
            RequireJitQuiescence: true);

        var req = new RunRequest("exec-l", "run-l", "block-l", scenario.Describe().Id, "baseline",
            10_000, 0, true, true, 0, TestTarget, DateTimeOffset.UtcNow.AddMinutes(2),
            ProcessorAffinityMask: 1UL);

        var session = await runner.BenchmarkAsync(req, policy, CancellationToken.None);
        Assert.True(session.Correct);
        Assert.NotNull(session.WarmupSettlement);
        Assert.True(session.WarmupSettlement!.BatchesExecuted >= 6);
        Assert.True(session.WarmupSettlement.WarmupElapsedMilliseconds >= 60.0);
    }
}

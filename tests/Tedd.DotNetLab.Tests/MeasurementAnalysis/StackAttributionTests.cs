using Tedd.DotNetLab.Analysis.Runtime;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests.MeasurementAnalysis;

public sealed class StackAttributionTests
{
    private static SampleFrame Managed(string id) => new(id, id, "app", "managed_rundown", 0x1000, 0x06000001);

    [Fact, Case("UT-MET-STACK-RANK", "FR-023", "M1", "Unit")]
    public void HotspotsRankByInclusiveThenSelfCountsWithReproducibleTies()
    {
        var accumulator = new StackAccumulator();
        var root = Managed("root");
        accumulator.Add([Managed("b"), root]);
        accumulator.Add([Managed("a"), root]);
        accumulator.Add([Managed("c"), Managed("a"), root]);
        accumulator.Add([Managed("b"), root]);
        accumulator.Add([]);

        Assert.Collection(accumulator.Snapshot().Methods,
            row => AssertCounts(row, "root", 0, 4),
            row => AssertCounts(row, "b", 2, 2),
            row => AssertCounts(row, "a", 1, 2),
            row => AssertCounts(row, "c", 1, 1));

        var tied = new StackAccumulator();
        tied.Add([Managed("z")]);
        tied.Add([Managed("A")]);
        Assert.Equal(new[] { "A", "z" }, tied.Snapshot().Methods.Select(m => m.Frame.Id));

        static void AssertCounts(SampledMethod row, string id, int self, int inclusive)
        {
            Assert.Equal(id, row.Frame.Id);
            Assert.Equal(self, row.SelfCount);
            Assert.Equal(inclusive, row.InclusiveCount);
            Assert.Equal(self / 5d, row.SelfShare);
            Assert.Equal(inclusive / 5d, row.InclusiveShare);
        }
    }

    [Fact, Case("UT-MET-STACK-SYMBOLS", "FR-013,FR-023", "M1", "Unit")]
    public void SymbolCoverageUsesRetainedFrameOccurrencesAndSkipsClippedCallers()
    {
        var accumulator = new StackAccumulator(maximumDepth: 3);
        var leaf = Managed("leaf");
        var unknown = new SampleFrame("address", null, null, "unresolved", 0x2000);
        accumulator.Add([leaf, unknown, leaf, Managed("clipped")], truncatedInput: true);
        accumulator.Add([unknown], truncatedInput: true);
        accumulator.Add([]);

        var evidence = accumulator.Snapshot();
        Assert.Equal(2, evidence.TruncatedStacks);
        Assert.Equal(1, evidence.MissingStacks);
        Assert.Equal(4, evidence.FrameOccurrences);
        Assert.Equal(2, evidence.ResolvedFrameOccurrences);
        Assert.Equal(0.5, evidence.SymbolCoverage);
        Assert.DoesNotContain(evidence.Methods, method => method.Frame.Id == "clipped");
        Assert.Equal(1, evidence.Methods.Single(method => method.Frame.Id == "leaf").InclusiveCount);
    }

    [Theory, Case("UT-MET-STACK-IDENTITY", "FR-013,FR-023", "M1", "Unit")]
    [InlineData("other", "app", 0x06000001)]
    [InlineData("leaf", "other", 0x06000001)]
    [InlineData("leaf", "app", 0x06000002)]
    public void ConflictingNamesModulesOrTokensCannotMergeUnderOneIdentity(string name, string module, int token)
    {
        var accumulator = new StackAccumulator();
        var leaf = Managed("leaf");
        accumulator.Add([leaf]);
        var conflict = leaf with { Name = name, Module = module, MethodToken = token };
        Assert.Equal("invalid_stack", Assert.Throws<LabException>(() => accumulator.Add([conflict])).Code);
    }

    [Fact, Case("UT-MET-STACK-SNAPSHOT", "FR-023", "M1", "Unit")]
    public void SnapshotsKeepTheirOwnSampleCountsAndWarningsAfterFurtherCollection()
    {
        var accumulator = new StackAccumulator();
        var empty = accumulator.Snapshot();
        accumulator.Add([Managed("leaf")]);
        var first = accumulator.Snapshot();
        accumulator.Add([]);
        var latest = accumulator.Snapshot();

        Assert.Null(empty.SymbolCoverage);
        Assert.Empty(empty.Methods);
        Assert.Equal(1, Assert.Single(first.Methods).SelfShare);
        Assert.Empty(first.Warnings);
        Assert.Equal(0.5, Assert.Single(latest.Methods).SelfShare);
        Assert.Contains("sample_without_retained_stack", latest.Warnings);
    }
}

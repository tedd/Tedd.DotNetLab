using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class JitDisasmScorecardAndDiffTests
{
    private const string BaselineSampleDisasm = """
        Inlines into 06000010 [MyApp]MyApp.Engine:Process(byte[]):int
          [0 IL=0005 TR=000012 06000015] [below ALWAYS_INLINE size] MyApp.Engine:FastRead(byte[])
          [1 IL=0012 TR=000024 06000016] [FAILED: unprofitable inline] MyApp.Engine:ColdThrow()
        Budget: initialTime=100, finalTime=90
        ; Assembly listing for method MyApp.Engine:Process(byte[]):int (Tier0-Instrumented)
        ; Total bytes of code 240
        G_M000_IG01:
            sub rsp, 0x48
            ret

        Inlines into 06000010 [MyApp]MyApp.Engine:Process(byte[]):int
          [0 IL=0005 TR=000012 06000015] [below ALWAYS_INLINE size] MyApp.Engine:FastRead(byte[])
          [1 IL=0009 TR=000018 06000015] [below ALWAYS_INLINE size] MyApp.Engine:FastRead(byte[])
          [2 IL=0012 TR=000024 06000016] [FAILED: unprofitable inline] MyApp.Engine:ColdThrow()
        ; Assembly listing for method MyApp.Engine:Process(byte[]):int (Tier-1)
        ; Total bytes of code 128
        G_M000_IG01:
            push rbp
            sub rsp, 0x80
            mov ecx, 8
            rep stosq
        G_M000_IG02:
            movsxd rdx, eax
            vmovdqu ymm0, ymmword ptr [rcx+rdx]
            call CORINFO_HELP_RNGCHKFAIL
            call CORINFO_HELP_CHKCASTCLASS
            call [System.Object:GetType():System.Type:this]
            call qword ptr [rax+0x38]
            vzeroupper
            ret
        """;

    private const string CandidateSampleDisasm = """
        Inlines into 06000010 [MyApp]MyApp.Engine:Process(byte[]):int
          [0 IL=0005 TR=000012 06000015] [below ALWAYS_INLINE size] MyApp.Engine:FastRead(byte[])
          [1 IL=0014 TR=000030 06000020] [aggressive inline] MyApp.Engine:SimdKernel(byte[])
        ; Assembly listing for method MyApp.Engine:Process(byte[]):int (Tier1)
        ; Total bytes of code 96
        G_M000_IG01:
            sub rsp, 0x28
        G_M000_IG02:
            vmovdqu ymm0, ymmword ptr [rcx]
            vpcmpeqb ymm1, ymm0, ymm2
            vpmovmskb eax, ymm1
            ret
        """;

    [Fact, Case("UT-DISASM-SCORECARD-001", "FR-JIT-DISASM", "M1", "Unit")]
    public void JitDisasmParser_ExtractsFullScorecardInlinesAndNormalizedTierRank()
    {
        var parsed = JitDisasmParser.Parse(BaselineSampleDisasm);
        Assert.Equal(2, parsed.Count);

        Assert.True(JitDisasmParser.MatchesTierFilter("Tier-1", "Tier1"));
        Assert.True(JitDisasmParser.MatchesTierFilter("Tier1-OSR", "Tier1"));
        Assert.False(JitDisasmParser.MatchesTierFilter("Tier0-Instrumented", "Tier1"));

        var highest = JitDisasmParser.SelectHighestTierPerMethod(parsed);
        var tier1 = Assert.Single(highest);
        Assert.Equal("Tier-1", tier1.Tier);
        Assert.Equal(128, tier1.CodeSizeBytes);
        Assert.Equal(0x80, tier1.StackAllocBytes);
        Assert.Equal(64, tier1.PrologZeroingBytes); // 8 * 8 bytes from rep stosq
        Assert.Equal(1, tier1.BoundsCheckCount);
        Assert.Equal(1, tier1.CastHelperCount);
        Assert.Equal(1, tier1.GetTypeCallCount);
        Assert.Equal(1, tier1.SignExtendIndexCount);
        Assert.Equal(1, tier1.VzeroupperCount);
        Assert.Equal(1, tier1.IndirectCallCount);
        Assert.Equal(3, tier1.DirectCallCount); // RNGCHKFAIL, CHKCASTCLASS, Object:GetType
        Assert.NotNull(tier1.TopInlinedCallees);
        Assert.Contains("MyApp.Engine:FastRead(byte[]) (x2)", tier1.TopInlinedCallees!);
        Assert.DoesNotContain(tier1.TopInlinedCallees!, s => s.Contains("ColdThrow"));
    }

    [Fact, Case("UT-DISASM-DIFF-001", "FR-JIT-DISASM", "M1", "Unit")]
    public async Task DiffJitDisasm_AndOfflineScoreDisasmFile_ComputeDeltasAndFlags()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);

        // Score offline .dasm file
        string dasmPath = Path.Combine(workspace.Root, "sample.dasm");
        await File.WriteAllTextAsync(dasmPath, BaselineSampleDisasm);
        var scored = await service.ScoreDisasmFileAsync(dasmPath);
        Assert.NotNull(scored);

        // Seed baseline & candidate JitDisasmResult records and diff them
        var bMethods = JitDisasmParser.Parse(BaselineSampleDisasm);
        var cMethods = JitDisasmParser.Parse(CandidateSampleDisasm);
        var bRes = new JitDisasmResult("jit-base", "*Process*", "s", "baseline", "10.0.12", "X64", true, "art-b", bMethods.Count, bMethods, DateTimeOffset.UtcNow);
        var cRes = new JitDisasmResult("jit-cand", "*Process*", "s", "candidate", "10.0.12", "X64", true, "art-c", cMethods.Count, cMethods, DateTimeOffset.UtcNow);
        service.Catalog.Put(bRes.Id, "jit_disasm_result", bRes);
        service.Catalog.Put(cRes.Id, "jit_disasm_result", cRes);

        var diff = service.DiffJitDisasm(bRes.Id, cRes.Id);
        Assert.Equal(1, diff.MatchedMethods);
        Assert.Equal(1, diff.ImprovedMethods);
        Assert.Equal(0, diff.RegressedMethods);
        var row = Assert.Single(diff.Methods);
        Assert.Equal(-32, row.CodeSizeDelta); // 96 - 128
        Assert.Equal(-64, row.PrologZeroingDelta);
        Assert.Equal(-1, row.BoundsCheckDelta);
        Assert.Equal(-1, row.CastHelperDelta);
        Assert.Equal(-1, row.GetTypeCallDelta);
        Assert.Empty(row.RegressionFlags);
        Assert.Contains("MyApp.Engine:SimdKernel(byte[])", row.AddedInlinedCallees);

        // Reverse diff (candidate -> baseline) must flag regressions!
        var revDiff = service.DiffJitDisasm(cRes.Id, bRes.Id);
        Assert.Equal(1, revDiff.RegressedMethods);
        var revRow = Assert.Single(revDiff.Methods);
        Assert.Contains("code_size_grew", revRow.RegressionFlags);
        Assert.Contains("stack_frame_grew", revRow.RegressionFlags);
        Assert.Contains("prolog_zeroing_grew", revRow.RegressionFlags);
        Assert.Contains("bounds_checks_added", revRow.RegressionFlags);
        Assert.Contains("cast_helpers_added", revRow.RegressionFlags);
    }
}

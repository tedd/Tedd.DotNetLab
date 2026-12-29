using System.Runtime.InteropServices;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class Arm64SupportTests
{
    [Theory]
    [InlineData("linux", Architecture.Arm64, true)]
    [InlineData("linux", Architecture.X64, true)]
    [InlineData("windows", Architecture.X64, true)]
    [InlineData("windows", Architecture.Arm64, false)]
    [InlineData("linux", Architecture.X86, false)]
    [InlineData("macos", Architecture.Arm64, false)]
    public void RuntimeSupport_ArchitectureMatrixMatchesSupportedPlatforms(string os, Architecture arch, bool expected)
    {
        Assert.Equal(expected, RuntimeSupport.SupportsArchitecture(os, arch));
        Assert.Equal(expected, RuntimeSupport.SupportsArchitecture(os, arch.ToString()));
    }

    [Fact]
    public void JitDisasmParser_ParsesArm64DisassemblyMetrics()
    {
        const string disasm = """
            ; Assembly listing for method Demo.Bench:Sum(int[]):int (Tier1)
            ; Emitting BLENDED_CODE for generic ARM64 - Unix
            ; FullOpts code
            G_M000_IG01:
                    stp     fp, lr, [sp, #-0x20]!
                    mov     fp, sp
                    sub     sp, sp, #64
            G_M000_IG02:
                    ldr     x0, [sp, #0x10]
                    sxtw    x1, w1
                    ldr     q0, [x0]
                    fadd    v0.4s, v0.4s, v1.4s
                    bl      CORINFO_HELP_RNGCHKFAIL
                    blr     x8
            G_M000_IG03:
                    add     sp, sp, #64
                    ldp     fp, lr, [sp], #0x20
                    ret     lr
            ; Total bytes of code 56
            """;

        var methods = JitDisasmParser.Parse(disasm);
        var method = Assert.Single(methods);
        Assert.Equal("Demo.Bench:Sum(int[]):int", method.MethodSignature);
        Assert.Equal("Tier1", method.Tier);
        Assert.Equal(56, method.CodeSizeBytes);
        Assert.Equal(64, method.StackAllocBytes);
        Assert.Equal(3, method.StackReferenceCount);
        Assert.Equal(1, method.SignExtendIndexCount);
        Assert.Equal(2, method.SimdInstructionCount);
        Assert.Equal(1, method.BoundsCheckCount);
        Assert.Equal(1, method.DirectCallCount);
        Assert.Equal(1, method.IndirectCallCount);
    }
}

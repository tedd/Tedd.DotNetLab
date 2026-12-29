using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public enum CodeSafetyMode { Safe, Unsafe }

public record CodeSafetyPolicy(
    CodeSafetyMode Mode = CodeSafetyMode.Safe,
    bool AllowUnsafeBlocks = false,
    bool ConsultUserOnUnsafeOpportunity = true,
    string Guidance = CodeSafetyPolicy.SafeGuidance,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Rationale = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? Revision = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedAt = null)
{
    public const string SafeGuidance =
        "Safe mode (default): keep C# code free of the /unsafe compiler flag (<AllowUnsafeBlocks>true</AllowUnsafeBlocks>) and C# unsafe syntax (unsafe, fixed, raw pointers T*, delegate*, [SkipLocalsInit], NativeMemory, pointer intrinsics), even if the target project already sets AllowUnsafeBlocks=true (leave existing project settings intact). Safe-compiling APIs (Span<T>, MemoryMarshal, System.Runtime.CompilerServices.Unsafe, Vector*.LoadUnsafe, CollectionsMarshal) remain allowed when idiomatic safe code leaves a verified gap. If profiling or Tier 1 disassembly reveals a concrete opportunity where /unsafe could deliver a meaningful gain, consult the user first with the opportunity, expected impact, and safety tradeoffs before switching to unsafe mode.";

    public const string UnsafeGuidance =
        "Unsafe mode: /unsafe (<AllowUnsafeBlocks>true</AllowUnsafeBlocks>) and C# unsafe constructs (unsafe blocks/methods, fixed, raw pointers, delegate*, [SkipLocalsInit], NativeMemory, pointer intrinsics) are permitted when justified by profiling or disassembly evidence, with documented bounds, lifetime, and pinning proofs.";

    public static CodeSafetyPolicy Create(CodeSafetyMode mode, string? rationale = null, long? revision = null, DateTimeOffset? updatedAt = null) =>
        new(
            Mode: mode,
            AllowUnsafeBlocks: mode == CodeSafetyMode.Unsafe,
            ConsultUserOnUnsafeOpportunity: mode == CodeSafetyMode.Safe,
            Guidance: mode == CodeSafetyMode.Unsafe ? UnsafeGuidance : SafeGuidance,
            Rationale: rationale,
            Revision: revision,
            UpdatedAt: updatedAt);
}

public record WorkspacePolicyRevision(string Id,long Revision,string SchemaVersion,string Hash,ResourceLimits Limits,DateTimeOffset CreatedAt);
public record WorkspaceDescriptor(string Id,string Root,int SchemaVersion,string PolicyRevisionId,string PolicyHash,DateTimeOffset CreatedAt);
public record WorkspaceContext(WorkspaceDescriptor Workspace,WorkspacePolicyRevision Policy,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? DefaultRepository=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? KnownRepositories=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CodeSafetyPolicy? CodeSafety=null);
public record OperationPolicyBinding(string OperationId,string Availability,WorkspacePolicyRevision? Policy,
    string Meaning="Immutable workspace policy selected at operation acceptance; absence on legacy operations does not establish historical settings.");

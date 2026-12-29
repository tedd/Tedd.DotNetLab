using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tedd.DotNetLab.Artifacts;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Harness;

namespace Tedd.DotNetLab.Application;

public record JitDisasmMethodSummary(
    int Index,
    string MethodSignature,
    string Tier,
    int CodeSizeBytes,
    int StackAllocBytes,
    int StackReferenceCount,
    int BoundsCheckCount,
    int AllocationHelperCount,
    int WriteBarrierCount,
    int SimdInstructionCount,
    int TextOffset,
    int TextLength,
    int PrologZeroingBytes = 0,
    int CastHelperCount = 0,
    int GetTypeCallCount = 0,
    int SignExtendIndexCount = 0,
    int VzeroupperCount = 0,
    int DirectCallCount = 0,
    int IndirectCallCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? TopInlinedCallees = null);

public record JitDisasmResult(
    string Id,
    string MethodFilter,
    string ScenarioId,
    string Variant,
    string RuntimeVersion,
    string Architecture,
    bool TieredPgo,
    string ArtifactId,
    int MethodCount,
    IReadOnlyList<JitDisasmMethodSummary> Methods,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BuildId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryAssemblyHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Tier1Promoted = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? TierDiagnostics = null);

public record JitDisasmMethodDiff(
    string MethodSignature,
    string Status,
    JitDisasmMethodSummary? Baseline,
    JitDisasmMethodSummary? Candidate,
    int? CodeSizeDelta,
    double? CodeSizeDeltaPercent,
    int? StackAllocDelta,
    int? PrologZeroingDelta,
    int? StackReferenceDelta,
    int? BoundsCheckDelta,
    int? AllocationHelperDelta,
    int? WriteBarrierDelta,
    int? CastHelperDelta,
    int? GetTypeCallDelta,
    int? SimdInstructionDelta,
    IReadOnlyList<string> AddedInlinedCallees,
    IReadOnlyList<string> RemovedInlinedCallees,
    IReadOnlyList<string> RegressionFlags);

public record JitDisasmDiffResult(
    string Id,
    string BaselineResultId,
    string CandidateResultId,
    int MatchedMethods,
    int BaselineOnlyMethods,
    int CandidateOnlyMethods,
    int RegressedMethods,
    int ImprovedMethods,
    IReadOnlyList<JitDisasmMethodDiff> Methods,
    DateTimeOffset CreatedAt);

public static class JitDisasmParser
{
    private const string HeaderPrefix = "; Assembly listing for method ";
    private const string InlinesPrefix = "Inlines into ";
    private static readonly SearchValues<string> SimdPrefixSearch =
        SearchValues.Create(["xmm", "ymm", "zmm"], StringComparison.OrdinalIgnoreCase);

    public static string NormalizeJitMethodFilter(string filter)
    {
        var tokens = filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var expanded = new List<string>(tokens.Length * 2);
        foreach (string token in tokens)
        {
            int colon = token.IndexOf(':');
            if (colon > 0)
            {
                string typePart = token[..colon];
                if (!typePart.Contains('.') && !typePart.Contains('*'))
                {
                    expanded.Add(token);
                    expanded.Add("*." + token);
                    continue;
                }
            }
            expanded.Add(token);
        }
        return string.Join(' ', expanded);
    }

    public static int NormalizeTierRank(string tier)
    {
        if (string.IsNullOrWhiteSpace(tier)) return 0;
        string norm = NormalizeTierToken(tier);
        if (norm.Contains("tier1osr", StringComparison.Ordinal)) return 5;
        if (norm.Contains("tier1", StringComparison.Ordinal) || norm.Contains("fullopts", StringComparison.Ordinal)) return 4;
        if (norm.Contains("instrumented", StringComparison.Ordinal) || norm.Contains("tier0fulljit", StringComparison.Ordinal)) return 2;
        if (norm.Contains("tier0", StringComparison.Ordinal) || norm.Contains("minopts", StringComparison.Ordinal)) return 1;
        return 0;
    }

    public static bool MatchesTierFilter(string actualTier, string? tierFilter)
    {
        if (string.IsNullOrWhiteSpace(tierFilter)) return true;
        if (actualTier.Contains(tierFilter, StringComparison.OrdinalIgnoreCase)) return true;
        string normActual = NormalizeTierToken(actualTier);
        string normFilter = NormalizeTierToken(tierFilter);
        if (normFilter == "tier1")
            return NormalizeTierRank(actualTier) >= 4;
        if (normFilter == "tier0")
            return NormalizeTierRank(actualTier) is 1 or 2;
        return normActual.Contains(normFilter, StringComparison.Ordinal);
    }

    private static string NormalizeTierToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    public static IReadOnlyList<JitDisasmMethodSummary> SelectHighestTierPerMethod(IReadOnlyList<JitDisasmMethodSummary> methods)
    {
        if (methods.Count <= 1) return methods;
        var best = new Dictionary<string, (JitDisasmMethodSummary Summary, int Rank, int Order)>(StringComparer.Ordinal);
        var order = new List<string>(methods.Count);
        for (int i = 0; i < methods.Count; i++)
        {
            var m = methods[i];
            int rank = NormalizeTierRank(m.Tier);
            if (!best.TryGetValue(m.MethodSignature, out var existing))
            {
                best[m.MethodSignature] = (m, rank, i);
                order.Add(m.MethodSignature);
            }
            else if (rank >= existing.Rank)
            {
                best[m.MethodSignature] = (m, rank, i);
            }
        }
        return order.Select(sig => best[sig].Summary).ToArray();
    }

    public static string StripSummaryLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        ReadOnlySpan<char> span = text.AsSpan();
        if (!span.Contains("JIT compiled ", StringComparison.Ordinal) &&
            !span.Contains("Total methods ", StringComparison.Ordinal))
            return text;

        if (span.Length > 0 && span[^1] == '\n')
            span = span.Length >= 2 && span[^2] == '\r' ? span[..^2] : span[..^1];
        else if (span.Length > 0 && span[^1] == '\r')
            span = span[..^1];

        char[] rented = ArrayPool<char>.Shared.Rent(span.Length);
        try
        {
            int pos = 0;
            bool first = true;
            foreach (ReadOnlySpan<char> line in span.EnumerateLines())
            {
                if (line.StartsWith("JIT compiled ", StringComparison.Ordinal) ||
                    line.StartsWith("Total methods ", StringComparison.Ordinal))
                    continue;
                if (!first) rented[pos++] = '\n';
                line.CopyTo(rented.AsSpan(pos));
                pos += line.Length;
                first = false;
            }
            return new string(rented, 0, pos);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    public static IReadOnlyList<JitDisasmMethodSummary> Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        ReadOnlySpan<char> span = text.AsSpan();
        var starts = new List<int>();
        int searchFrom = 0;
        while (searchFrom < span.Length)
        {
            int rel = span[searchFrom..].IndexOf(HeaderPrefix, StringComparison.Ordinal);
            if (rel < 0) break;
            int idx = searchFrom + rel;
            if (idx == 0 || span[idx - 1] is '\n' or '\r') starts.Add(idx);
            searchFrom = idx + HeaderPrefix.Length;
            if (starts.Count >= 512) break;
        }

        // Pre-scan Inlines into sections preceding each Assembly listing block.
        var inlinesByBlock = ExtractPrecedingInlines(span, starts);

        var results = new List<JitDisasmMethodSummary>(starts.Count);
        for (int i = 0; i < starts.Count; i++)
        {
            int blockStart = starts[i];
            int rawEnd = i + 1 < starts.Count ? starts[i + 1] : span.Length;
            int blockEnd = TrimTrailingDiagnosticSections(span, blockStart, rawEnd);
            while (blockEnd > blockStart && span[blockEnd - 1] is '\r' or '\n' or ' ') blockEnd--;
            inlinesByBlock.TryGetValue(i, out var inlined);
            results.Add(ParseBlock(i, span[blockStart..blockEnd], blockStart, inlined));
        }
        return results;
    }

    private static int TrimTrailingDiagnosticSections(ReadOnlySpan<char> span, int blockStart, int rawEnd)
    {
        ReadOnlySpan<char> slice = span[blockStart..rawEnd];
        int relInlines = slice.IndexOf("\nInlines into ", StringComparison.Ordinal);
        if (relInlines >= 0) return blockStart + relInlines;
        int relInlinesCr = slice.IndexOf("\r\nInlines into ", StringComparison.Ordinal);
        if (relInlinesCr >= 0) return blockStart + relInlinesCr;
        return rawEnd;
    }

    private static Dictionary<int, IReadOnlyList<string>> ExtractPrecedingInlines(ReadOnlySpan<char> span, List<int> starts)
    {
        var map = new Dictionary<int, IReadOnlyList<string>>();
        if (starts.Count == 0 || !span.Contains(InlinesPrefix, StringComparison.Ordinal))
            return map;

        for (int i = 0; i < starts.Count; i++)
        {
            int searchStart = i == 0 ? 0 : starts[i - 1];
            int blockStart = starts[i];
            ReadOnlySpan<char> region = span[searchStart..blockStart];
            int lastInlinesRel = region.LastIndexOf(InlinesPrefix, StringComparison.Ordinal);
            if (lastInlinesRel < 0) continue;

            ReadOnlySpan<char> inlineSection = region[lastInlinesRel..];
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            bool firstLine = true;
            foreach (ReadOnlySpan<char> rawLine in inlineSection.EnumerateLines())
            {
                if (firstLine) { firstLine = false; continue; }
                ReadOnlySpan<char> trimmed = rawLine.Trim();
                if (trimmed.IsEmpty || trimmed.StartsWith("Budget:", StringComparison.Ordinal)) continue;
                if (!trimmed.StartsWith('[')) continue;
                if (trimmed.Contains("[FAILED:", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("FAILED", StringComparison.Ordinal)) continue;

                // CoreCLR format: [0 IL=0005 TR=000012 06000015] [below ALWAYS_INLINE size] Namespace.Type:Callee(...)
                int firstClose = trimmed.IndexOf(']');
                if (firstClose < 0 || firstClose + 1 >= trimmed.Length) continue;
                ReadOnlySpan<char> rest = trimmed[(firstClose + 1)..].TrimStart();
                if (rest.StartsWith('['))
                {
                    int secondClose = rest.IndexOf(']');
                    if (secondClose < 0 || secondClose + 1 >= rest.Length) continue;
                    rest = rest[(secondClose + 1)..].Trim();
                }
                if (rest.IsEmpty) continue;
                string callee = new string(rest.Length <= 160 ? rest : rest[..160]);
                counts[callee] = counts.TryGetValue(callee, out int c) ? c + 1 : 1;
            }
            if (counts.Count > 0)
            {
                var top = counts.OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Take(16)
                    .Select(kv => kv.Value > 1 ? $"{kv.Key} (x{kv.Value})" : kv.Key)
                    .ToArray();
                map[i] = top;
            }
        }
        return map;
    }

    private static JitDisasmMethodSummary ParseBlock(int index, ReadOnlySpan<char> block, int offset, IReadOnlyList<string>? topInlinedCallees)
    {
        int firstLineEnd = block.IndexOfAny('\r', '\n');
        ReadOnlySpan<char> headerLine = (firstLineEnd >= 0 ? block[..firstLineEnd] : block)[HeaderPrefix.Length..].Trim();
        ReadOnlySpan<char> signatureSpan = headerLine;
        string tier = "Unknown";

        int lastOpenParen = headerLine.LastIndexOf(" (", StringComparison.Ordinal);
        if (lastOpenParen > 0 && headerLine.EndsWith(')'))
        {
            ReadOnlySpan<char> candidateTier = headerLine[(lastOpenParen + 2)..^1].Trim();
            if (candidateTier.StartsWith("Tier", StringComparison.OrdinalIgnoreCase) ||
                candidateTier.Contains("FullOpts", StringComparison.OrdinalIgnoreCase) ||
                candidateTier.Contains("MinOpts", StringComparison.OrdinalIgnoreCase) ||
                candidateTier.Contains("OSR", StringComparison.OrdinalIgnoreCase) ||
                candidateTier.Contains("Instrumented", StringComparison.OrdinalIgnoreCase))
            {
                tier = new string(candidateTier);
                signatureSpan = headerLine[..lastOpenParen].Trim();
            }
        }

        int codeBytes = 0;
        int stackAllocBytes = 0;
        int stackRefs = 0;
        int boundsChecks = 0;
        int allocHelpers = 0;
        int writeBarriers = 0;
        int simdInstructions = 0;
        int prologZeroingBytes = 0;
        int castHelpers = 0;
        int getTypeCalls = 0;
        int signExtendIndices = 0;
        int vzeroupperCount = 0;
        int directCalls = 0;
        int indirectCalls = 0;

        bool inProlog = true;
        int prologInstCount = 0;
        int pendingRepCount = 0;
        bool hasZeroVectorReg = false;
        bool hasZeroGpr = false;
        bool firstLabelSeen = false;

        foreach (ReadOnlySpan<char> rawLine in block.EnumerateLines())
        {
            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty) continue;
            if (line[0] == ';')
            {
                if (tier == "Unknown")
                {
                    if (line.Contains("Tier-1", StringComparison.OrdinalIgnoreCase)) tier = "Tier-1";
                    else if (line.Contains("Tier-0", StringComparison.OrdinalIgnoreCase)) tier = "Tier-0";
                    else if (line.Contains("FullOpts", StringComparison.OrdinalIgnoreCase)) tier = "FullOpts";
                    else if (line.Contains("MinOpts", StringComparison.OrdinalIgnoreCase)) tier = "MinOpts";
                }
                if (TryParseCodeBytes(line, out int cb))
                    codeBytes = cb;
                continue;
            }

            if (line[^1] == ':')
            {
                if (firstLabelSeen) inProlog = false;
                firstLabelSeen = true;
                continue;
            }

            int commentIdx = line.IndexOf(';');
            ReadOnlySpan<char> inst = commentIdx >= 0 ? line[..commentIdx].TrimEnd() : line;
            if (inst.IsEmpty) continue;

            if (TryParseSubRsp(inst, out int imm) && imm > stackAllocBytes)
                stackAllocBytes = imm;

            // Prolog stack zeroing analysis
            if (inProlog)
            {
                prologInstCount++;
                if (prologInstCount > 48 || StartsWithMnemonic(inst, "call") ||
                    StartsWithMnemonic(inst, "bl") || StartsWithMnemonic(inst, "blr") ||
                    StartsWithMnemonic(inst, "cbz") || StartsWithMnemonic(inst, "cbnz") ||
                    StartsWithMnemonic(inst, "tbz") || StartsWithMnemonic(inst, "tbnz") ||
                    inst.StartsWith("b.", StringComparison.OrdinalIgnoreCase) ||
                    (inst[0] == 'j' && inst.Length > 2 && char.IsAsciiLetter(inst[1])))
                {
                    inProlog = false;
                }
                else
                {
                    if (TryParseMovCountReg(inst, out int repImm))
                    {
                        pendingRepCount = repImm;
                    }
                    else if (inst.Contains("rep stosd", StringComparison.OrdinalIgnoreCase) && pendingRepCount > 0)
                    {
                        prologZeroingBytes += pendingRepCount * 4;
                        pendingRepCount = 0;
                    }
                    else if (inst.Contains("rep stosq", StringComparison.OrdinalIgnoreCase) && pendingRepCount > 0)
                    {
                        prologZeroingBytes += pendingRepCount * 8;
                        pendingRepCount = 0;
                    }
                    else if (IsZeroingXorVector(inst))
                    {
                        hasZeroVectorReg = true;
                    }
                    else if (inst.StartsWith("xor", StringComparison.OrdinalIgnoreCase) &&
                             (inst.Contains("eax, eax", StringComparison.OrdinalIgnoreCase) || inst.Contains("rax, rax", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasZeroGpr = true;
                    }
                    else if (IsPrologZeroStore(inst, hasZeroVectorReg, hasZeroGpr, out int zeroStoreBytes))
                    {
                        prologZeroingBytes += zeroStoreBytes;
                    }
                }
            }

            int bracket = inst.IndexOf('[');
            if (bracket >= 0)
            {
                ReadOnlySpan<char> afterBracket = inst[bracket..];
                if (afterBracket.Contains("[rsp", StringComparison.OrdinalIgnoreCase) ||
                    afterBracket.Contains("[rbp", StringComparison.OrdinalIgnoreCase) ||
                    afterBracket.Contains("[sp", StringComparison.OrdinalIgnoreCase) ||
                    afterBracket.Contains("[fp", StringComparison.OrdinalIgnoreCase))
                    stackRefs++;
            }

            if (line.Contains("CORINFO_HELP_", StringComparison.Ordinal))
            {
                if (line.Contains("CORINFO_HELP_RNGCHKFAIL", StringComparison.Ordinal))
                    boundsChecks++;
                if (line.Contains("CORINFO_HELP_NEW", StringComparison.Ordinal) ||
                    line.Contains("CORINFO_HELP_BOX", StringComparison.Ordinal))
                    allocHelpers++;
                if (line.Contains("CORINFO_HELP_ASSIGN_REF", StringComparison.Ordinal) ||
                    line.Contains("CORINFO_HELP_CHECKED_ASSIGN_REF", StringComparison.Ordinal))
                    writeBarriers++;
                if (line.Contains("CORINFO_HELP_CHKCAST", StringComparison.Ordinal) ||
                    line.Contains("CORINFO_HELP_ISINSTANCEOF", StringComparison.Ordinal) ||
                    line.Contains("CORINFO_HELP_ARRADDR_ST", StringComparison.Ordinal) ||
                    line.Contains("CORINFO_HELP_UNBOX", StringComparison.Ordinal))
                    castHelpers++;
                if (line.Contains("CORINFO_HELP_GETTYPE", StringComparison.Ordinal))
                    getTypeCalls++;
            }

            if (line.Contains("Object:GetType", StringComparison.Ordinal))
                getTypeCalls++;

            if (StartsWithMnemonic(inst, "movsxd") || StartsWithMnemonic(inst, "sxtw"))
                signExtendIndices++;
            if (StartsWithMnemonic(inst, "vzeroupper"))
                vzeroupperCount++;
            if (StartsWithMnemonic(inst, "call"))
            {
                if (IsIndirectCallOperand(inst[4..].TrimStart()))
                    indirectCalls++;
                else
                    directCalls++;
            }
            else if (StartsWithMnemonic(inst, "bl"))
            {
                directCalls++;
            }
            else if (StartsWithMnemonic(inst, "blr"))
            {
                indirectCalls++;
            }

            if (ContainsSimdRegister(inst))
                simdInstructions++;
        }

        return new JitDisasmMethodSummary(
            index, new string(signatureSpan), tier, codeBytes, stackAllocBytes,
            stackRefs, boundsChecks, allocHelpers, writeBarriers, simdInstructions,
            offset, block.Length,
            PrologZeroingBytes: prologZeroingBytes,
            CastHelperCount: castHelpers,
            GetTypeCallCount: getTypeCalls,
            SignExtendIndexCount: signExtendIndices,
            VzeroupperCount: vzeroupperCount,
            DirectCallCount: directCalls,
            IndirectCallCount: indirectCalls,
            TopInlinedCallees: topInlinedCallees);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool StartsWithMnemonic(ReadOnlySpan<char> inst, string mnemonic) =>
        inst.StartsWith(mnemonic, StringComparison.OrdinalIgnoreCase) &&
        (inst.Length == mnemonic.Length || char.IsWhiteSpace(inst[mnemonic.Length]));

    private static bool IsIndirectCallOperand(ReadOnlySpan<char> operand)
    {
        if (operand.IsEmpty) return false;
        if (operand.StartsWith("qword ptr [", StringComparison.OrdinalIgnoreCase) ||
            operand.StartsWith("dword ptr [", StringComparison.OrdinalIgnoreCase))
        {
            int b = operand.IndexOf('[');
            ReadOnlySpan<char> inside = operand[(b + 1)..];
            return StartsWithGprName(inside);
        }
        if (operand[0] == '[')
        {
            return StartsWithGprName(operand[1..]);
        }
        // Bare register indirect call: e.g., call rax / call r11
        return StartsWithGprName(operand) && (operand.Length <= 3 || !IsWordChar(operand[3]));
    }

    private static bool StartsWithGprName(ReadOnlySpan<char> s)
    {
        s = s.TrimStart();
        if (s.Length < 2) return false;
        foreach (string reg in new[] { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "eax", "ecx", "edx", "ebx" })
        {
            if (s.StartsWith(reg, StringComparison.OrdinalIgnoreCase) &&
                (s.Length == reg.Length || !IsWordChar(s[reg.Length])))
                return true;
        }
        return false;
    }

    private static bool TryParseMovCountReg(ReadOnlySpan<char> inst, out int value)
    {
        value = 0;
        if (!StartsWithMnemonic(inst, "mov")) return false;
        ReadOnlySpan<char> ops = inst[3..].TrimStart();
        if (ops.StartsWith("ecx,", StringComparison.OrdinalIgnoreCase) || ops.StartsWith("rcx,", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseImmediate(ops[4..].TrimStart(), out value);
        }
        return false;
    }

    private static bool IsZeroingXorVector(ReadOnlySpan<char> inst) =>
        (StartsWithMnemonic(inst, "vxorps") || StartsWithMnemonic(inst, "xorps") ||
         StartsWithMnemonic(inst, "vxorpd") || StartsWithMnemonic(inst, "vpxor") || StartsWithMnemonic(inst, "pxor")) &&
        ContainsSimdRegister(inst);

    private static bool IsPrologZeroStore(ReadOnlySpan<char> inst, bool hasZeroVector, bool hasZeroGpr, out int bytes)
    {
        bytes = 0;
        bool writesStack = inst.Contains("[rbp", StringComparison.OrdinalIgnoreCase) || inst.Contains("[rsp", StringComparison.OrdinalIgnoreCase);
        if (!writesStack) return false;
        int comma = inst.LastIndexOf(',');
        if (comma < 0) return false;
        ReadOnlySpan<char> dst = inst[..comma];
        ReadOnlySpan<char> src = inst[(comma + 1)..].Trim();
        if (!dst.Contains("[rbp", StringComparison.OrdinalIgnoreCase) && !dst.Contains("[rsp", StringComparison.OrdinalIgnoreCase))
            return false;

        if (hasZeroVector && (StartsWithMnemonic(inst, "vmovdqu") || StartsWithMnemonic(inst, "vmovdqa") ||
            StartsWithMnemonic(inst, "vmovups") || StartsWithMnemonic(inst, "vmovaps") ||
            StartsWithMnemonic(inst, "movdqu") || StartsWithMnemonic(inst, "movaps") || StartsWithMnemonic(inst, "movups")))
        {
            if (dst.Contains("ymmword", StringComparison.OrdinalIgnoreCase) || src.StartsWith("ymm", StringComparison.OrdinalIgnoreCase)) { bytes = 32; return true; }
            if (dst.Contains("xmmword", StringComparison.OrdinalIgnoreCase) || src.StartsWith("xmm", StringComparison.OrdinalIgnoreCase)) { bytes = 16; return true; }
        }
        if (StartsWithMnemonic(inst, "mov"))
        {
            bool zeroSrc = src.Equals("0", StringComparison.Ordinal) || src.Equals("0x0", StringComparison.OrdinalIgnoreCase) ||
                           (hasZeroGpr && (src.Equals("rax", StringComparison.OrdinalIgnoreCase) || src.Equals("eax", StringComparison.OrdinalIgnoreCase)));
            if (!zeroSrc) return false;
            if (dst.Contains("qword", StringComparison.OrdinalIgnoreCase) || src.Equals("rax", StringComparison.OrdinalIgnoreCase)) { bytes = 8; return true; }
            if (dst.Contains("dword", StringComparison.OrdinalIgnoreCase) || src.Equals("eax", StringComparison.OrdinalIgnoreCase)) { bytes = 4; return true; }
        }
        return false;
    }

    private static bool TryParseImmediate(ReadOnlySpan<char> s, out int value)
    {
        value = 0;
        if (s.IsEmpty) return false;
        if (s.Length > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X'))
        {
            int pos = 2;
            while (pos < s.Length && char.IsAsciiHexDigit(s[pos])) pos++;
            return pos > 2 && int.TryParse(s[2..pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
        if (char.IsAsciiDigit(s[0]))
        {
            int pos = 0;
            while (pos < s.Length && char.IsAsciiDigit(s[pos])) pos++;
            return pos > 0 && int.TryParse(s[..pos], NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }
        return false;
    }

    private static bool TryParseCodeBytes(ReadOnlySpan<char> line, out int codeBytes)
    {
        codeBytes = 0;
        const string marker = "Total bytes of code";
        int idx = line.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return false;
        for (int i = 1; i < idx; i++)
            if (!char.IsWhiteSpace(line[i])) return false;
        int pos = idx + marker.Length;
        if (pos < line.Length && line[pos] == ':') pos++;
        while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
        int start = pos;
        while (pos < line.Length && char.IsAsciiDigit(line[pos])) pos++;
        return pos > start && int.TryParse(line[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out codeBytes);
    }

    private static bool TryParseSubRsp(ReadOnlySpan<char> line, out int imm)
    {
        imm = 0;
        int searchFrom = 0;
        while (searchFrom < line.Length)
        {
            int rel = line[searchFrom..].IndexOf("sub", StringComparison.Ordinal);
            if (rel < 0) return false;
            int idx = searchFrom + rel;
            searchFrom = idx + 3;
            if (idx > 0 && IsWordChar(line[idx - 1])) continue;
            int pos = idx + 3;
            if (pos >= line.Length || !char.IsWhiteSpace(line[pos])) continue;
            while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
            if (line[pos..].StartsWith("rsp,", StringComparison.Ordinal))
            {
                pos += 4;
            }
            else if (line[pos..].StartsWith("sp,", StringComparison.Ordinal))
            {
                pos += 3;
                while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
                if (!line[pos..].StartsWith("sp,", StringComparison.Ordinal)) continue;
                pos += 3;
            }
            else
            {
                continue;
            }
            while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
            if (pos < line.Length && line[pos] == '#') pos++;
            if (pos >= line.Length) return false;
            if (pos + 2 < line.Length && line[pos] == '0' && (line[pos + 1] == 'x' || line[pos + 1] == 'X'))
            {
                pos += 2;
                int start = pos;
                while (pos < line.Length && char.IsAsciiHexDigit(line[pos])) pos++;
                if (pos > start && (pos == line.Length || !IsWordChar(line[pos])))
                    return int.TryParse(line[start..pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out imm);
            }
            else if (char.IsAsciiDigit(line[pos]))
            {
                int start = pos;
                while (pos < line.Length && char.IsAsciiDigit(line[pos])) pos++;
                if (pos > start && (pos == line.Length || !IsWordChar(line[pos])))
                    return int.TryParse(line[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out imm);
            }
        }
        return false;
    }

    private static bool ContainsSimdRegister(ReadOnlySpan<char> line)
    {
        int searchFrom = 0;
        while (searchFrom < line.Length)
        {
            int rel = line[searchFrom..].IndexOfAny(SimdPrefixSearch);
            if (rel < 0) break;
            int idx = searchFrom + rel;
            searchFrom = idx + 3;
            if (idx > 0 && IsWordChar(line[idx - 1])) continue;
            int pos = idx + 3;
            if (pos >= line.Length) break;
            char d1 = line[pos];
            if (!char.IsAsciiDigit(d1)) continue;
            pos++;
            if (pos < line.Length && char.IsAsciiDigit(line[pos]))
            {
                char d2 = line[pos];
                bool validTwoDigit = (d1 is '1' or '2') || (d1 == '3' && d2 is '0' or '1');
                if (!validTwoDigit) continue;
                pos++;
            }
            if (pos == line.Length || !IsWordChar(line[pos]))
                return true;
        }
        // ARM64 NEON / AdvSIMD registers: v0.4s..v31.16b (lane-qualified) or q0..q31 (128-bit vector)
        for (int i = 0; i < line.Length - 1; i++)
        {
            char c = line[i];
            if (c is not ('v' or 'V' or 'q' or 'Q')) continue;
            if (i > 0 && IsWordChar(line[i - 1])) continue;
            int pos = i + 1;
            char d1 = line[pos];
            if (!char.IsAsciiDigit(d1)) continue;
            pos++;
            if (pos < line.Length && char.IsAsciiDigit(line[pos]))
            {
                char d2 = line[pos];
                bool validTwoDigit = (d1 is '1' or '2') || (d1 == '3' && d2 is '0' or '1');
                if (!validTwoDigit) continue;
                pos++;
            }
            if (c is 'v' or 'V')
            {
                if (pos < line.Length && line[pos] == '.') return true;
            }
            else if (pos == line.Length || !IsWordChar(line[pos]))
            {
                return true;
            }
        }
        return false;
    }
}

public sealed partial class LabService
{
    public Operation StartJitDisasm(string methodFilter, string? scenarioId, string? variant, string idempotencyKey,
        string? buildId = null, string? executablePath = null, int operations = 1000, int warmupBatches = 5,
        bool tieredPgo = true, int maximumDurationSeconds = 60, bool requireTier1 = true,
        IReadOnlyList<string>? commandArgs = null, string? workingDirectory = null)
    {
        if (!RuntimeSupport.ControllerSupported)
            throw new LabException("capability_unsupported", "JIT disassembly requires a compatible Windows x64 or Linux x64/arm64 controller runtime.");
        ValidateJitMethodFilter(methodFilter);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new LabException("invalid_request", "Field 'idempotency_key' must be 1..128 characters.");
        if (commandArgs is null)
        {
            if (string.IsNullOrWhiteSpace(scenarioId) || scenarioId.Length > 256)
                throw new LabException("invalid_request", "Field 'scenario_id' is required (1..256 chars) when 'command_args' is not specified.");
            if (string.IsNullOrWhiteSpace(variant) || variant.Length > 256)
                throw new LabException("invalid_request", "Field 'variant' is required (1..256 chars) when 'command_args' is not specified.");
        }
        else if (commandArgs.Count > 64)
        {
            throw new LabException("invalid_request", "Field 'command_args' cannot exceed 64 arguments.");
        }
        if (workingDirectory is not null && (!Path.IsPathFullyQualified(workingDirectory) || !Directory.Exists(workingDirectory)))
            throw new LabException("invalid_path", "Field 'working_directory' must be an existing fully qualified directory.");
        if (operations is < 1 or > 10_000_000 || warmupBatches is < 0 or > 1000 ||
            maximumDurationSeconds < 1 || maximumDurationSeconds > Math.Min(300, Limits.MaximumDurationSeconds))
            throw new LabException("invalid_plan", "JIT disassembly budget or duration is outside supported bounds.");
        if ((buildId is not null) == (executablePath is not null))
            throw new LabException("invalid_request", "Provide exactly one of build_id (registered NormalBuild) or executable_path (scratch DLL).");

        NormalBuild? build = buildId is not null ? Record<NormalBuild>(buildId, "normal_build") : null;
        string? verifiedDll = build is null ? ValidateManagedExecutable(executablePath!) : null;

        string requestHash = Wire.Hash(new
        {
            methodFilter, scenarioId, variant, buildId, executablePath = verifiedDll,
            operations, warmupBatches, tieredPgo, maximumDurationSeconds, requireTier1, commandArgs, workingDirectory
        });
        string leaseScope = "jit-disasm-" + Wire.Hash(new { scope = build?.Id ?? verifiedDll, requestHash, idempotencyKey })[..24];
        var leaseTarget = new TargetIdentity(leaseScope, 0, 0, leaseScope, build?.RuntimeVersion ?? RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);

        return Start("jit_disasm", leaseTarget, idempotencyKey, requestHash, async (op, cancellation) =>
        {
            using var measurementPermit = await AcquireCoordinatedMeasurementAsync(op.Id, "jit_disasm", BenchmarkLoadMode.Quiet, allowConcurrent: false, cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(maximumDurationSeconds));

            var result = await ExecuteJitDisasmCoreAsync(op.Id, methodFilter, scenarioId, variant, build, verifiedDll,
                operations, warmupBatches, tieredPgo, maximumDurationSeconds, requireTier1, commandArgs, workingDirectory,
                measurementPermit, deadline.Token);

            Catalog.Put(result.Id, "jit_disasm_result", result);
            Catalog.Transition(op.Id, OperationState.Completed, result.Id);
            return true;
        });
    }

    public Operation StartCompareJitDisasm(
        string methodFilter, string idempotencyKey,
        string? baselineBuildId = null, string? baselineExecutablePath = null, string? baselineScenarioId = null, string? baselineVariant = null, IReadOnlyList<string>? baselineCommandArgs = null,
        string? candidateBuildId = null, string? candidateExecutablePath = null, string? candidateScenarioId = null, string? candidateVariant = null, IReadOnlyList<string>? candidateCommandArgs = null,
        int operations = 1000, int warmupBatches = 5, bool tieredPgo = true, bool requireTier1 = true,
        int maximumDurationSeconds = 120, string? workingDirectory = null)
    {
        if (!RuntimeSupport.ControllerSupported)
            throw new LabException("capability_unsupported", "JIT disassembly comparison requires a compatible Windows x64 or Linux x64/arm64 controller runtime.");
        ValidateJitMethodFilter(methodFilter);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new LabException("invalid_request", "Field 'idempotency_key' must be 1..128 characters.");
        if ((baselineBuildId is not null) == (baselineExecutablePath is not null))
            throw new LabException("invalid_request", "Provide exactly one of baseline_build_id or baseline_executable_path.");
        if ((candidateBuildId is not null) == (candidateExecutablePath is not null))
            throw new LabException("invalid_request", "Provide exactly one of candidate_build_id or candidate_executable_path.");
        if (maximumDurationSeconds < 2 || maximumDurationSeconds > Math.Min(300, Limits.MaximumDurationSeconds))
            throw new LabException("invalid_plan", "maximum_duration_seconds is outside supported bounds.");

        NormalBuild? baseBuild = baselineBuildId is not null ? Record<NormalBuild>(baselineBuildId, "normal_build") : null;
        string? baseDll = baseBuild is null ? ValidateManagedExecutable(baselineExecutablePath!) : null;
        NormalBuild? candBuild = candidateBuildId is not null ? Record<NormalBuild>(candidateBuildId, "normal_build") : null;
        string? candDll = candBuild is null ? ValidateManagedExecutable(candidateExecutablePath!) : null;

        string effBaseScenario = baselineScenarioId ?? "scratch-bench";
        string effBaseVariant = baselineVariant ?? "baseline";
        string effCandScenario = candidateScenarioId ?? effBaseScenario;
        string effCandVariant = candidateVariant ?? "candidate";

        string requestHash = Wire.Hash(new
        {
            methodFilter, baselineBuildId, baseDll, effBaseScenario, effBaseVariant, baselineCommandArgs,
            candidateBuildId, candDll, effCandScenario, effCandVariant, candidateCommandArgs,
            operations, warmupBatches, tieredPgo, requireTier1, maximumDurationSeconds, workingDirectory
        });
        string leaseScope = "jit-diff-" + Wire.Hash(new { requestHash, idempotencyKey })[..24];
        var leaseTarget = new TargetIdentity(leaseScope, 0, 0, leaseScope, RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);

        return Start("compare_jit_disasm", leaseTarget, idempotencyKey, requestHash, async (op, cancellation) =>
        {
            using var permit = await AcquireCoordinatedMeasurementAsync(op.Id, "compare_jit_disasm", BenchmarkLoadMode.Quiet, allowConcurrent: false, cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(maximumDurationSeconds));

            int halfBudget = Math.Max(5, maximumDurationSeconds / 2);
            var baselineResult = await ExecuteJitDisasmCoreAsync(op.Id + "-base", methodFilter,
                baselineCommandArgs is null ? effBaseScenario : null, baselineCommandArgs is null ? effBaseVariant : null,
                baseBuild, baseDll, operations, warmupBatches, tieredPgo, halfBudget, requireTier1, baselineCommandArgs, workingDirectory,
                permit, deadline.Token);
            Catalog.Put(baselineResult.Id, "jit_disasm_result", baselineResult);

            var candidateResult = await ExecuteJitDisasmCoreAsync(op.Id + "-cand", methodFilter,
                candidateCommandArgs is null ? effCandScenario : null, candidateCommandArgs is null ? effCandVariant : null,
                candBuild, candDll, operations, warmupBatches, tieredPgo, halfBudget, requireTier1, candidateCommandArgs, workingDirectory,
                permit, deadline.Token);
            Catalog.Put(candidateResult.Id, "jit_disasm_result", candidateResult);

            var diff = DiffJitDisasm(baselineResult.Id, candidateResult.Id, methodSubstring: null, highestTierOnly: true);
            Catalog.Transition(op.Id, OperationState.Completed, diff.Id);
            return true;
        });
    }

    private async Task<JitDisasmResult> ExecuteJitDisasmCoreAsync(
        string workKey, string methodFilter, string? scenarioId, string? variant,
        NormalBuild? build, string? verifiedDll, int operations, int warmupBatches,
        bool tieredPgo, int maximumDurationSeconds, bool requireTier1,
        IReadOnlyList<string>? commandArgs, string? workingDirectory,
        ParserMeasurementGate.Lease permit, CancellationToken deadlineToken)
    {
        if (build is null) verifiedDll = ValidateManagedExecutable(verifiedDll!);

        var attempt = await RunSingleJitDisasmAttemptAsync(workKey + "-a1", methodFilter, scenarioId, variant,
            build, verifiedDll, operations, warmupBatches, tieredPgo,
            minimumWarmupMs: tieredPgo ? 300 : 0, maximumWarmupMs: tieredPgo ? 3000 : 500,
            maximumDurationSeconds, commandArgs, workingDirectory, permit, deadlineToken);

        var (tier1Promoted, diagnostics) = EvaluateTierPromotion(attempt.Methods, tieredPgo);

        // If Dynamic PGO + Tier 1 was requested and methods stayed at Tier 0 / Instrumented Tier 0, do one extended warmup retry.
        if (tieredPgo && requireTier1 && commandArgs is null && attempt.Methods.Count > 0 && !tier1Promoted && !deadlineToken.IsCancellationRequested)
        {
            int retryOps = Math.Min(10_000_000, Math.Max(operations * 4, 4000));
            int retryWarmups = Math.Max(warmupBatches * 3, 12);
            var retry = await RunSingleJitDisasmAttemptAsync(workKey + "-a2", methodFilter, scenarioId, variant,
                build, verifiedDll, retryOps, retryWarmups, tieredPgo,
                minimumWarmupMs: 1500, maximumWarmupMs: 5000,
                maximumDurationSeconds, commandArgs, workingDirectory, permit, deadlineToken);
            var (retryPromoted, retryDiag) = EvaluateTierPromotion(retry.Methods, tieredPgo);
            if (retryPromoted || retry.Methods.Count >= attempt.Methods.Count)
            {
                attempt = retry;
                tier1Promoted = retryPromoted;
                diagnostics = retryDiag;
                if (!retryPromoted)
                    diagnostics = [.. diagnostics, "Retried with extended 1500 ms AutoSettle warmup and 4x operations; methods still did not promote to Tier 1."];
            }
        }

        string incoming = Artifacts.CreateIncoming(workKey);
        await File.WriteAllTextAsync(incoming, attempt.DisasmText, new UTF8Encoding(false), deadlineToken);
        var artifact = await Artifacts.SealAsync(incoming, "text/plain", "coreclr-jit-disasm/1", true, 16_777_216, deadlineToken);
        Upsert(artifact.Id, "artifact", artifact);
        Catalog.Pin(artifact.Id, "jit_disasm");

        return new JitDisasmResult(
            Wire.Id("jit-disasm"), methodFilter, scenarioId ?? "cli", variant ?? "cli",
            attempt.ResolvedRuntime, RuntimeSupport.ProcessArchitectureName, tieredPgo, artifact.Id,
            attempt.Methods.Count, attempt.Methods, DateTimeOffset.UtcNow,
            BuildId: build?.Id,
            EntryAssemblyHash: attempt.EntryAssemblyHash,
            Tier1Promoted: attempt.Methods.Count > 0 ? tier1Promoted : null,
            TierDiagnostics: diagnostics.Count > 0 ? diagnostics : null);
    }

    private static (bool Promoted, IReadOnlyList<string> Diagnostics) EvaluateTierPromotion(
        IReadOnlyList<JitDisasmMethodSummary> methods, bool tieredPgo)
    {
        if (methods.Count == 0)
            return (false, ["No methods matched DOTNET_JitDisasm filter."]);
        var highest = JitDisasmParser.SelectHighestTierPerMethod(methods);
        var stuck = highest.Where(m => JitDisasmParser.NormalizeTierRank(m.Tier) < 4).ToArray();
        if (stuck.Length == 0) return (true, []);
        var notes = stuck.Take(8).Select(m =>
            $"Method '{m.MethodSignature}' only reached tier '{m.Tier}' (expected Tier1/FullOpts{(tieredPgo ? " with PGO" : "")}).").ToList();
        if (stuck.Length > 8) notes.Add($"...and {stuck.Length - 8} more method(s) remained below Tier 1.");
        return (false, notes);
    }

    private async Task<(string DisasmText, IReadOnlyList<JitDisasmMethodSummary> Methods, string ResolvedRuntime, string? EntryAssemblyHash)>
        RunSingleJitDisasmAttemptAsync(
            string workKey, string methodFilter, string? scenarioId, string? variant,
            NormalBuild? build, string? verifiedDll, int operations, int warmupBatches,
            bool tieredPgo, int minimumWarmupMs, int maximumWarmupMs, int maximumDurationSeconds,
            IReadOnlyList<string>? commandArgs, string? workingDirectory,
            ParserMeasurementGate.Lease permit, CancellationToken deadlineToken)
    {
        string? stagedDir = null;
        string workDir = Path.Combine(Catalog.Root, "incoming", workKey, "jit-work");
        VerifyDirectoryAncestors(Path.Combine(Catalog.Root, "incoming"));
        Directory.CreateDirectory(workDir);
        VerifyDirectoryAncestors(workDir);

        try
        {
            string entryDllPath;
            string effectiveWorkDir;
            if (build is not null)
            {
                stagedDir = await StageBuildAsync(build, Wire.Id("normal-session"), deadlineToken);
                effectiveWorkDir = workingDirectory ?? stagedDir;
                entryDllPath = Path.Combine(stagedDir, build.EntryAssembly);
            }
            else
            {
                entryDllPath = verifiedDll!;
                effectiveWorkDir = workingDirectory ?? Path.GetDirectoryName(entryDllPath)!;
            }

            string configPath = Path.ChangeExtension(entryDllPath, ".runtimeconfig.json");
            var (runtimeVersion, rollForward) = ReadRuntimeConfig(configPath);
            var start = RuntimeSupport.StartInfo(runtimeVersion, rollForward, out string resolvedRuntime);
            start.WorkingDirectory = effectiveWorkDir;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.ArgumentList.Add(entryDllPath);
            if (commandArgs is not null)
            {
                foreach (string arg in commandArgs) start.ArgumentList.Add(arg);
            }
            else
            {
                start.ArgumentList.Add("--harness");
                start.ArgumentList.Add(Catalog.Root);
            }
            start.Environment.Clear();
            foreach (string envKey in new[] { "SystemRoot", "WINDIR", "ComSpec", "PATH", "DOTNET_ROLL_FORWARD", "DOTNET_ROLL_FORWARD_TO_PRERELEASE" })
                if (Environment.GetEnvironmentVariable(envKey) is { } val) start.Environment[envKey] = val;

            string tmpDir = Path.Combine(workDir, "tmp");
            Directory.CreateDirectory(tmpDir);
            string disasmFile = Path.Combine(workDir, "jit.dasm");
            string normalizedFilter = JitDisasmParser.NormalizeJitMethodFilter(methodFilter);
            start.Environment["TEMP"] = tmpDir;
            start.Environment["TMP"] = tmpDir;
            if (OperatingSystem.IsLinux())
            {
                string ipc = Path.GetFullPath(Path.GetTempPath());
                if (Encoding.UTF8.GetByteCount(ipc) <= 48) start.Environment["TMPDIR"] = ipc;
            }
            start.Environment["DOTNET_EnableDiagnostics"] = "0";
            start.Environment["CORECLR_ENABLE_PROFILING"] = "0";
            start.Environment["DOTNET_ENABLE_PROFILING"] = "0";
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            start.Environment["DOTNET_JitDisasm"] = normalizedFilter;
            start.Environment["DOTNET_JitPrintInlinedMethods"] = normalizedFilter;
            start.Environment["DOTNET_JitDisasmSummary"] = "0";
            start.Environment["DOTNET_JitStdOutFile"] = disasmFile;
            start.Environment["DOTNET_TieredCompilation"] = "1";
            start.Environment["DOTNET_TieredPGO"] = tieredPgo ? "1" : "0";
            start.Environment["DOTNET_TC_QuickJitForLoops"] = "1";
            start.Environment["DOTNET_TC_CallCountingDelayMs"] = "0";
            start.Environment["DOTNETLAB_JIT_SETTLE_MS"] = "1";

            using var process = new Process { StartInfo = start };
            using var outputCancel = new CancellationTokenSource();
            var fallbackStdout = new StringBuilder();
            Task? stdoutDrain = null, stderrDrain = null;
            bool started = false;
            HarnessHandshake? handshake = null;

            try
            {
                if (!process.Start()) throw new LabException("process_start_failed", "Owned JIT disassembly process could not start.");
                started = true;
                stderrDrain = DrainOutputAsync(process.StandardError, outputCancel.Token);

                if (commandArgs is not null)
                {
                    process.StandardInput.Close();
                    stdoutDrain = DrainCaptureAsync(process.StandardOutput, fallbackStdout, outputCancel.Token);
                    await process.WaitForExitAsync(deadlineToken);
                    await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), deadlineToken);
                    if (process.ExitCode != 0)
                        throw new LabException("scenario_failed", $"JIT disassembly CLI target exited with code {process.ExitCode}.");
                }
                else
                {
                    using var startup = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken);
                    startup.CancelAfter(TimeSpan.FromSeconds(15));

                    var ready = await ReadTargetReadinessAsync(process.StandardOutput, fallbackStdout, startup.Token);
                    long ticks = ProcessIdentity.StartTimeUtcTicks(process);
                    string expectedId = "target-" + Wire.Hash(new { pid = process.Id, start = ticks })[..24];
                    if (ready.ProcessId != process.Id || ready.StartTimeUtcTicks != ticks || ready.Id != expectedId)
                        throw new LabException("target_identity_changed", "Owned JIT disassembly process readiness differs from kernel process identity.");

                    stdoutDrain = DrainCaptureAsync(process.StandardOutput, fallbackStdout, outputCancel.Token);
                    handshake = await harness.HandshakeAsync(ready, startup.Token);
                    var scenario = handshake.Scenarios.SingleOrDefault(s => s.Id == scenarioId)
                        ?? throw new LabException("scenario_not_found", $"Target does not register scenario '{scenarioId}'.");
                    if (!scenario.Variants.Contains(variant!))
                        throw new LabException("invalid_plan", $"Target scenario '{scenarioId}' does not register variant '{variant}'.");

                    WarmupPolicy? warmupPolicy = tieredPgo
                        ? new WarmupPolicy(
                            Mode: WarmupMode.AutoSettle,
                            MinimumWarmupMilliseconds: minimumWarmupMs,
                            MaximumWarmupMilliseconds: Math.Max(minimumWarmupMs + 500, maximumWarmupMs),
                            MinimumWarmupBatches: Math.Max(3, warmupBatches),
                            MaximumWarmupBatches: Math.Max(40, warmupBatches * 4),
                            SettleQuietBatches: 2,
                            ConvergenceTolerance: 0.08,
                            RequireJitQuiescence: true)
                        : null;

                    var runReq = new RunRequest(workKey, Wire.Id("disasm-run"), workKey + "-block-0", scenario.Id, variant!,
                        operations, warmupBatches, true, !scenario.IsAsync, 0, ready,
                        DateTimeOffset.UtcNow.AddSeconds(maximumDurationSeconds),
                        WarmupPolicy: warmupPolicy);

                    var measurement = await ExecuteMeasuredAsync(runReq, deadlineToken, permit);
                    if (!measurement.Correct || !measurement.Quiescent)
                        throw new LabException("scenario_failed", measurement.Failure ?? "Scenario validation failed during JIT disassembly.");

                    await process.StandardInput.WriteLineAsync("shutdown");
                    process.StandardInput.Close();
                    await process.WaitForExitAsync(deadlineToken).WaitAsync(TimeSpan.FromSeconds(5), deadlineToken);
                    await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), deadlineToken);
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

            string disasmText = "";
            if (File.Exists(disasmFile))
            {
                var info = new FileInfo(disasmFile);
                if (info.Length > 16_777_216)
                    throw new LabException("resource_limit", "JIT disassembly output exceeds the 16 MiB budget; narrow method_filter.");
                disasmText = await File.ReadAllTextAsync(disasmFile, Encoding.UTF8, deadlineToken);
            }
            if (string.IsNullOrWhiteSpace(disasmText) && fallbackStdout.Length > 0)
                disasmText = fallbackStdout.ToString();
            disasmText = JitDisasmParser.StripSummaryLines(disasmText);
            var methods = JitDisasmParser.Parse(disasmText);
            return (disasmText, methods, resolvedRuntime, handshake?.Runtime?.EntryAssemblyHash);
        }
        finally
        {
            if (stagedDir is not null) await RemoveOwnedLaunchDirectoryAsync(stagedDir);
            if (Directory.Exists(workDir)) await OwnedDirectoryCleanup.DeleteAsync(Catalog.Root, workDir);
        }
    }

    public JitDisasmDiffResult DiffJitDisasm(string baselineResultId, string candidateResultId,
        string? methodSubstring = null, bool highestTierOnly = true)
    {
        var baseline = Record<JitDisasmResult>(baselineResultId, "jit_disasm_result");
        var candidate = Record<JitDisasmResult>(candidateResultId, "jit_disasm_result");

        var baseList = highestTierOnly ? JitDisasmParser.SelectHighestTierPerMethod(baseline.Methods) : baseline.Methods;
        var candList = highestTierOnly ? JitDisasmParser.SelectHighestTierPerMethod(candidate.Methods) : candidate.Methods;

        if (!string.IsNullOrEmpty(methodSubstring))
        {
            baseList = baseList.Where(m => m.MethodSignature.Contains(methodSubstring, StringComparison.OrdinalIgnoreCase)).ToArray();
            candList = candList.Where(m => m.MethodSignature.Contains(methodSubstring, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        var baseMap = baseList.GroupBy(m => m.MethodSignature, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(m => JitDisasmParser.NormalizeTierRank(m.Tier)).Last(), StringComparer.Ordinal);
        var candMap = candList.GroupBy(m => m.MethodSignature, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(m => JitDisasmParser.NormalizeTierRank(m.Tier)).Last(), StringComparer.Ordinal);

        var allKeys = baseMap.Keys.Union(candMap.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var diffs = new List<JitDisasmMethodDiff>(allKeys.Length);
        int matched = 0, baseOnly = 0, candOnly = 0, regressed = 0, improved = 0;

        foreach (string sig in allKeys)
        {
            bool hasB = baseMap.TryGetValue(sig, out var b);
            bool hasC = candMap.TryGetValue(sig, out var c);
            if (hasB && hasC)
            {
                matched++;
                int codeDelta = c!.CodeSizeBytes - b!.CodeSizeBytes;
                double? codePct = b.CodeSizeBytes > 0 ? Math.Round(codeDelta * 100.0 / b.CodeSizeBytes, 2) : null;
                int stackDelta = c.StackAllocBytes - b.StackAllocBytes;
                int zeroDelta = c.PrologZeroingBytes - b.PrologZeroingBytes;
                int refDelta = c.StackReferenceCount - b.StackReferenceCount;
                int boundsDelta = c.BoundsCheckCount - b.BoundsCheckCount;
                int allocDelta = c.AllocationHelperCount - b.AllocationHelperCount;
                int wbDelta = c.WriteBarrierCount - b.WriteBarrierCount;
                int castDelta = c.CastHelperCount - b.CastHelperCount;
                int getTypeDelta = c.GetTypeCallCount - b.GetTypeCallCount;
                int simdDelta = c.SimdInstructionCount - b.SimdInstructionCount;

                var bInl = new HashSet<string>(b.TopInlinedCallees ?? [], StringComparer.Ordinal);
                var cInl = new HashSet<string>(c.TopInlinedCallees ?? [], StringComparer.Ordinal);
                var addedInl = cInl.Except(bInl, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var removedInl = bInl.Except(cInl, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

                var flags = new List<string>();
                if (codeDelta > 0 && (codePct is >= 10.0 || codeDelta >= 256)) flags.Add("code_size_grew");
                if (stackDelta > 0) flags.Add("stack_frame_grew");
                if (zeroDelta > 0) flags.Add("prolog_zeroing_grew");
                if (allocDelta > 0) flags.Add("allocation_helpers_added");
                if (wbDelta > 0) flags.Add("write_barriers_added");
                if (boundsDelta > 0) flags.Add("bounds_checks_added");
                if (castDelta > 0) flags.Add("cast_helpers_added");
                if (getTypeDelta > 0) flags.Add("gettype_calls_added");
                if (c.VzeroupperCount > b.VzeroupperCount) flags.Add("vzeroupper_added");

                bool isImproved = flags.Count == 0 && (codeDelta < 0 || stackDelta < 0 || zeroDelta < 0 || allocDelta < 0 || wbDelta < 0 || boundsDelta < 0 || castDelta < 0 || getTypeDelta < 0 || simdDelta > 0);
                if (flags.Count > 0) regressed++;
                else if (isImproved) improved++;

                diffs.Add(new JitDisasmMethodDiff(
                    sig, "matched", b, c, codeDelta, codePct, stackDelta, zeroDelta, refDelta, boundsDelta,
                    allocDelta, wbDelta, castDelta, getTypeDelta, simdDelta, addedInl, removedInl, flags));
            }
            else if (hasB)
            {
                baseOnly++;
                diffs.Add(new JitDisasmMethodDiff(sig, "baseline_only", b, null, null, null, null, null, null, null, null, null, null, null, null, [], [], []));
            }
            else
            {
                candOnly++;
                diffs.Add(new JitDisasmMethodDiff(sig, "candidate_only", null, c, null, null, null, null, null, null, null, null, null, null, null, [], [], []));
            }
        }

        // Order matched regressions first, then largest absolute code size changes.
        diffs = diffs.OrderByDescending(d => d.RegressionFlags.Count)
            .ThenByDescending(d => Math.Abs(d.CodeSizeDelta ?? 0))
            .ThenBy(d => d.MethodSignature, StringComparer.Ordinal)
            .ToList();

        var result = new JitDisasmDiffResult(Wire.Id("jit-diff"), baselineResultId, candidateResultId,
            matched, baseOnly, candOnly, regressed, improved, diffs, DateTimeOffset.UtcNow);
        Catalog.Put(result.Id, "jit_disasm_diff", result);
        return result;
    }

    public async Task<object> ScoreDisasmFileAsync(string filePath, string? methodSubstring = null, bool highestTierOnly = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath) || !File.Exists(filePath))
            throw new LabException("invalid_path", "Field 'file_path' must be an existing fully qualified disassembly file.");
        var info = new FileInfo(filePath);
        if (info.Length > 16_777_216)
            throw new LabException("resource_limit", "Disassembly file exceeds the 16 MiB parsing budget.");
        string raw = await File.ReadAllTextAsync(filePath, Encoding.UTF8);
        string clean = JitDisasmParser.StripSummaryLines(raw);
        var parsed = JitDisasmParser.Parse(clean);
        var selected = highestTierOnly ? JitDisasmParser.SelectHighestTierPerMethod(parsed) : parsed;
        if (!string.IsNullOrEmpty(methodSubstring))
            selected = selected.Where(m => m.MethodSignature.Contains(methodSubstring, StringComparison.OrdinalIgnoreCase)).ToArray();

        var (promoted, diagnostics) = EvaluateTierPromotion(selected, tieredPgo: true);
        return new
        {
            file_path = Path.GetFullPath(filePath),
            total_parsed_blocks = parsed.Count,
            matched_methods = selected.Count,
            highest_tier_only = highestTierOnly,
            tier1_promoted = selected.Count > 0 ? (bool?)promoted : null,
            tier_diagnostics = diagnostics,
            totals = new
            {
                code_size_bytes = selected.Sum(m => m.CodeSizeBytes),
                stack_alloc_bytes = selected.Sum(m => m.StackAllocBytes),
                prolog_zeroing_bytes = selected.Sum(m => m.PrologZeroingBytes),
                stack_references = selected.Sum(m => m.StackReferenceCount),
                bounds_checks = selected.Sum(m => m.BoundsCheckCount),
                allocation_helpers = selected.Sum(m => m.AllocationHelperCount),
                write_barriers = selected.Sum(m => m.WriteBarrierCount),
                cast_helpers = selected.Sum(m => m.CastHelperCount),
                gettype_calls = selected.Sum(m => m.GetTypeCallCount),
                simd_instructions = selected.Sum(m => m.SimdInstructionCount)
            },
            methods = selected
        };
    }

    public async Task<object> QueryJitDisasmAsync(string resultId, string? methodSubstring = null, string? tierFilter = null,
        bool includeAsm = true, int maxAsmChars = 32768, bool highestTierOnly = true)
    {
        if (maxAsmChars is < 256 or > 49152)
            throw new LabException("resource_limit", "max_asm_chars must be within [256, 49152].");
        var result = Record<JitDisasmResult>(resultId, "jit_disasm_result");
        var artifact = Record<Artifact>(result.ArtifactId, "artifact");
        string fullText = includeAsm
            ? await File.ReadAllTextAsync(await Artifacts.VerifiedPathAsync(artifact), Encoding.UTF8)
            : "";

        var pool = highestTierOnly && string.IsNullOrEmpty(tierFilter)
            ? JitDisasmParser.SelectHighestTierPerMethod(result.Methods)
            : result.Methods;

        var filtered = pool.Where(m =>
            (string.IsNullOrEmpty(methodSubstring) || m.MethodSignature.Contains(methodSubstring, StringComparison.OrdinalIgnoreCase)) &&
            JitDisasmParser.MatchesTierFilter(m.Tier, tierFilter)).ToArray();

        int remainingChars = maxAsmChars;
        var items = new List<object>(filtered.Length);
        foreach (var m in filtered)
        {
            string? asm = null;
            bool truncated = false;
            if (includeAsm && m.TextOffset >= 0 && m.TextOffset + m.TextLength <= fullText.Length)
            {
                if (remainingChars <= 0)
                {
                    truncated = true;
                }
                else
                {
                    int take = Math.Min(m.TextLength, remainingChars);
                    asm = JitDisasmParser.StripSummaryLines(fullText.Substring(m.TextOffset, take));
                    truncated = take < m.TextLength;
                    remainingChars -= take;
                }
            }
            items.Add(new
            {
                summary = m,
                asm,
                asm_truncated = truncated
            });
        }

        return new
        {
            result_id = result.Id,
            method_filter = result.MethodFilter,
            scenario_id = result.ScenarioId,
            variant = result.Variant,
            runtime_version = result.RuntimeVersion,
            tiered_pgo = result.TieredPgo,
            tier1_promoted = result.Tier1Promoted,
            tier_diagnostics = result.TierDiagnostics,
            artifact_id = result.ArtifactId,
            total_methods = result.MethodCount,
            matched_methods = filtered.Length,
            highest_tier_only = highestTierOnly && string.IsNullOrEmpty(tierFilter),
            methods = items
        };
    }

    private static void ValidateJitMethodFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter.Length > 256 ||
            filter.Any(c => c < 0x20 || c > 0x7E || c == ';'))
        {
            throw new LabException("invalid_request", "method_filter must be 1..256 printable ASCII characters without semicolons.");
        }
    }

    private static string ValidateManagedExecutable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) ||
            !executablePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executablePath))
        {
            throw new LabException("invalid_path", "executable_path must be an existing fully qualified .dll file.");
        }
        string full = Path.GetFullPath(executablePath);
        string config = Path.ChangeExtension(full, ".runtimeconfig.json");
        string deps = Path.ChangeExtension(full, ".deps.json");
        if (!File.Exists(config) || !File.Exists(deps))
        {
            throw new LabException("invalid_build", "Managed executable requires adjacent .runtimeconfig.json and .deps.json files.");
        }
        return full;
    }

    private static (string RuntimeVersion, string RollForward) ReadRuntimeConfig(string configPath)
    {
        if (new FileInfo(configPath).Length > 1048576)
            throw new LabException("resource_limit", "Runtime configuration exceeds 1 MiB.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath), new JsonDocumentOptions { MaxDepth = 32 });
            var options = doc.RootElement.GetProperty("runtimeOptions");
            string rollForward = options.TryGetProperty("rollForward", out var rf) ? rf.GetString() ?? "Minor" : "Minor";
            if (rollForward.Equals("Disable", StringComparison.OrdinalIgnoreCase) &&
                Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD") is { Length: > 0 } envRollForward)
            {
                rollForward = envRollForward;
            }
            if (options.TryGetProperty("framework", out var fw) && fw.TryGetProperty("version", out var v) && v.GetString() is { } ver)
                return (ver, rollForward);
            if (options.TryGetProperty("frameworks", out var fws))
            {
                foreach (var item in fws.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var name) && name.GetString() == "Microsoft.NETCore.App" &&
                        item.TryGetProperty("version", out var iv) && iv.GetString() is { } iver)
                        return (iver, rollForward);
                }
            }
            return (RuntimeSupport.Current, rollForward);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LabException("invalid_build", "Target runtimeconfig.json is malformed.");
        }
    }

    private static async Task<TargetIdentity> ReadTargetReadinessAsync(StreamReader reader, StringBuilder preReadinessLines, CancellationToken cancellation)
    {
        while (true)
        {
            string line = await BoundedLineAsync(reader, cancellation);
            if (line.StartsWith("{\"id\":\"target-", StringComparison.Ordinal))
                return Wire.Deserialize<TargetIdentity>(line);
            if (preReadinessLines.Length + line.Length < 4 * 1024 * 1024)
            {
                preReadinessLines.AppendLine(line);
            }
        }
    }

    private static async Task DrainCaptureAsync(StreamReader reader, StringBuilder captured, CancellationToken cancellation)
    {
        char[] buffer = new char[4096];
        long total = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) > 0)
        {
            total += count;
            if (total > 16_777_216) throw new LabException("resource_limit", "Owned process stdout exceeds 16 MiB.");
            if (captured.Length + count <= 16_777_216) captured.Append(buffer, 0, count);
        }
    }
}

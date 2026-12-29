# Playbook: JIT, CPU Pipelines, Bounds & Branches (`JIT`)

Targets CoreCLR RyuJIT Tier 1 code generation: eliminating array/span range checks and index sign-extension, keeping hot methods inlineable, leveraging Dynamic PGO and startup-frozen constants, breaking loop-carried dependency chains, and resolving branch mispredictions.

## 1. Bounds-Check Elimination & x64 Addressing

### `JIT-01` — Local Array Capture, Unsigned Bounds Idiom & Highest-Index Pre-Check
- **Clue:** Tier 1 disassembly (`lab.inspect` `native`) shows `cmp reg, [rax+8]` + `jae CORINFO_HELP_RNGCHKFAIL` inside a hot loop, or repeated `mov` reloads of an instance field `_items` because the JIT cannot prove `_items` was not mutated/aliased across calls or writes.
- **C# Experiment:**
  1. **Copy field reference to a local before the loop** (`T[] arr = _items;` — copies the 8-byte reference, not the elements) and bound the loop by `arr.Length` (never `_count` without slicing first!).
  2. **Slice once up front:** `Span<T> span = _items.AsSpan(start, count);` validates `start` and `count` once and gives the loop a fixed `.Length`.
  3. **Unsigned single-branch guard:** `(uint)index < (uint)span.Length` checks both `index >= 0` and `index < Length` in a single unsigned `cmp` + `jae`.
  4. **Highest-index pre-validation for fixed/strided accesses:** Validate the highest index up front so RyuJIT range analysis can prove lower non-negative offsets (`[0]`, `[1]`, `[2]`, `[3]`) are in-bounds:
     ```csharp
     var arr = _buffer; // Local capture prevents field reload per iteration
     if ((uint)(offset + 3) >= (uint)arr.Length || offset < 0)
         ThrowOutOfRange();
     // RyuJIT sees offset >= 0 and offset + 3 < arr.Length -> 4 loads, 0 inner range checks
     return arr[offset] + arr[offset + 1] + arr[offset + 2] + arr[offset + 3];
     ```
- **Verify / Trap:** Prove `offset + 3` cannot integer-overflow (e.g., `(uint)offset > (uint)(arr.Length - 4)` when `arr.Length >= 4`). Always inspect Tier 1 assembly—modern RyuJIT may already eliminate the check in simple `for (int i = 0; i < arr.Length; i++)` loops, making manual workarounds redundant. Preserve observable exception type/order when required.

### `JIT-02` — GC-Tracked Byref Iteration & `nuint` Indexing (Eliminating `movsxd`)
- **Clue:** Complex multi-array or strided indexing where RyuJIT still emits `CORINFO_HELP_RNGCHKFAIL` or 32-to-64-bit sign-extension instructions (`movsxd rdx, edx`) on every array access on x64.
- **C# Experiment:**
  - **Eliminate `movsxd` safely:** Index with `nuint` (or `(nint)(uint)i` when `i >= 0` is guaranteed) so the index is zero-extended natively in 64-bit registers without `movsxd`.
  - **Managed byref arithmetic (`MemoryMarshal` + `Unsafe.Add`):** Obtain a GC-tracked `ref T` (unlike `fixed` pointers, GC updates `ref T` automatically during compaction without pinning!):
    ```csharp
    static int DotProductUnchecked(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        if (a.Length != b.Length)
            ThrowLengthMismatch();

        ref int ra = ref MemoryMarshal.GetReference(a);
        ref int rb = ref MemoryMarshal.GetReference(b);
        int sum = 0;
        nuint len = (nuint)a.Length;
        for (nuint i = 0; i < len; i++)
            sum += Unsafe.Add(ref ra, i) * Unsafe.Add(ref rb, i);
        return sum;
    }
    ```
- **Verify / Trap:** Only adopt `Unsafe.Add` when safe `Span<T>` slicing leaves a **verified assembly + timing gap**! (`MemoryMarshal.GetReference` + `Unsafe.Add` compiles without `/unsafe` and is permitted in safe mode once verified; raw `fixed` / `T*` pointers require `unsafe` mode—consult the user first.) Never dereference `GetArrayDataReference` / `GetReference` on an empty span (`len == 0`), keep intermediate `ref` offsets inside valid object bounds (`Unsafe.Add` counts *elements*, `Unsafe.AddByteOffset` counts *bytes*), and never assume `Unsafe.AsPointer` pins movable GC memory (`GC.KeepAlive` prevents collection, **not** compaction/relocation!).

### `JIT-03` — Extract Cold Throw Blocks (`[DoesNotReturn]` Throw Helpers)
- **Clue:** Small hot properties, Span indexers, or parsers fail to inline into callers because `throw new ArgumentOutOfRangeException($"...")` bloats IL size, allocates string formatting temporaries, and forces stack-frame prolog/epilog generation.
- **C# Experiment:** Move `throw` statements into dedicated static cold helpers marked `[DoesNotReturn]` and `[MethodImpl(MethodImplOptions.NoInlining)]`:
  ```csharp
  [DoesNotReturn]
  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void ThrowOutOfRange() =>
      throw new ArgumentOutOfRangeException();
  ```
- **Verify / Trap:** `[DoesNotReturn]` tells RyuJIT that control never merges back after the call, moving the call block to the cold tail of the method (`int3` after `call`) and dramatically shrinking the hot path's inlining budget. Confirm with the `jit-and-contention-diagnostic` profile: `lab.query` `jit_inlining` should stop listing the helper's caller with a `FailReason` such as `too many il bytes` / `unprofitable inline`.

### `JIT-03b` — Inspect Tier 1 x64 Assembly to Minimize Code Size & Reduce Lines of Code
- **Clue:** Tier 1 x64 disassembly (`capture_jit_disasm` / `compare_jit_disasm` / `lab.inspect` `native`) reveals large `code_size_bytes`, long instruction listings (excess lines of x64), duplicated branches/epilogs, redundant moves/zero-extensions/sign-extensions (`movsxd`), prolog stack zeroing (`prolog_zeroing_bytes`), register spills (`[rsp+...]`), repeated field reloads, or hot methods failing to inline (`too many il bytes` / `unprofitable inline`) and overflowing the CPU Decoded I-Cache (µop-cache) or L1I cache.
- **Mechanism:** Every extra x64 instruction consumes front-end decode bandwidth, L1I/µop-cache capacity, branch-predictor entries, and RyuJIT inlining budget. Simplifying C# control flow and shaving redundant x64 lines often improves both single-loop throughput (fewer µops retired, less register pressure) and whole-program speed (more hot callers fit in L1I/µop-cache and inline cleanly).
- **C# Experiment (Shrink Both x64 Assembly and Unnecessary Source Bloat):**
  1. **Diff x64 line-by-line on every pass:** Run `compare_jit_disasm` (`dotnetlab disasm <ws> <base> "<filter>" --diff <cand>`) and inspect the actual x64 listing—not just summary counters. Actively look for ways to reduce `code_size_bytes` and total x64 instruction lines on the hot path.
  2. **Eliminate redundant x64 instructions:** Hoist repeated field loads and bounds checks (`JIT-01`), index with `nuint` to drop `movsxd` (`JIT-02`), collapse duplicate error/throw paths into cold `[DoesNotReturn]` helpers (`JIT-03`), watch `prolog_zeroing_bytes` (`MEM-02`; `[SkipLocalsInit]` requires `unsafe` mode—consult the user first if prolog zeroing is material), and replace manual byte-shift/OR chains with single-instruction wide loads/stores (`MEM-12`).
  3. **Reduce lines of code and control-flow complexity:** Prefer tighter, simpler C# over speculative fast-path duplication, redundant guards, or excessive unrolling (`JIT-10`) that balloons both source lines and emitted x64 without a measured win. Avoid `[MethodImpl(MethodImplOptions.AggressiveInlining)]` on medium/large callees when it multiplies caller `code_size_bytes`.
  4. **Outline genuinely cold code:** Move rare fallback, formatting, logging, or error paths into `[MethodImpl(MethodImplOptions.NoInlining)]` helpers so the hot x64 path stays minimal and straight-line.
- **Verify / Trap:**
  - Smaller x64 is **not** automatically faster if shrinking code reintroduces range checks, prevents vectorization (`SIMD-01..18`), destroys needed ILP accumulators (`JIT-09`), or replaces an inlined leaf helper with a hot `call` inside a SIMD loop (triggering `vzeroupper` + register spills, `SIMD-18`).
  - Always pair before/after x64 size/line inspection (`code_size_bytes`, instruction count) with controlled timing (`screen` / `compare_builds` / `lab.compare`), and favor the smaller x64 + fewer lines of C# whenever timing is equivalent or better.

---

## 2. Inlining, Specialization, Structs & Frozen Configuration

### `JIT-04` — Devirtualization, `sealed` Types & Tiered Dynamic PGO
- **Clue:** Interface/virtual dispatch (`call qword ptr [rax+...]`) inside hot loops blocking inlining, constant propagation, escape analysis, and vectorization.
- **C# Experiment:**
  - Seal concrete leaf classes (`public sealed class ...`) and type local/field variables as concrete types when polymorphism is unnecessary.
  - Ensure **Tiered Compilation + Dynamic PGO** (`TieredPGO=1`, default since `.NET 8`) has warmed the path on representative inputs so RyuJIT emits guarded devirtualization (`cmp [rcx], MethodTable; jne slowPath`) and inlines the dominant type!
  - In `.NET 10+`, RyuJIT performs expanded stack allocation (escape analysis) for small fixed arrays and delegates when callees devirtualize and inline—re-check assembly before adding manual unsafe code.
- **Verify / Trap:** **Avoid blanket `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`!** Skipping Tier 0 bypasses Tier 0 instrumentation and **disables Dynamic PGO** for that method, often regressing steady-state throughput by 10–30%. Test `[MethodImpl(MethodImplOptions.AggressiveInlining)]` selectively only on proven tiny leaf helpers, watching for I-cache bloat.

### `JIT-04b` — `.NET 9–11` RyuJIT Escape Analysis & Object/Array/Closure Stack Allocation
- **Clue:** `capture_jit_disasm` still shows `CORINFO_HELP_NEWFAST` or `CORINFO_HELP_NEWARR_1_VC` (`allocation_helper_count > 0`) for a small local `new MyClass()`, delegate closure, boxed struct, or small fixed-length `new T[4]` on `.NET 9` / `.NET 10` / `.NET 11`.
- **Mechanism:** Modern RyuJIT (`.NET 9–11`) performs object, delegate/closure, and small fixed-size array escape analysis **after** inlining and guarded devirtualization, promoting proven non-escaping heap allocations directly onto the stack frame (`allocation_helper_count` drops to `0`)!
- **C# Experiment (Remove Escape Blockers):**
  1. **Ensure callees inline and devirtualize:** Passing a local object/array/delegate to any **non-inlined** method or un-devirtualized interface/virtual call forces RyuJIT to assume the reference escapes. Seal leaf implementations (`JIT-04`), extract cold throw blocks (`JIT-03`) so callees fit inlining budgets, and let Dynamic PGO warm the call site.
  2. **Eliminate escaping stores:** Do not store the short-lived reference into an instance/static field, heap array slot, `ref`/`out` parameter, or `async`/`yield` state machine; keep array lengths small compile-time constants when targeting array stack allocation (or use explicit `stackalloc` / `[InlineArray(N)]`, `MEM-02`/`MEM-17`, when stack allocation must be guaranteed unconditionally).
  3. **Split cold escaping paths:** If an object only escapes on a rare slow/error branch, construct it *inside* that cold branch rather than allocating up front on the hot path.
- **Verify / Trap:** Confirm in `capture_jit_disasm` (`Tier1` with `tiered_pgo: true`) that `allocation_helper_count` drops to `0` and check `stack_alloc_bytes` / `prolog_zeroing_bytes` to ensure stack frame growth does not bloat prolog zeroing (`[SkipLocalsInit]` requires `unsafe` mode—consult the user before enabling `/unsafe`) or overflow deep recursion. Types with finalizers cannot be stack-allocated.

### `JIT-05` — Zero-Cost Generic `struct` Policy Specialization
- **Clue:** Passing `Func<T, TResult>` delegates, closures (`<>c__DisplayClass`), or `interface` instances into a tight inner loop (e.g., custom pixel blitter, comparer, filter, or math operator) causing millions of indirect calls per second.
- **C# Experiment:** Parameterize the kernel over an `interface`-constrained **value type** (`where TOp : struct, IOperation`). For `struct` type arguments, CoreCLR generates **dedicated unshared native code per `TOp`**, completely devirtualizing and inlining `TOp` methods with zero heap allocation and zero indirect branch:
  ```csharp
  internal interface ITransform { int Apply(int x); }
  internal readonly struct ScaleAdd(int scale, int bias) : ITransform
  {
      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public int Apply(int x) => x * scale + bias;
  }

  static void Map<TOp>(Span<int> data, TOp op) where TOp : struct, ITransform
  {
      for (int i = 0; i < data.Length; i++)
          data[i] = op.Apply(data[i]); // 100% direct + inlined in Tier 1; SIMD-eligible
  }
  ```
- **Verify / Trap:** Each distinct `struct` `TOp` compiles its own native method body—keep the number of specializations bounded to protect JIT time and I-cache footprint.

### `JIT-06` — `readonly struct`, `readonly` Members & `in` / `ref readonly` Copies
- **Clue:** Hidden defensive copies (`vmovdqu`/`movups` stack copies before every method/property call) when reading `readonly` fields, `in` parameters, or `ref readonly` locals of non-`readonly` structs, or copying wide structs ($> 16\text{--}24$ bytes) by value on every call.
- **Why GC counters miss it:** Defensive copies live on the stack, so `allocated_bytes_per_operation` stays at `0 B` while CPU cost rises. Only **caller** Tier 1 assembly reveals them—use `lab.run` `capture_jit_disasm` (it sees inlined callers and generic instantiations).
- **C# Experiment:**
  - Mark immutable value types `readonly struct` (or mark pure getters/methods `readonly`) to eliminate hidden defensive copies immediately.
  - For wide structs ($> 16\text{--}32$ bytes), compare `in T` / `ref readonly T` parameter/return passing against by-value passing.
- **ABI facts that decide the winner:**
  - **Windows x64:** structs of exactly 1/2/4/8 bytes travel in one register; **everything else** (including a 12- or 16-byte struct) is copied by the caller to the stack and passed by hidden pointer—`in` often wins earlier on Windows.
  - **Linux/macOS System V x64:** structs $\le 16$ bytes travel in up to 2 registers—by-value usually wins up to 16 bytes.
  - **Arm64:** $\le 16$ bytes (and HFA/HVA up to 4 floats/vectors) travel in registers.
- **Verify / Trap:**
  - Passing tiny structs by `in` adds an indirection and forces the caller's local to have an address (`lvAddrExposed`): the JIT must home it to the stack instead of keeping its fields in registers (no struct promotion), and a narrow-store → wide-load reload can hit a store-forwarding stall. Small structs are usually **faster by value**.
  - Measure on the target OS—the ABI differs, so a Windows win is not a Linux win.

### `JIT-06b` — `readonly ref struct` Cursors, `scoped` & `allows ref struct`
- **Clue:** A hot parser/tokenizer/reader keeps re-slicing a `ReadOnlySpan<T>` (`span = span[1..]` writes both pointer and length every step), or wraps a span in a `class` / ordinary struct (heap or boxing), or generic helpers reject `Span<T>` arguments.
- **C# Experiment:**
  - Encapsulate cursor state in a `ref struct` (stack-only, can hold `Span<T>` / `ref` fields, never boxed, never captured). Make it `readonly ref struct` when all state is fixed after construction so members need no defensive copies.
  - **Two-`ref` cursor (C# 11+ `ref` fields):** hold `ref byte _cur` + `ref byte _end` and advance with `Unsafe.Add` / test with `Unsafe.IsAddressLessThan(ref _cur, ref _end)`—one register update per step instead of re-writing span pointer + length. Only keep it when `capture_jit_disasm` shows fewer instructions **and** timing improves.
  - **`scoped`:** mark span parameters/locals `scoped` when they never escape, so callers can pass `stackalloc` slices without the compiler rejecting it (prefer this over `unsafe` workarounds).
  - **C# 13 / .NET 9+ `allows ref struct`:** `static int Count<T>(T reader) where T : IReader, allows ref struct` gets one specialized, devirtualized body per struct type argument (same mechanism as `JIT-05`)—zero boxing for `ref struct` readers.
- **Verify / Trap:** `ref struct` cannot cross `await`/`yield` or be stored in fields of normal types. Re-slicing safe spans is often already optimal—raw two-`ref` cursors drop bounds checks, so prove `_cur` never passes `_end` (and never read from an empty span's reference) with differential tests.

### `JIT-07` — Cached Typed Delegates (`CreateDelegate`) & Function Pointers (`delegate*` Requires `unsafe` Mode)
- **Clue:** `MethodInfo.Invoke` (array allocation + boxing + reflection checks), `Activator.CreateInstance`, or dynamic expression compilation on hot paths.
- **C# Experiment:** Resolve reflection **once** and cache a strongly typed `Func<...>` / `Action<...>` via `methodInfo.CreateDelegate<Func<TArg, TResult>>()` or compiled `Expression<TDelegate>` (safe-mode compatible). In **`unsafe` mode only** (consult the user first in safe mode), test static `delegate*<TArg, TResult>` function pointers where unmanaged/static dispatch fits.
- **Verify / Trap:** Indirect calls through delegates/function pointers still inhibit cross-call inlining unless guarded/specialized; cache delegates per type/key without capturing per-call closures.

### `JIT-08` — Startup-Frozen `static readonly` Flags for Dead-Code Elimination
- **Clue:** Process-wide configuration switches (`AppContext.TryGetSwitch`, telemetry/diagnostics flags, environment modes) checked on every hot iteration, or allocating diagnostic arguments even when disabled.
- **C# Experiment:** Capture primitive (`bool`/`int`) startup flags inside a **non-generic** `static` class with an **explicit static constructor** (suppressing `beforefieldinit`), force initialization via `RuntimeHelpers.RunClassConstructor` *before* any hot caller is JIT-compiled, and place all feature-only argument preparation inside `if (StartupFlags.DiagEnabled)`:
  ```csharp
  internal static class StartupFlags
  {
      internal static readonly bool TelemetryEnabled;
      static StartupFlags() =>
          TelemetryEnabled = AppContext.TryGetSwitch("MyApp.Telemetry", out bool on) && on;
  }
  // During startup, AFTER configuring switches and BEFORE invoking hot methods:
  RuntimeHelpers.RunClassConstructor(typeof(StartupFlags).TypeHandle);
  ```
- **Verify / Trap:** CoreCLR Tier 1 folds initialized `static readonly` primitive fields into JIT compile-time constants and **deletes the disabled `if` branch completely**! Keep the holder non-generic, note that a `static readonly MyOptions` reference does *not* freeze mutable properties on `MyOptions`, never use for runtime-mutable toggles, and note Native AOT cannot specialize startup values post-compile. Verify both `true` and `false` in separate processes via `lab.inspect` `native`.

---

## 3. CPU Dependency Chains, Loop Structure & Branch Prediction

### `JIT-09` — Break Loop-Carried Recurrences with Multiple Independent Accumulators
- **Clue:** Scalar or SIMD reduction (`sum += a[i]`, `hash = hash * P + b[i]`, min/max, dot product) running at 1 element per 3–5 cycles despite multiple idle CPU execution ports.
- **Mechanism:** An instruction with latency $L$ and reciprocal throughput $R$ fed by $K$ independent chains takes at least $\max(R, L / K)$ cycles per op (e.g., Skylake/Zen `VMULSD`/`VADDSD` with $L = 4, R = 0.5$ needs $K = \lceil 4 / 0.5 \rceil = 8$ independent chains to saturate throughput; integer `ADD` with $L = 1, R = 0.25$ benefits from $K = 4$ chains).
- **C# Experiment:** Unroll by 4 and accumulate into 4 independent locals (`s0`, `s1`, `s2`, `s3`), combining `(s0 + s1) + (s2 + s3)` once after the loop:
  ```csharp
  long s0 = 0, s1 = 0, s2 = 0, s3 = 0;
  int i = 0, limit = span.Length - 3;
  for (; i < limit; i += 4)
  {
      s0 += span[i];
      s1 += span[i + 1];
      s2 += span[i + 2];
      s3 += span[i + 3];
  }
  long total = (s0 + s1) + (s2 + s3);
  for (; i < span.Length; i++) total += span[i];
  ```
- **Verify / Trap:** **Floating-point reassociation (`float`/`double`) changes rounding order, cancellation, and NaN propagation!** Only reassociate FP reductions when the application's numerical tolerance permits it (note `TensorPrimitives.Sum` / SIMD reductions already use multi-lane parallel accumulation). Too many accumulators ($> 8\text{--}12$ on x64) spill registers to the stack—inspect Tier 1 assembly for `[rsp+...]` spills.

### `JIT-10` — Software Pipelining & Controlled Loop Unrolling vs µop-Cache
- **Clue:** Dependent load -> compute -> store chain stalling on L1/L2 load-to-use latency (4–14 cycles), or loop counter/branch overhead dominating tiny 2–3 instruction loop bodies.
- **C# Experiment:** Load the next iteration's input early or interleave 2–4 independent items per loop step; test modest unroll factors ($2\times$ or $4\times$).
- **Verify / Trap:** Over-unrolling ($8\times$–$16\times$) overflows the CPU Decoded I-Cache (µop cache / loop stream detector) and harms short inputs with long scalar tails! Measure both tiny and large $N$.

### `JIT-11` — Loop Unswitching (Hoisting Loop-Invariant Mode Branches)
- **Clue:** `if (options.IgnoreCase)` or `switch (mode)` tested on every iteration when `mode` cannot change during the loop.
- **C# Experiment:** Hoist the invariant branch outside the loop and dispatch to 2–3 specialized tight loops (or use `JIT-05` generic `struct` policy specialization so you write the loop once in C# while the JIT emits separate branch-free bodies!).
- **Verify / Trap:** Prove no callback or aliased write inside the loop can mutate `mode`; check code-size growth.

### `JIT-12` — Branch Predictability, Common-Case Fall-Through & Opcode Dispatch
- **Clue:** Heavy branch mispredictions (~15–20 cycle pipeline flush per miss) on random/unpredictable predicates, or bytecode/tag/parser dispatch loops.
- **C# Experiment:**
  - Remember: **50% taken != 50% mispredicted!** (`T,F,T,F,...` is ~0% miss on modern TAGE predictors; random 50% coin-flip is ~50% miss). Test both skewed/clustered and random-50% distributions.
  - Shorten the data dependency chain feeding the branch condition so mispredictions resolve earlier.
  - For skewed tagged data (e.g., 90% ASCII fast-path, 10% escape/UTF-8), put the fast path first so common fall-through executes straight-line code; compare ordered `if`/`else` vs `switch` jump tables (`JMP [table + idx*8]`, which have indirect branch target prediction cost and lose per-case inlining if factored out).
- **Verify / Trap:** Source block order does not guarantee machine-code block order—Dynamic PGO reorders basic blocks based on observed profile counts, so always verify Tier 1 layout under realistic warm-up!

### `JIT-13` — Branchless Conditional Select (`CMOV` / `CSEL`) & Bitmask Arithmetic
- **Clue:** Truly unpredictable (~30–70% random) predicate selecting between two cheap, already-available scalar values (`min`/`max`, conditional increment, clamp, lookup fallback).
- **C# Experiment:** Compare `if` against ternary `?:`, `Math.Min`/`Max`/`Clamp`, conditional integer add, or explicit bitmasks:
  ```csharp
  // Branchless conditional count (avoids Jcc misprediction on random data)
  count += value > threshold ? 1 : 0; // Inspect Tier 1 for SETG / ADD vs JLE

  // Explicit bitmask select when ?: still lowers to a branch:
  int mask = -(condition ? 1 : 0); // 0xFFFFFFFF if true, 0 if false
  int selected = b ^ ((a ^ b) & mask);
  ```
- **Verify / Trap:**
  - **Rule of thumb:** Branchless wins only when $\text{extra branchless work} < P(\text{miss}) \times \text{miss penalty}$. On predictable (>95% or <5%) data, a predicted branch is **faster** than `CMOV`/`CSEL` because `CMOV` converts a control dependency into a **strict data dependency** on *both* inputs!
  - **Safety:** Never convert short-circuiting guards (`x != 0 ? a / x : 0` or `idx < arr.Length ? arr[idx] : 0`) into eager evaluation of both sides! Note also `Math.Abs(int.MinValue)` overflows, and FP `x * 0.0` turns `NaN`/`Infinity` into `NaN`.

### `JIT-14` — Scalar Strength Reduction & Fused Multiply-Add (`FMA`)
- **Clue:** Integer `DIV`/`IDIV` (10–40+ cycles latency) by runtime-invariant divisors inside loops, power-of-two `%` on signed integers, or separate `a * b + c` FP chains.
- **C# Experiment:**
  - Compile-time constant divisors are already strength-reduced by RyuJIT (`IMUL` + shift). When a divisor is **runtime-variable but loop-invariant** (e.g., grid width or hash modulus), replace `% width` in inner loops with incremental wrap (`if (++x == width) x = 0;`), power-of-two unsigned mask (`(uint)idx & mask`), or precomputed fast-mod multiplier (Lemire fastmod).
  - Use `Math.FusedMultiplyAdd(a, b, c)` / `MathF.FusedMultiplyAdd` (`VFMADD*` / `FMADD`) when single-rounding fused multiply-add is numerically permitted.
- **Verify / Trap:** Signed `x % 8` is negative for `x < 0`, whereas `x & 7` is non-negative—only mask unsigned or proven non-negative values! `FusedMultiplyAdd` computes $\text{rn}(a \cdot b + c)$ with a single rounding rather than two, which can alter exact bit-for-bit FP outputs.


---

## 4. Generic Equality & Exception-Free Hot Paths

### `JIT-15` — Unboxed Generic Value-Type Equality & Hashing
- **Clue:** Hot `Dictionary<TKey, TValue>` / `HashSet<T>` lookups or `List<T>.Contains` / `IndexOf` / `Remove` using struct keys/elements without typed equality; object-based comparisons, per-lookup allocations, or expensive collision chains. Missing `IEquatable<T>` is a clue, not proof of boxing or reflection on every comparison: overrides, custom comparers, and runtime specializations affect the path.
- **C# Experiment:**
  - For owned struct types, implement `IEquatable<T>` with direct comparisons of identity fields, a matching `Equals(object?)`, `GetHashCode`, and equality operators. A `readonly record struct` is a concise baseline when all instance fields define identity; hand-write equality for a key subset or custom field semantics. Keep equality-relevant state immutable while stored in a hash collection.
  - Use `EqualityComparer<T>.Default` in generic helpers; constrain `where T : IEquatable<T>` only when the API contract permits it. Keep custom comparer semantics intact. For external types, supply `IEqualityComparer<T>` to dictionaries/sets; `List<T>.Contains`, `IndexOf`, and `Remove` have no comparer overload.
  - Start composite hashes with `HashCode.Combine` over the same identity fields. For custom string equality, use the same `StringComparer` for equality and hashing. Measure collision-heavy and representative key distributions, hit/miss ratios, and complete lookup cost; a cheaper hash can lose overall through extra equality calls.
  - For a small vector key with exact component equality, use this baseline:
    ```csharp
    using System;

    public readonly struct VectorKey : IEquatable<VectorKey>
    {
        public float X { get; }
        public float Y { get; }
        public float Z { get; }

        public VectorKey(float x, float y, float z) => (X, Y, Z) = (x, y, z);

        public bool Equals(VectorKey other) =>
            X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);

        public override bool Equals(object? obj) => obj is VectorKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
        public static bool operator ==(VectorKey left, VectorKey right) => left.Equals(right);
        public static bool operator !=(VectorKey left, VectorKey right) => !left.Equals(right);
    }
    ```
- **Verify / Trap:** There is no universally fastest equality implementation. Order cheap, discriminating field checks first only when semantics permit; compare short-circuit `&&` against alternatives using actual match distributions. Do not replace semantic equality with raw memory comparison: padding, reference fields, NaNs, and signed zero can invalidate it. `float.Equals` treats NaNs as equal and signed zeros as equal; epsilon proximity is generally non-transitive and unsuitable as hash-key equality. Validate reflexivity, symmetry, transitivity, equal-value hash consistency, default values, and object/operator agreement. Measure allocations and optimized caller code on the target runtime; assigning a struct to an interface variable can itself box. Cached hashes enlarge keys and require immutable state; do not persist process-dependent `HashCode` results or add inlining attributes without evidence.
- **References:** [IEquatable<T>](https://learn.microsoft.com/en-us/dotnet/api/system.iequatable-1), [HashCode](https://learn.microsoft.com/en-us/dotnet/api/system.hashcode), [Unity vector equality and hashing case study](https://blog.tedd.no/2018/01/13/speeding-up-unitys-vector-in-lists-dictionaries/).

### `JIT-16` — Exception-Free Hot Paths (`Try*`, `OperationStatus`)
- **Clue:** `try { int.Parse(...) } catch (FormatException)` inside per-record loops, `KeyNotFoundException` / `InvalidCastException` used as control flow, or traces showing `FirstChanceException` storms. A thrown .NET exception costs roughly 10–50 µs (stack trace capture + unwinding)—thousands of times more than a branch.
- **C# Experiment:** Use `int.TryParse(ReadOnlySpan<char>, ...)`, `Utf8Parser.TryParse`, `IUtf8SpanParsable<T>.TryParse`, `Dictionary.TryGetValue`, `is` / `as` patterns, and APIs returning `System.Buffers.OperationStatus` (`Done`, `NeedMoreData`, `DestinationTooSmall`, `InvalidData`) so malformed or partial input stays on a cheap branch.
- **Verify / Trap:** Keep exceptions for truly exceptional, caller-visible failures and preserve the public contract (exception type/message where callers depend on it). Benchmark the realistic invalid-input ratio—`Try*` versions of the valid path are usually equal, so the win scales with how often input is bad.

### `JIT-17` — Typed Struct Ordering for Sorts & Binary Search
- **Clue:** Hot `List<T>.Sort`, `Array.Sort`, binary searches, or sorted collections using object-based `IComparable.CompareTo(object)` on struct elements, comparer dispatch, or comparison-related allocations.
- **C# Experiment:** Implement `IComparable<T>` when the type has a natural order, or supply `IComparer<T>` / a comparison delegate for an operation-specific order. Compare fields lexicographically with `CompareTo` and return the first nonzero result; avoid integer subtraction, which can overflow and reverse the order. Use the same ordering for sorting and subsequent binary searches. `IEquatable<T>` serves equality-based operations and does not provide ordering.
- **Verify / Trap:** Preserve transitivity, comparison sign symmetry, tie handling, and required sort stability. Sorted sets/dictionaries treat comparison result zero as key equivalence, so an order that omits identity fields can collapse distinct keys. Define floating-point NaN and string/culture semantics explicitly. Measure comparison counts, copies, dispatch, allocations, and whole-operation time under representative and adversarial input; do not assume typed interfaces guarantee inlining on every runtime.
- **Reference:** [IComparable<T>](https://learn.microsoft.com/en-us/dotnet/api/system.icomparable-1).

### `JIT-18` — Primary-Constructor Capture & Initialization Order
- **Clue:** Refactoring constructor-body assignments to primary-constructor parameters or field initializers, especially when base constructors invoke virtual members, retain callbacks, or start timers/workers; unexpected closures or duplicate captured state.
- **C# Experiment:** Inspect lowered constructor IL and generated fields before treating the forms as equivalent. For classes, captured primary-constructor parameter fields are assigned before the base constructor runs, as are instance field initializers; assignments in a regular derived constructor body run after the base constructor returns. A lambda capturing a regular constructor parameter can see that parameter while a derived field assigned in the constructor body still has its default value.
- **Storage / Lifetime:** Parameters used by instance members can require hidden instance fields; passing a parameter only to the base constructor does not by itself require a derived capture. Captured class parameters are mutable, not implicitly readonly. For immutable state, initialize an explicit field (`private readonly int? _count = count;`) and have members read that field. Avoid also capturing the parameter in members: `CS9124` warns about duplicate parameter/initializer storage, and `CS9107` warns about capture combined with forwarding to a base constructor that may also store it. Inspect lambda captures separately rather than assuming a primary constructor eliminates closures.
- **Verify / Trap:** Preserve initialization, validation, exception, and callback order. Early field availability does not make virtual calls during construction or publication to another thread safe: other state can still be uninitialized. Prefer starting callbacks/timers after construction when the contract permits it. Validate constructor-visible values and lifetime behavior; measure generated storage, allocations, and construction cost only when material. Primary constructors have no inherent speed advantage.
- **References:** [Primary constructors](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/tutorials/primary-constructors), [Initialization and capture specification](https://github.com/dotnet/csharplang/blob/main/proposals/csharp-12.0/primary-constructors.md), [Initialization-order case study](https://steven-giesel.com/blogPost/a3c741d3-f261-4bda-8da6-bffbbbd7aa5a).

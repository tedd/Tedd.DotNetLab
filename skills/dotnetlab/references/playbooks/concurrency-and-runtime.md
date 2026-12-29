# Playbook: Concurrency, Async, Source Generation & Modern .NET Runtime (`PAR`)

Targets multi-core scaling bottlenecks (false sharing, lock contention, oversubscription), async/ThreadPool/backpressure overhead, build-time source generation, GC heap tuning, Native AOT vs Tiered PGO trade-offs, and `.NET 10` / `.NET 11` runtime features.

## 1. Multi-Core Scaling, Coherence & Synchronization

### `PAR-01` — Eliminate Cache-Line False Sharing
- **Clue:** Multi-threaded throughput flattens or **gets slower** as worker count grows from 1 -> physical cores despite workers writing to logically distinct counters, slots, or ring-buffer cursors.
- **Mechanism:** Distinct fields or adjacent array elements (`long counts[threadId]`) sharing a 64-byte (or 128-byte spatial-prefetch pair) coherence line bounce between L1 caches (`MESI` invalidations / `HITM`) on every write, including one-writer + concurrent-readers sharing the same line!
- **C# Experiment:**
  1. **Best fix — Thread-local accumulation + single merge:** Accumulate into a stack local inside each worker's partition loop and write/merge **once** after the partition finishes!
  2. **Cache-line padded structs (`[StructLayout(LayoutKind.Explicit, Size = 128)]`):** Separate hot writer cursors (e.g., `Head` vs `Tail` vs read-only `Mask`/`Buffer` fields in queues) onto distinct cache lines:
     ```csharp
     [StructLayout(LayoutKind.Explicit, Size = 128)]
     internal struct PaddedCounter
     {
         [FieldOffset(64)] public long Value;
     }
     ```
- **Verify / Trap:** `StructLayout` pads stride/offsets **relative to the struct start**, not the GC heap object base (though a 128-byte explicit size guarantees `Value` at offset 64 cannot share a 64-byte line with neighboring array elements!). Note that **true sharing** (multiple threads `Interlocked.Increment`ing the *same* counter) is not solved by padding—use sharded/thread-local counters for true sharing. Confirm scaling across `1 -> physical cores -> SMT`.

### `PAR-02` — Ownership Partitioning, Sharding / Lock Striping & Read Snapshots
- **Clue:** Contended central `lock` or `ConcurrentDictionary` serializing independent keys/entities, or read-heavy workloads stalling behind infrequent updates.
- **C# Experiment:**
  - **Disjoint Partitioning:** Assign contiguous key/array ranges to single workers so inner loops run completely lock-free.
  - **Lock Striping / Sharding:** Hash keys across $2^k$ independent shards (`shards[hash & mask]`); define a strict ascending shard acquisition order whenever an operation touches $>1$ shard to prevent deadlocks.
  - **Immutable Copy-on-Write Snapshot Publication:** For read-dominant state (99.9% reads, rare config/route/table updates), read a `Volatile.Read(ref _snapshot)` `FrozenDictionary` / immutable array with **zero locks**, and publish new snapshots on update via `Interlocked.Exchange` / `CompareExchange`.
- **Verify / Trap:** Ensure readers holding an old snapshot reference can finish safely without backing buffers being mutated or returned to `ArrayPool<T>` prematurely!

### `PAR-03` — `System.Threading.Lock`, `ReaderWriterLockSlim` & Critical-Section Scope
- **Clue:** Lock acquisition/contention overhead on `.NET 9+`, holding locks across formatting/allocation/I/O, or serializing heavy read-only work under mutual exclusion.
- **C# Experiment:**
  - On `.NET 9+`, replace `private readonly object _gate = new();` with dedicated **`private readonly System.Threading.Lock _gate = new();`** (`lock (_gate)` or `using (_gate.EnterScope())`), which lowers directly to `Lock` without object header `SyncBlock` indirection.
  - Move allocations, logging argument prep, hashing, and callbacks **outside** the critical section, or batch multiple items under one lock acquisition.
  - Compare `ReaderWriterLockSlim` only when read critical sections are genuinely non-trivial and vastly outnumber writes (for 10 ns getters, `ReaderWriterLockSlim`'s atomic reader-count bookkeeping often costs *more* than `Lock` due to cache-line bouncing on the reader count!).
- **Verify / Trap:** **Never upcast `System.Threading.Lock` to `object`** (`object o = _gate; lock (o)` locks via `Monitor` instead of `Lock`, breaking mutual exclusion with `_gate.EnterScope()`!). Never `await` inside synchronous locks.

### `PAR-04` — Bounded `SpinWait` vs Blocking & Lock-Free CAS Loops
- **Clue:** Excessive OS context-switch wakeups on ultra-short holds, or conversely 100% CPU burn from naive `while (!ready) { }` spin loops under oversubscription.
- **C# Experiment:**
  - Never write an empty busy-wait loop; use `SpinWait spinner = default; while (...) spinner.SpinOnce();` (`PAUSE` / `YIELD` + bounded transition to `Thread.Yield`/`Sleep` via `spinner.NextSpinWillYield`), or prefer hybrid primitives (`Lock`, `SemaphoreSlim`).
  - For custom `Interlocked.CompareExchange` (CAS) state machines, explicitly prove the linearization point, `Volatile`/acquire-release ordering, progress under contention, and **ABA / memory reclamation safety** (managed GC prevents raw pointer use-after-free, *not* logical ABA if pooled objects or indices are recycled!).
- **Verify / Trap:** Benchmark under **oversubscription** (more active threads than cores, preempted lock holder) as well as under-subscribed microbenchmarks—pure spinning looks fast at 2 threads on 16 cores and collapses catastrophically when a holder is preempted!

### `PAR-05` — Coarse Range Partitioning & Degree-of-Parallelism (DOP) Sweeps
- **Clue:** `Parallel.For(0, n, i => TinyWork(i))` or `Task.Run` per item spending more time in delegate/task scheduling and work-stealing than actual compute, or `Environment.ProcessorCount` saturating memory bandwidth and hurting tail latency.
- **C# Experiment:**
  - Enforce a minimum sequential grain threshold (run sequentially when $N < N_{\text{min}}$).
  - Partition into coarse contiguous chunks (`Partitioner.Create(0, n, rangeSize)` or `Parallel.For` over chunk indices) with worker-local accumulators.
  - **Sweep `MaxDegreeOfParallelism`** across `1`, `2`, `4`, **physical core count**, and **SMT logical processor count**—bandwidth-bound and cache-heavy kernels frequently peak at or below physical core count and regress under SMT or nested parallelism!
- **Verify / Trap:** Measure total host CPU-seconds and memory bandwidth alongside wall-clock speedup; avoid nested `Parallel.For` inside concurrent request handlers unless total concurrency is explicitly bounded.

### `PAR-05b` — L3 Cache / CCD Topology Awareness & Dynamic Adaptation to Load and Hardware
- **Clue:** Multi-threaded sharded/worker engines (partitioned caches, queues, actors, ring buffers, concurrent indices, parallel pipelines) showing tail-latency spikes (`p95`/`p99`), unstable throughput, or negative scaling on multi-CCD / multi-L3 CPUs (e.g., dual-CCD AMD Ryzen/EPYC or multi-tile/multi-socket Xeon) despite low lock contention—or collapsing under burst/oversubscribed load when statically pinned to too few cores.
- **Mechanism:**
  - **Core 0 DPC / IRQ interference:** OS timers, hardware interrupts, and Deferred Procedure Calls (DPCs) disproportionately run on logical CPU 0 / the first L3 domain, injecting tail-latency jitter into threads scheduled there.
  - **Cross-CCD Infinity Fabric / interconnect coherence bouncing:** When communicating shard threads spread across separate L3 cache (LLC) domains, shared queues, metadata, atomics, and handoffs bounce cache lines across the cross-CCD interconnect (e.g., Infinity Fabric) instead of staying coherent inside one shared L3 cache.
  - **Load & hardware adaptation trade-off:** Confining shard threads to one L3 domain maximizes LLC locality and avoids Core 0 DPCs while total concurrency fits inside that domain (`BitOperations.PopCount(mask) >= shardCount`). Once active load or shard count exceeds one L3 domain's capacity, external host traffic saturates that CCD, or the workload is DRAM-bandwidth-bound across memory channels, static single-L3 pinning causes queueing and stranded cores—dynamic adaptation must widen or spill cleanly across L3 domains.
- **C# Experiment (Discovery, Last-L3 Confinement & Dynamic Adaptation):**
  1. **Discover L3 cache domains dynamically at runtime:**
     - **Windows:** Call `GetLogicalProcessorInformationEx(RelationCache)` (`SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX`, `Cache.Level == 3`) and intersect each L3 domain mask with the current process's allowed affinity mask (`Process.GetCurrentProcess().ProcessorAffinity` / `GetProcessAffinityMask`, using `GROUP_AFFINITY` / `SetThreadGroupAffinity` on >64-logical-CPU systems so processor groups are never truncated). In safe mode, pass a managed `byte[]` buffer and parse via `MemoryMarshal.Read` rather than raw `unsafe` pointers or `[LibraryImport]`.
     - **Linux:** Read `/sys/devices/system/cpu/cpu*/cache/index3/shared_cpu_list` intersected with the process affinity / cgroup CPU quota.
  2. **Confine shard threads to the last L3 domain when capacity fits (accounting for Hybrid P/E-cores & Asymmetric X3D Cache):**
     - Select the **last** (highest-indexed) L3 domain when it has enough logical threads (`BitOperations.PopCount(mask) >= shardCount`)—and also compare against the physical-core subset of that L3 domain when SMT sibling contention hurts—confining dedicated shard threads to that L3 mask to avoid Core 0 DPCs and cross-CCD Infinity Fabric coherence bouncing.
     - **Intel Hybrid P-core / E-core Check (`EfficiencyClass`):** On hybrid Intel CPUs (12th–15th Gen Core / Core Ultra), all P-cores and E-cores commonly share **one unified L3 domain** (`LlcDomains == 1`), and the highest-indexed logical CPUs are **E-cores** (lower clock, narrower SIMD/FMA width). Query `GetLogicalProcessorInformationEx(RelationProcessorCore)` (`Processor.EfficiencyClass`, or Linux `/sys/devices/cpu_core/cpus` / `cpu_capacity`) and intersect with the highest-efficiency P-core mask before placing compute- or SIMD-bound shards!
     - **Asymmetric AMD X3D Dual-CCD Check (`CacheSize`):** On dual-CCD X3D CPUs (e.g., Ryzen 9 7950X3D / 9950X3D), `CCD0` has 96 MiB 3D V-Cache (`Cache.CacheSize`) while `CCD1` has 32 MiB L3 and higher boost clocks. Inspect `Cache.CacheSize` per L3 domain: L1/L2 compute-bound shards typically win on the higher-clocked last L3 (`CCD1`), whereas cache-capacity-bound working sets ($32\text{--}96\text{ MiB}$) can win on the larger V-Cache L3 (`CCD0`, excluding logical CPU 0/1 when DPC jitter matters).
  3. **Adapt dynamically to hardware and load:**
     - **Hardware adaptation:** Never hardcode core counts, CCD layouts, or fixed bitmasks. Adapt automatically to single-L3 vs multi-L3 topologies, SMT enabled vs disabled, hybrid P-core/E-core topologies, restricted container/job `ProcessAffinityMask` values, and unsupported/virtualized topology APIs (clean fallback to unpinned OS scheduling).
     - **Load adaptation:** When `shardCount > BitOperations.PopCount(lastL3Mask)` or runtime telemetry indicates sustained queue depth, worker saturation, external contention on the confined L3 domain, or cross-channel memory-bandwidth saturation, dynamically scale concurrency and spill shards across additional L3 domains (grouping communicating shards and first-touch allocations per L3 domain, see `MEM-15`) or widen/release affinity. Contract back to the last L3 domain with hysteresis when load subsides so affinities do not thrash.
- **Multi-Threaded Testing Protocol (Hardware & Dynamic Load Matrix):**
  1. **Disable Harness Auto-Pinning When Testing Target Placement:** DotNetLab's `screen` and `compare_builds` default to `affinity_mode: "single_ccd_physical"` in quiet mode. Pass `quiet_gate: { "enabled": true, "affinity_mode": "none" }` (or `expected_load: "under_load"` for loaded-host tests) so the process sees the full multi-L3 hardware—otherwise DotNetLab's own process affinity already pins both arms to one CCD, masking baseline cross-CCD bouncing and preventing multi-L3 scaling!
  2. **Record Host Topology:** Inspect `CpuTopology` via `lab.discover` (`action="host_status"` / `compatibility`: `LogicalProcessors`, `PhysicalCores`, `SmtEnabled`, `LlcDomains`, `ProcessAffinityMask`) and report it alongside every result.
  3. **Test Placement Contrasts Across Shard/Thread Counts:** Sweep `shardCount` across `1`, `2`, `4`, `<= lastL3 physical cores`, `<= BitOperations.PopCount(lastL3Mask)` (logical threads), and `> BitOperations.PopCount(lastL3Mask)` (multi-L3 spillover / full machine), comparing:
     - Unpinned OS scheduler default,
     - Core-0 / first-L3 pinned (measures Core 0 DPC sensitivity),
     - Last-L3 confined (logical mask vs physical-core-only mask),
     - Dynamically adapted placement (last-L3 under moderate load, spilling across L3 domains / widening affinity under saturation).
  4. **Test Dynamic Load Transitions & Host Contention:**
     - Run stepped or burst load profiles (low -> moderate single-L3 -> high saturation / oversubscription -> cool-down) to verify adaptation triggers, hysteresis stability (no affinity thrashing), and recovery time.
     - Test both **quiet host** and **loaded / co-tenant host** (`expected_load: "under_load"` with controlled background CPU pressure) to verify confinement degrades gracefully when external processes compete for the pinned L3 domain.
     - Contrast **cross-shard coherence / shared-state** workloads (where last-L3 confinement typically wins strongly) against **disjoint DRAM-bandwidth-bound** workloads (where spreading across CCDs may win).
     - Verify hardware-fallback behavior under restricted `ProcessAffinityMask` (simulating containers or `BitOperations.PopCount(mask) < shardCount`) and single-L3 hosts.
  5. **Measure Wall-Clock Throughput AND Tail Latency:** Use wall-clock `scenario.ns_per_operation` / ops-per-second (never single-thread `cpu.thread_cycles_per_operation` alone, which misses worker threads and cross-thread stalls) together with per-op `p50`/`p95`/`p99` quantiles (`individual_latencies` / `compare_quantiles`), `threads` load balance, and `contentions`—Core 0 DPCs and cross-CCD coherence stalls frequently show their largest impact in `p95`/`p99` tail latency!
- **Verify / Trap:**
  - **Never mutate affinity on shared `ThreadPool` threads** without restoring it (or better: confine only owned dedicated shard threads)—leaking a single-L3 mask onto `ThreadPool` workers silently starves unrelated app work.
  - Hard-pinning without dynamic load/contention fallback can severely regress on shared servers, CI hosts, or containers when co-tenant workloads occupy the pinned L3 domain.
  - On single-L3 CPUs (`LlcDomains <= 1`), confirm zero overhead, ensure hybrid P/E-core topologies never trap compute shards onto slower high-index E-cores, and verify >64-CPU Windows multi-group handling rather than masking only Group 0.

---

## 2. Async Hot Paths, ThreadPool Health & Backpressure

### `PAR-06` — Eliminate Sync-Over-Async & ThreadPool Starvation
- **Clue:** Rising p95/p99 request latency and climbing ThreadPool thread count while total CPU utilization remains well below 100%.
- **C# Experiment:** Audit hot async call chains for `.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, synchronous `Stream.Read`/`Write`, or `Thread.Sleep` on ThreadPool threads; make the path genuinely `async` end-to-end.
- **Verify / Trap:** Wrapping synchronous blocking I/O in `Task.Run(() => BlockingCall())` still consumes a ThreadPool worker for the entire block duration—it only shifts starvation! Diagnose waits before blindly raising `ThreadPool.SetMinThreads`.

### `PAR-07` — `ValueTask<T>`, `IValueTaskSource<T>` & `ConfigureAwait(false)`
- **Clue:** `Task<T>` allocations dominating hot async methods that complete synchronously $>80\text{--}95\%$ of the time (buffered socket/stream reads, L1 cache hits, pooled channels).
- **C# Experiment:**
  - Return `ValueTask<T>` (wrapping `T` synchronously with **zero allocation** when ready, or backed by a reusable `ManualResetValueTaskSourceCore<T>` / `PoolingAsyncValueTaskMethodBuilder` when measured).
  - Use `ConfigureAwait(false)` in reusable library code so continuations do not marshal back to a caller's custom `SynchronizationContext` / `TaskScheduler`.
- **Verify / Trap:**
  - **Strict `ValueTask` Contract:** Never `await` a `ValueTask` more than once, never access `.Result` before completion is verified, never read concurrently, and avoid calling `.AsTask()` on the hot path (which allocates a `Task`). `ValueTask<T>` is a wider struct than `Task<T>` reference—keep `Task<T>` when operations almost always suspend asynchronously!
  - Note: Default ASP.NET Core has no `SynchronizationContext`, and `ConfigureAwait(false)` does **not** suppress `ExecutionContext` / `AsyncLocal<T>` flow.

### `PAR-08` — Bounded `Channel<T>` Backpressure vs Unbounded Queues / `SemaphoreSlim`
- **Clue:** Burst traffic spawning millions of pending `Task`s + closure/buffer allocations queued behind `SemaphoreSlim.WaitAsync`, causing memory spikes and Gen2 GC stalls.
- **C# Experiment:** Replace unbounded `ConcurrentQueue` or bare `SemaphoreSlim` fan-in with `Channel.CreateBounded<T>(new BoundedChannelOptions(capacity) { SingleReader = ..., SingleWriter = ..., FullMode = BoundedChannelFullMode.Wait })` to bound in-flight memory and apply upstream async backpressure (`await writer.WriteAsync(...)`).
- **Verify / Trap:** Only set `SingleReader = true` / `SingleWriter = true` when strictly proven (violating it corrupts internal lock-free cursors!). Remember item capacity != byte capacity if items hold variable-sized buffers, and watch `AllowSynchronousContinuations` stack-diving/lock hazards.

---

## 3. Build-Time Source Generators & Service Patterns

### `PAR-09` — `System.Text.Json` Source Generation, `PipeReader` & Cached Options
- **Clue:** Reflection metadata warm-up, per-call `new JsonSerializerOptions(...)` (which **destroys internal metadata caching** and triggers massive CPU/alloc regressions!), or intermediate `MemoryStream` / `string` buffering before JSON parse/write.
- **C# Experiment:**
  - Hoist `JsonSerializerOptions` to a single `static readonly` instance!
  - Define a `[JsonSerializable(typeof(MyDto))] partial class AppJsonContext : JsonSerializerContext` for reflection-free metadata + fast-path `Utf8JsonWriter` serialization (note: `JsonSerializationMode.Serialization` fast-path accelerates **serialization**; deserialization uses generated metadata resolvers rather than fast-path codegen).
  - Deserialize/serialize directly over `PipeReader` / `PipeWriter` / `Stream` / `Utf8JsonReader` (`ReadOnlySpan<byte>`) without intermediate `string` materialization (leveraging `.NET 10` direct `PipeReader` JSON APIs where available).
- **Verify / Trap:** Copying `new JsonSerializerOptions(existing)` does **not** copy the populated reflection/converter cache—reuse the frozen instance or `JsonTypeInfo<T>` directly!

### `PAR-10` — `[GeneratedRegex]`, `[LibraryImport]` & Guarded `[LoggerMessage]`
- **Clue:** Runtime `Regex` compilation / catastrophic backtracking, legacy `[DllImport]` runtime marshalling stubs blocking inlining/AOT, or disabled `logger.LogDebug($"... {x}")` boxing structs and formatting strings on every call.
- **C# Experiment:**
  - **Regex:** Use `[GeneratedRegex("...", RegexOptions.CultureInvariant)]` for zero-startup-compile source-generated engines + `Regex.EnumerateMatches(ReadOnlySpan<char>)` (`ValueMatch` span enumeration with **zero `Match` heap allocations**!). Consider `RegexOptions.NonBacktracking` when linear $O(n)$ worst-case time on untrusted inputs is needed.
  - **P/Invoke (`[LibraryImport]` Requires `unsafe` Mode):** `[LibraryImport]` emits `unsafe` marshalling code and requires `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`—consult the user before enabling `/unsafe` in safe mode. In `unsafe` mode, combine `[LibraryImport]` with `[SuppressGCTransition]` (only for tiny, guaranteed non-blocking, non-managed-callback native leaf functions $< 50\text{ ns}$!).
  - **Logging:** Use `[LoggerMessage]` source generator **and** guard expensive argument computations with `if (logger.IsEnabled(LogLevel.Debug))` (C# still evaluates method arguments *before* calling a `[LoggerMessage]` method unless guarded!).
- **Verify / Trap:** `[GeneratedRegex]` eliminates startup IL generation, **not** exponential backtracking complexity if the pattern itself backtracks catastrophically!

### `PAR-11` — I/O, `HttpClient` Pooling, `HybridCache` & Database Query Hygiene
- **Clue:** Socket exhaustion / TLS handshake cost from `new HttpClient()`, cache stampedes under `ConcurrentDictionary.GetOrAdd(k, ExpensiveFactory)` (whose factory runs **outside** locks and executes concurrently on misses!), or EF Core N+1 / tracking / unindexed queries.
- **C# Experiment:**
  - Reuse a long-lived `SocketsHttpHandler` (`PooledConnectionLifetime` configured for DNS rotation) or `IHttpClientFactory`.
  - Use `HybridCache` (or single-flight keyed async locks) to coalesce concurrent cache misses onto one backend fetch.
  - For read-only EF Core queries, project only needed columns (`Select(x => new Dto(...))`) + `AsNoTracking()`, inspect generated SQL/execution plans (including `.NET 10` parameterized scalar-padding `Contains` SQL behavior), and consider `DbContext` pooling (`AddDbContextPool`).
- **Verify / Trap:** Managed CPU stack samples do **not** measure SQL Server/Postgres query cost—inspect actual SQL plans and round-trip counts, and **never** execute mutating `ExecuteUpdate`/`ExecuteDelete` benchmarks against unverified databases!

---

## 4. GC, Publishing Modes & `.NET 10` / `.NET 11` Runtime Regimes

### `PAR-12` — Server GC DATAS, Heap Hard Limits & Publishing Trade-Offs (JIT vs R2R vs Native AOT)
- **Clue:** Container memory RSS exceeding limits under Server GC, cold-start JIT spikes vs steady-state throughput losses, or comparing publishing models.
- **C# Experiment:**
  - **DATAS (Dynamic Adaptation To Application Sizes):** Enabled by default in Server GC starting in `.NET 9+`—dynamically scales heap count and Gen0 budgets between burst throughput and compact idle working set (often cutting idle/moderate-load memory by 50–80% at a ~0–3% peak-throughput trade-off). Benchmark under sustained + burst load before overriding `System.GC.DynamicAdaptationMode`.
  - **GC Hard Limits (`GCHeapHardLimit`):** Bounds managed GC heap only—leave explicit headroom for native buffers, thread stacks, and JIT code heaps! (Note: JSON `runtimeconfig` numeric limits are **decimal**, whereas `DOTNET_GCHeapHardLimit` env vars are **hexadecimal**!)
  - **Tiered PGO JIT vs ReadyToRun (R2R) vs Native AOT:**
    - *R2R* improves cold startup (at ~2–3$\times$ larger binary size) while still allowing Tier 1 + Dynamic PGO to re-JIT hot methods in steady state.
    - *Native AOT* delivers minimal startup time, binary footprint, and no runtime JIT overhead, **but lacks runtime Dynamic PGO** (interface/virtual-heavy steady-state workloads can run slower under Native AOT than Tiered PGO CoreCLR unless devirtualized statically via `JIT-04`/`JIT-05`!).
- **Verify / Trap:** Separate cold-start benchmarks from warmed Tier 1 steady-state benchmarks; never rank Native AOT > R2R > JIT without measuring the specific workload regime.

### `PAR-13` — `.NET 11` Runtime-Async & Hardware Baseline Experiments
- **Clue:** Deep `async`/`await` call chains on `.NET 11+` targets paying compiler state-machine boxing/hoisting overhead, or evaluating `.NET 11` x86-64-v3 R2R behavior.
- **C# Experiment:** On `.NET 11` targets, test opting the application assembly into runtime-assisted async (`<Features>$(Features);runtime-async=on</Features>`) in an isolated A/B build rig across both synchronous-completion fast paths and true asynchronous suspension/exception/cancellation depths.
- **Verify / Trap:** Much of the `.NET 11` shared framework already compiles with runtime-async regardless of app opt-in; benchmark cold startup, steady-state throughput, allocation bytes/op, and exception unwind paths explicitly rather than assuming a universal win.

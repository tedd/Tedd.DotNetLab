# MCP Core Loop, Connection & Profiling

Reference for connecting to DotNetLab, profiling bottlenecks via EventPipe, managing the hypothesis notebook, and running controlled 2-arm or $2\times 2$ factorial experiments.

## 1. Launch, Runtime Matrix & Client Setup

```text
<dotnet> <absolute Tedd.DotNetLab.Host.dll> connect <absolute workspace> [--enable-native-extension] [--underscore-tools]
```

- **Tool Naming (`lab.*` vs `lab_*`):** Standard clients expose `lab.discover`, `lab.inspect`, `lab.experiment`, `lab.run`, `lab.query`, `lab.compare` (and optional `lab.patch`). Strict MCP hosts configured with `--underscore-tools` (such as Google Antigravity) expose `lab_discover`, `lab_inspect`, `lab_experiment`, `lab_run`, `lab_query`, `lab_compare` (and `lab_patch`) with the identical `{"request":{...}}` payload.

- **Shared Controller Architecture:** `connect` launches a lightweight stdio connector to a per-workspace shared controller over a current-user-only named pipe. Multiple MCP clients share the workspace catalog; the controller auto-starts on demand and exits after **5 seconds** of inactivity once all clients disconnect and no jobs or uncertain measurements remain. (`serve` runs a single-client dedicated stdio controller.)
- **Natural Multi-Agent Coordination:** Cooperating controllers serialize timed runs, BenchmarkDotNet jobs, paired confirmation blocks, standalone captures, and trace parsing through a machine-wide named mutex (`Tedd.DotNetLab.Measurement.v1`) with crash-safe holder visibility (`lab.discover` `action="lock_status"`). `lab.run` also automatically queues on same-target `lease_conflict` (default 30s; override with `queue_timeout_seconds`).
- **Non-Invasive Benchmark Quality Scoring, Topology & Loaded-System Testing:** Every benchmark automatically records an outside-window `benchmark_quality` summary (`score` 0–100, `rating`, `rerun_recommended`, `top_causes`, `queue_wait_ms`) directly on `Operation`, benchmark results, and `Comparison` with zero in-window polling overhead. Inspect ranked causes and top external processes via `lab.query` `{"request":{"view":"benchmark_quality","operation_id":"op_..."}}` (also accepts `result_id` or `report_id`), and check live host calmness plus `CpuTopology` (`LogicalProcessors`, `PhysicalCores`, `SmtEnabled`, `LlcDomains`, `ProcessAffinityMask`) via `lab.discover` `{"request":{"action":"host_status"}}`. When intentionally benchmarking a system under load—such as testing dynamic load adaptation (`PAR-05b`)—pass `expected_load: "under_load"` (and optionally `allow_concurrent: true` to run alongside other DotNetLab runs).
- **Supported Runtimes:**
  - **Controller (`Tedd.DotNetLab.Host.dll`):** Windows/Linux x64 CoreCLR **10.0.0 or later** (`.NET 10.x`, `.NET 11` previews/RCs/GA, `.NET 12+` with `--roll-forward Major` and `DOTNET_ROLL_FORWARD_TO_PRERELEASE=1`). Prefer an installed Release binary (`%LOCALAPPDATA%\Tedd.DotNetLab\bin\Tedd.DotNetLab.Host.dll` or `~/.local/share/dotnetlab/bin/Tedd.DotNetLab.Host.dll`) or verified Release build output.
  - **Targets & Normal Builds:** Managed target execution, EventPipe capture, fresh normal-build confirmation, and native `ICorProfilerInfo12` inspection/probes/ReJIT accept **any CoreCLR `.NET 6.0` or later** runtime (`.NET 6`, `.NET 8`, `.NET 9`, `.NET 10`, `.NET 11` RCs/previews, `.NET 12+`) on Windows/Linux x64. Live profiler attach (`attach_profiler`) is supported on Windows x64 CoreCLR `.NET 6.0+`. Raw `corerun.exe` (`12.0.0-dev`) is supported on Windows x64 `quiet-validation` with leased CoreLib/CoreCLR/JIT SHA-256 hashes at epoch `"0"`.
  - **Client Installer:** `dotnet <Host.dll> install [all|codex|claude|cursor|antigravity] --workspace <abs-path>` configures Codex, Claude Code, Cursor, and Google Antigravity (`agy`) without clobbering unrelated MCP servers.

## 2. Discovery & Artifact Inspection (`lab.discover`, `lab.inspect`, `lab.query`)

All MCP calls wrap parameters inside `{"request":{...}}`. Int64/UInt64 fields (`expected_target_epoch`, `seed`, `offset`, byte budgets) use decimal strings.

```json
{"request":{"action":"workspace"}}
{"request":{"action":"profiles"}}
{"request":{"action":"targets","limit":50}}
{"request":{"action":"capabilities","target_id":"tgt_..."}}
{"request":{"action":"compatibility","target_id":"tgt_..."}}
{"request":{"action":"scenarios","target_id":"tgt_..."}}
{"request":{"action":"lock_status"}}
{"request":{"action":"host_status","sample_milliseconds":150}}
```

- Always inspect `capabilities` and `compatibility` **reasons** for the selected `target_id`; diagnostic visibility alone does not imply cooperative `Tedd.DotNetLab.Harness` scenario support or native profiler readiness.
- **Workspace Code Safety Mode (`safe` default vs `unsafe`):** `lab.discover` `action="workspace"` returns `code_safety` (`mode`, `allow_unsafe_blocks`, `consult_user_on_unsafe_opportunity`, `guidance`, `rationale`, `revision`), and the MCP server also announces the active mode in `ServerInstructions` on connection. In `safe` mode (default), do not enable `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` or introduce C# `/unsafe` code (even if the target `.csproj` already sets `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`). If profiling or Tier 1 disassembly reveals a concrete opportunity where `/unsafe` could yield a material win, **consult the user first** and switch only after explicit user approval (`user_approved: true` and a non-empty `rationale` are enforced by the server):
  ```json
  {"request":{"action":"set_code_safety_mode","mode":"unsafe","user_approved":true,"rationale":"User approved [SkipLocalsInit] to eliminate 2 KiB stackalloc prolog zeroing in hot parser."}}
  {"request":{"action":"set_code_safety_mode","mode":"safe","rationale":"Returning workspace to safe default after unsafe experiment."}}
  ```
  (Users can also inspect or toggle the mode directly from CLI with `dotnetlab mode <workspace> [safe|unsafe]`.)
- **Records & Bounded Artifact Paging:**
  - Read retained metadata: `lab.inspect` `{"request":{"action":"record","id":"..."}}` or `{"request":{"action":"artifact","artifact_id":"art_..."}}`.
  - Read large outputs in bounded slices rather than dumping entire traces into context:
    `lab.query` `{"request":{"view":"artifact_slice","artifact_id":"art_...","offset":"0","count":16384}}`.
  - Pagination `cursor` tokens are valid only for the exact `view`/`result_id` that produced them.

## 3. EventPipe Profiling & Hotspot Localization

| Profile | Use Case |
| --- | --- |
| `cpu-diagnostic` | Sampled managed call stacks + runtime/GC events for CPU hotspot localization. |
| `allocation-diagnostic` | Sampled allocation ticks + GC generations, pause durations, and heap growth. |
| `baseline-context` | Low-overhead runtime/GC/counter context without CPU stack sampling. |
| `runtime-metrics-context` | Runtime metric/counter time series + harness run-window markers. |
| `jit-and-contention-diagnostic` | JIT method compilations (tier), inlining successes/failures **with `FailReason`**, and `Monitor`/lock contention start/stop events. |
| `responsiveness-diagnostic` | Main-thread/frame responsiveness: `WaitHandle` waits (`0x40000000`), lock contention, GC pauses/suspensions, CPU sampling, and custom `EventSource` markers (`extra_providers`). |
| `quiet-validation` | Zero-EventPipe harness timing mode (not valid for standalone `start_capture`). |
| `targeted-probes` | Harness run with verified installed native method probes (`lab.patch`). |

### Capture -> Poll -> Analyze Stacks & Counters

1. **Start Capture (`start_capture` or `launch_capture`)** (`lab.run`):
   ```json
   {"request":{"action":"start_capture","target_id":"tgt_...","expected_target_epoch":"0","profile":"cpu-diagnostic","duration_seconds":5,"idempotency_key":"cap-baseline-1"}}
   {"request":{"action":"launch_capture","executable_path":"D:\\path\\App.dll","command_args":["--mode","fly"],"profile":"responsiveness-diagnostic","duration_seconds":15,"allow_early_exit":true,"trigger":{"mode":"stdout_regex","stdout_regex":"phase:ui-interaction"},"extra_providers":[{"name":"MyApp-FrameMarkers","keywords":"0","level":5,"arguments":{}}],"idempotency_key":"cap-ui-1"}}
   ```
   - `start_capture` and `launch_capture` both support `trigger` (`immediate`, `delay`, `stdout_regex`, `event_source_marker`, `spike`), `allow_early_exit: true` (returns `completed_partial` instead of failing if the process exits cleanly early), `extra_providers`, and automatic outside-window `benchmark_quality` (external CPU%, GPU%, disk queue, top processes).
   - **Synchronous `wait_seconds` / `wait_ms` vs Async Poll (`lab.run`):** Every `lab.run` action accepts optional `"wait_seconds"` (or `"wait_ms"`). Pass `"wait_seconds": 15` on short 3–15 s captures, screens, or JIT disassemblies to receive the completed `Operation` inline in a single MCP round-trip; omit `"wait_seconds"` on longer benchmarks so you can use the background wait for zero-CPU read-only code/disasm analysis before polling `operation`.
2. **Poll to Completion** (`lab.query` read-only `operation` view, or `lab.run` `status`):
   ```json
   {"request":{"view":"operation","operation_id":"op_..."}}
   ```
   Completed `result_id` is a `capture_id`. Check `lab.query` `{"request":{"view":"available_evidence","capture_id":"cap_..."}}`. (Use `lab.run` `stop_capture` or `cancel` only when explicitly terminating early, and still poll until terminal cleanup.)
3. **Stack Hotspots, Thread Slicing & Time Windows** (`lab.run` -> `lab.query`):
   - Submit `{"request":{"action":"analyze_stacks","capture_id":"cap_...","idempotency_key":"stk-1"}}` -> poll `status` -> `result_id` is `stack_analysis_id`.
   - Query per-thread summaries, exclusive (`self`) and call-tree (`inclusive`) hotspots, or slice by thread and `[start_milliseconds, end_milliseconds]`:
     ```json
     {"request":{"view":"threads","result_id":"stk_...","limit":20}}
     {"request":{"view":"hotspots","result_id":"stk_...","ranking":"self","thread_name":"Main","start_milliseconds":18000,"end_milliseconds":21000,"limit":20}}
     {"request":{"view":"sampled_method","result_id":"stk_...","selector":"MyNamespace.MyType.HotMethod"}}
     {"request":{"view":"allocation_stacks","result_id":"stk_...","thread_id":42,"start_milliseconds":18000,"end_milliseconds":21000,"limit":20}}
     ```
   - **Interpretation Rules:** `self` identifies leaf bottlenecks; `inclusive` identifies expensive call subtrees (never add overlapping `inclusive` percentages together). Filtered views keep total observed samples as the denominator. Report symbol coverage and trace quality. Unresolved native frames include local PE export resolution (`module!export+0xoffset`) when readable locally.
4. **GC, Suspensions, Timelines & Marker Correlation** (`lab.run` -> `lab.query`):
   - Capture completion triggers automatic trace analysis when possible; if needed, run `{"request":{"action":"analyze_capture","capture_id":"cap_...","idempotency_key":"trc-1"}}` -> `analysis_id`.
   - Query `gc_timeline`, `suspensions`, `counters`, `counter_window`, `metric`, `timeline` (bucketed CPU/GC/contention/wait-handle/marker series), `marker_correlation` (aligns EventSource markers like slow frames `> 20 ms` against overlapping GC pauses, lock waits, and allocations), or align metrics to a specific harness run via `{"request":{"view":"run_window","analysis_id":"ana_...","run_id":"run_..."}}`.
   - Diff any two captures or analyses directly with duration-normalized rates:
     ```json
     {"request":{"view":"compare_analyses","baseline_id":"ana_base","candidate_id":"ana_cand","top":20}}
     ```
5. **JIT Inlining & Lock Contention** (capture with `jit-and-contention-diagnostic`, then `lab.query`):
   ```json
   {"request":{"view":"jit_inlining","analysis_id":"ana_...","filter":"HotMethod","failures_only":true,"limit":50}}
   {"request":{"view":"jit_methods","analysis_id":"ana_...","filter":"MyNamespace","limit":50}}
   {"request":{"view":"contentions","analysis_id":"ana_...","limit":20}}
   ```
   - `jit_inlining` answers *"why is my helper not inlined?"* via `fail_reason` (e.g. `too many il bytes`, `has exception handling`, `noinline per IL/cached result`). `jit_methods` shows which methods were (re)compiled and at which tier.
   - `contentions` lists the longest lock waits; `metric` exposes `jit.methods_compiled`, `jit.inline_succeeded`, `jit.inline_failures`, `contention.count`, and `contention.duration_ms`.
   - Contention events cover blocking managed locks (`lock`/`Monitor`, `System.Threading.Lock`); pure spin loops (`SpinLock`, `SpinWait`) show up as CPU samples instead.

## 4. Cooperative Harness Scenarios & Notebook Ledger

Controlled A/B experiments execute scenarios registered in the target process via `Tedd.DotNetLab.Harness` (`ScenarioRegistry` + `ISynchronousScenario` / `IAsynchronousScenario`).
- Each scenario declares its `Describe()` metadata (`Id`, `Version`, canonical `InputHash`, advertised `Variants` such as `"baseline"` and `"candidate"`), `Prepare`/`Reset`/`ExecuteBatch`/`Validate`/`Cleanup` lifecycle (`PrepareAsync`/`ResetAsync`/`ExecuteBatchAsync`/`ValidateAsync`/`CleanupAsync` for async scenarios), and an **independent correctness oracle** inside `Validate()`.
- **Anti-DCE & Input-Ring Guardrails:** Always accumulate outputs across `ExecuteBatch` into a scenario field verified by `Validate()` so RyuJIT cannot dead-code-eliminate pure work. For branch-sensitive parsers, dispatchers, or lookups, index through a deterministic ring of varied inputs (`_inputs[i & RingMask]`) sized for the intended cache tier (L1 vs L3 vs DRAM) rather than repeating one tiny input whose branch history TAGE predictors memorize to 0% miss rate.
- The lab controller **cannot** invent variants from arbitrary strings or invoke unregistered methods; build and start/reload the target with real registered variants, then re-run `lab.discover` `scenarios` to read exact `scenario_id`, `scenario_version`, `input_hash`, and `variants`.
- **Wiring `Tedd.DotNetLab.Harness` Into an Existing Repository:** Reference `Tedd.DotNetLab.Harness` (NuGet package or HintPaths to `Tedd.DotNetLab.Harness.dll`, `Tedd.DotNetLab.Contracts.dll`, and `Tedd.DotNetLab.Transport.Local.dll` in the installed `dotnetlab` bin directory) and expose both interactive (`ListenAsync`) and fresh-process confirmation (`--harness <workspace>` -> `RunOwnedAsync`) entrypoints:
  ```csharp
  public sealed class ParseScenario : ISynchronousScenario
  {
      private byte[] _input = [];
      private string _variant = "baseline";
      private long _checksum;
      private int _completed;

      public ScenarioDescriptor Describe() => new(
          Id: "parser.bench", Version: "1.0", InputHash: Wire.Hash(new { rows = 1024 }),
          ResetLevel: ResetLevel.LogicalState, Affinity: ThreadAffinity.Any, IsAsync: false,
          CompletedWorkDefinition: "One parsed batch", Variants: ["baseline", "candidate"]);

      public void Prepare(ScenarioContext context) { _variant = context.Variant; _input = BuildFixture(1024); }
      public void Reset(ResetContext context) => _checksum = 0;
      public long ExecuteBatch(int operationCount)
      {
          long acc = 0;
          for (int i = 0; i < operationCount; i++)
              acc += _variant == "candidate" ? Candidate.Run(_input) : Baseline.Run(_input);
          _checksum = acc; _completed = operationCount;
          return operationCount;
      }
      public ValidationResult Validate() =>
          new(_checksum == ExpectedPerOp * _completed, _checksum == ExpectedPerOp * _completed ? null : "Oracle mismatch");
      public void Cleanup() => _input = [];
  }

  // Entrypoint wiring (supports both owned fresh-process confirmation and persistent live listening):
  var registry = new ScenarioRegistry();
  registry.Register(new ParseScenario());
  if (args is ["--harness", var ws]) { await new HarnessHost(registry, ws).RunOwnedAsync(); return; }
  await new HarnessHost(registry, args[0]).ListenAsync(cts.Token);
  ```

### Hypothesis, Work-Item & Candidate Notebook (`lab.experiment`)

```json
{"request":{"action":"create_hypothesis","mechanism":"[ALG-10] Dictionary<string,int> lookup allocates Substring per token in ParseLine.","prediction":"Using GetAlternateLookup<ReadOnlySpan<char>>() eliminates token string allocation and lowers scenario.ns_per_operation.","evidence_ids":["stk_..."]}}
```

- **Server States & Catalog Querying:**
  - Hypotheses (`revise_hypothesis`, list via `lab.query` `view="hypotheses"`): `proposed` -> `planned` -> `testing` -> `supported` | `not_supported` | `inconclusive` | `superseded` | `abandoned`. (`supported` records statistical/evidence support, not automatic code adoption.)
  - Work items (`create_work_item` / patch-style `revise_work_item` with `append_evidence_ids`/`append_dependencies`, list via `lab.query` `view="work_items"`): `todo` | `active` | `done` | `blocked` | `abandoned`.
  - Investigations (`record_investigation`, list via `lab.query` `view="investigations"`): `area`/`approach` up to 160 chars; queries default to current repository (`all_repositories: true` to view all) and support `status`, `prefix`, `sort: "recent"`, and `compact: true`.
  - Candidate metadata (`create_candidate`): `{"request":{"action":"create_candidate","name":"span-alternate-lookup","build_identity":"git-sha-or-hash","components":[]}}` (`components` holds constituent candidate record IDs for composite/factorial arms; use `[]` for a single candidate).
  - Baselines (`create_baseline`, `set_baseline_alias`): group completed quiescent `run_ids` for historical tracking, but **never** substitute a historical baseline for a fresh matched control arm in the same experiment.
- **Fast Screening & Multi-Scenario Build Diffs (`lab.run`):**
  - `screen`: low-ceremony paired screening (live two-variant with auto-calibration or two build directories) that persists a citeable `screen_result` (`promotion_eligible: false`) without requiring a prior `create_plan`:
    ```json
    {"request":{"action":"screen","process_id":12345,"scenario_id":"parser.bench","baseline_variant":"baseline","candidate_variant":"candidate","blocks":5,"wait_seconds":20,"idempotency_key":"scr-1"}}
    {"request":{"action":"screen","baseline":{"directory":"D:\\Workspaces\\AI\\base-out","variant":"baseline"},"candidate":{"directory":"D:\\Workspaces\\AI\\cand-out","variant":"candidate"},"scenario_filter":"parser.*","blocks":5,"idempotency_key":"scr-builds-1"}}
    ```
  - `compare_builds`: one-step interleaved `A/B/A/B` across up to 100 cooperative-harness or arbitrary CLI scenarios (`output_format`: `"auto"`, `"jsonl"`, `"json"`, `"csv"`, or `"regex"` with `"output_regex"`), with optional quiet-CPU gating, physical-core/CCD affinity (`quiet_gate.affinity_mode`), and external native C/reference ratios (`reference`), queryable via `lab.query` `view="build_comparison"`:
    ```json
    {"request":{"action":"compare_builds","baseline":{"directory":"D:\\Workspaces\\AI\\base-out"},"candidate":{"directory":"D:\\Workspaces\\AI\\cand-out"},"reference":{"executable_path":"D:\\Workspaces\\AI\\native-ref.exe","output_format":"jsonl"},"mode":"screen","scenario_filter":"point-*","blocks":6,"idempotency_key":"cmp-b1"}}
    {"request":{"action":"compare_builds","baseline":{"executable_path":"D:\\Workspaces\\AI\\base\\Bench.dll","command_args":["--bench"],"output_format":"jsonl"},"candidate":{"executable_path":"D:\\Workspaces\\AI\\cand\\Bench.dll","command_args":["--bench"],"output_format":"jsonl"},"mode":"confirmatory","blocks":10,"quiet_gate":{"enabled":true,"affinity_mode":"none"},"idempotency_key":"cmp-mt-1"}}
    {"request":{"view":"build_comparison","result_id":"build-cmp-...","only_changed":true,"limit":50}}
    ```
  - **Affinity Caution for Multi-Threaded & L3-Awareness Experiments (`PAR-05b`):** Both `screen` and `compare_builds` default to `quiet_gate.affinity_mode = "single_ccd_physical"` when `expected_load = "quiet"` and no `quiet_gate` is supplied. When testing an application's own L3 cache domain discovery (`GetLogicalProcessorInformationEx(RelationCache)`), last-L3 shard confinement, Core 0 DPC avoidance, cross-CCD coherence, or dynamic multi-CCD load/hardware adaptation, explicitly pass `quiet_gate: { "enabled": true, "affinity_mode": "none" }` (or `expected_load: "under_load"` for loaded-host tests) so DotNetLab does not pre-pin the process to one CCD and hide cross-CCD behavior or restrict scaling!
  - **Focused Fast Runs vs Longer Accurate Runs & Idle-Time Discipline:** Benchmarking can be slow—prefer focused scenarios (`--filter`), single-project builds, and `screen` / `mode="screen"` to minimize compile and test time during fast exploration, then switch to longer confirmatory runs (`mode="confirmatory"`, `create_plan`, fresh-build confirmation) when tighter confidence intervals are needed. While a benchmark is running, spend the wait time productively on read-only code/disasm review and formulating the next hypotheses (`create_work_item`)—never kick off competing compiles or CPU-heavy tasks that perturb `benchmark_quality`, and always test related hypotheses touching the same compiled hot path **individually** (or via a $2\times 2$ `FactorialDesign`) so one win cannot mask another change's regression. By contrast, full correctness test suites do not need to run after every single improvement: batch multiple improvements between full correctness runs, **always** run full correctness tests when done, and backtrack/bisect if an issue appears.
  - Automatic Tier 1 / Dynamic PGO warmup settlement is enabled via `warmup_policy: { "mode": "auto_settle" }` on experiment plans, live benchmarks, and `compare_builds`.
  - `analysis.family_size` auto-defaults to `1 + guardrails.Count` when omitted, and exact `0 == 0` deterministic allocation/GC guardrails evaluate as `equivalent_within_margin` instead of `inconclusive`.

## 5. Freezing Experiment Plans, Running & Comparing

Freeze `create_plan` (`lab.experiment`) **before** executing candidate runs:

```json
{
  "request": {
    "action": "create_plan",
    "scenario_id": "parser.bench",
    "scenario_version": "1.0",
    "input_hash": "discovered-input-hash",
    "variants": ["baseline", "candidate"],
    "blocks": 12,
    "operations_per_run": 2000,
    "warmup_batches": 2,
    "seed": "42",
    "profile": "quiet-validation",
    "independent_blocks": false,
    "confirmatory": false,
    "maximum_duration_seconds": 90,
    "analysis": { "family_size": 2 },
    "primary_metric": "scenario.ns_per_operation",
    "guardrail_metrics": ["scenario.process_allocation_bytes_per_operation"],
    "guardrail_policies": [
      {
        "metric": "scenario.process_allocation_bytes_per_operation",
        "unit": "bytes/operation",
        "observation_kind": "batch_normalized_allocation_delta",
        "direction": "lower_is_better",
        "scale": "absolute_difference",
        "equivalence_lower": -1.0,
        "equivalence_upper": 1.0,
        "useful_improvement": -8.0,
        "meaningful_regression": 8.0,
        "minimum_blocks": 10,
        "descriptive_only": false
      }
    ]
  }
}
```

- **Key Plan Parameters:**
  - `blocks`: randomized paired blocks (`>= 10` required for inferential guardrail checks, though same-process blocks remain exploratory because JIT/PGO/heap state is shared— set `independent_blocks=false` inside a single process).
  - `primary_policy` & `guardrail_policies`: set explicit `MetricPolicy` directions/thresholds whenever using non-elapsed metrics (throughput, allocations, GC overlap) or enforcing non-regression guardrails.
  - `factorial` & `analysis.family_size`: for a $2\times 2$ `FactorialDesign` (4 variants testing Factor A, Factor B, and A+B together), set `family_size` to cover all inferential contrasts (**5 pairwise contrasts + 1 interaction effect per inferential metric**). Never add separate percentage speedups to predict combined gain—measure the interaction arm directly.
  - `target_runtime_version`: optional exact runtime handshake pin (e.g., `"11.0.0-rc.2.26504.105"` or `"12.0.0-dev"`).
- **Per-Batch Telemetry Metrics** (recorded on every harness batch, outside the timed window; usable as `primary_metric` or guardrails):

  | Metric | Meaning & Availability |
  | --- | --- |
  | `cpu.thread_cycles_per_operation` | Executing-thread CPU cycles/op (Windows `QueryThreadCycleTime`). Ignores time the thread was descheduled—less noisy than wall time for pure CPU work on busy hosts. |
  | `cpu.thread_ns_per_operation` | Executing-thread CPU time/op (Linux `CLOCK_THREAD_CPUTIME_ID`). |
  | `pmu.instructions_per_operation`, `pmu.hardware_cycles_per_operation`, `pmu.branch_misses_per_operation`, `pmu.cache_misses_per_operation` | Hardware PMU counters via `perf_event_open` (**Linux x64 only**, when `perf_event_paranoid` allows it). Branch-miss and cache-miss deltas directly test `JIT-12`/`JIT-13` and `MEM-*` mechanisms. |
  | `gc.gen0_collections`, `gc.gen1_collections`, `gc.gen2_collections` | GC count deltas over the batch. |
  | `gc.heap_size_bytes`, `gc.fragmented_bytes`, `gc.committed_bytes`, `gc.pinned_objects` | `GC.GetGCMemoryInfo()` snapshot after the batch (retention/fragmentation guardrails). |

  Missing counters are never reported as zero: they come back with availability `not_supported` (OS/kernel), `not_collected`, or `not_applicable` (thread-CPU/PMU metrics when a batch hops threads, e.g. async scenarios)—check availability in `lab.compare` before relying on a platform-specific metric. Thread-CPU metrics measure only the executing thread: use wall-time `scenario.ns_per_operation` for parallel, blocking, or I/O-bound scenarios.

### Execute & Compare (`lab.run` -> `lab.compare`)

1. **Execute:**
   ```json
   {"request":{"action":"start","target_id":"tgt_...","expected_target_epoch":"0","plan_id":"pln_...","idempotency_key":"exec-plan-1"}}
   ```
   Poll `status` until terminal `Completed`; extract `result_id` (`execution_id`).
2. **Compare:**
   ```json
   {"request":{"execution_id":"exe_...","include_objectives":true,"include_factorial":false}}
   ```
   - Inspect effect direction (lower is better for `ns_per_operation`; higher is better for throughput), confidence intervals, quality flags, reason codes, and allocation deltas (distinguishing process-wide vs thread-attributed allocations and preserving zero-allocation observations).
   - Update the hypothesis via `revise_hypothesis` with the resulting `comparison_id` in `evidence_ids`.

## Calibrated live measurement loop

Use `create_live_benchmark_plan` and `live_benchmark` for repeated measurements inside a running process with a registered synchronous scenario and a harness advertising `live-calibrated-batches/v1`. EventPipe profiles natural traffic; live calibration deliberately repeats the scenario and requires safe reset/validation hooks.

1. Profile the target, select the registered scenario, and freeze `target_id`, `expected_target_epoch`, `scenario_id`, `variant`, and optional `policy` through `lab.experiment` action `create_live_benchmark_plan`.
2. Run `lab.run` action `live_benchmark` with `plan_id` and `idempotency_key`. Poll its operation to quiescence and retain its result and raw `artifact_id`.
3. For ReJIT, use the verified original-body control for the baseline, apply the candidate through the existing patch workflow, and create a new plan at the resulting epoch with `mutation_id` and `compilation_control_id`. Supply the baseline result as `calibration_result_id` to keep batch sizes equal. Old plans fail after the target epoch changes.
4. Query `live_benchmark_summary` with distinct `result_ids` to aggregate each compatible modification separately. Query `live_benchmark_comparison` with disjoint `baseline_result_ids` and `candidate_result_ids` for descriptive cost ratios and allocation deltas. Raw iterations remain available through `artifact_slice`; `history` lists `live_benchmark_plan` and `live_benchmark_result`.
5. To measure up to 32 synchronous scenarios/variants sequentially under a single measurement lock without per-scenario plan boilerplate, call `live_benchmark_batch`:
   ```json
   {"request":{"action":"live_benchmark_batch","target_id":"tgt_...","expected_target_epoch":"0","scenarios":[{"scenario_id":"parser.bench","variant":"baseline"},{"scenario_id":"parser.bench","variant":"candidate"}],"idempotency_key":"lbb-1"}}
   ```

Review warmup convergence, drift, variability, short-iteration, and timer-floor warnings before choosing the next modification. Every group preserves per-run process/epoch/mutation provenance. Do not treat repeated batches as independent sessions, drop inconvenient runs, or treat `stable_live_observation` as a causal guarantee. Live comparisons have `promotion_eligible: false`; use randomized native trials and fresh normal builds for confirmation.

## 6. Autonomous Scratch-Benchmark Loop (`scaffold`)

Use a disposable scratch project to falsify a micro-mechanism quickly (e.g., "does the two-`ref` cursor drop the bounds check and win?") before touching the real application. Results are exploratory evidence; real changes still go through registered variants and [fresh normal-build confirmation](advanced-lab.md).

1. **Scaffold** (creates an isolated project wired to the installed harness):
   ```text
   <host> scaffold <abs-scratch-dir> [--scenario <id>] [--unsafe] [--force]
   ```
   Output JSON includes `project_path`, `program_path`, `expected_output_dll_path`, `build_command`, and `allow_unsafe_blocks`. The generated `ScratchBench.csproj` ignores repository `Directory.Build.props` / central package management, sets `<AllowUnsafeBlocks>false</AllowUnsafeBlocks>` by default (safe mode; pass `--unsafe` only when `unsafe` mode is active/approved), and enables Tiered PGO. Edit `ExecuteBaseline` / `ExecuteCandidate` in `Program.cs` and keep `Validate()` as an independent oracle.
2. **Build & start the live target:** run the `build_command`, then start `dotnet <expected_output_dll_path> <abs-workspace>` as a background process (it prints `pid`/`target_id` and stays alive until stdin closes). Re-run `lab.discover` `targets`/`scenarios`, then `create_plan` + `lab.run` `start` as usual.
3. **Iterate:** stop the process, edit, rebuild, restart, re-discover the new PID/target, and freeze a new plan whenever code changes (the variant code is part of the treatment).
4. **Clean up** the scratch directory after the target exits; keep catalog evidence.

### Isolated microbenchmarks (`benchmarkdotnet`)

For method-level microbenchmarks, use the BenchmarkDotNet engine:

1. Generate `<host> scaffold <abs-scratch-dir> --engine benchmarkdotnet` and replace its `[Benchmark]` methods and independent setup oracle with the workload. One invocation should represent one completed operation; return or consume results to prevent dead-code elimination.
2. Inspect all benchmark/setup/cleanup code and resolved configuration for side effects, then build the emitted project in Release. Keep source and generated binaries in the scratch directory.
3. Run via `lab.run`:

```json
{"request":{"action":"benchmarkdotnet","executable_path":"D:\\Workspaces\\AI\\bench\\bin\\Release\\net10.0\\ScratchBench.dll","idempotency_key":"bdn-1","filter":"*","job":"default","launch_count":2,"maximum_duration_seconds":600}}
```

4. Poll `status` and read the operation's `result_id` with `lab.query` view `record`. `benchmarkdotnet_result` history lists these runs. Inspect retained full JSON using `artifact_ids` and `artifact_slice`; it includes pilot, overhead, warmup, actual, and result observations. Mean/median/dispersion, confidence intervals, launch counts, allocation bytes/op, and GC measurement denominators are also summarized in the result.

BenchmarkDotNet performs calibration, overhead evaluation, adaptive warmup, repeated measurements, and memory diagnostics in isolated processes. `short` is exploratory; `dry` only checks execution. Failed jobs retain output and available reports. Preserve both the source scratch directory and `evidence_directory`, including generated build files. These results are not inputs to `lab.compare`: within-launch iterations are not independent randomized blocks, and `promotion_eligible` remains false. Confirm adoption through a frozen DotNetLab plan and fresh normal builds.

### Owned-Process JIT Disassembly (`capture_jit_disasm`)

Launches a fresh owned process with `DOTNET_JitDisasm=<method_filter>`, runs the scenario variant through warmup so Tier 1 + Dynamic PGO code exists, and stores the full listing. Unlike live `lab.inspect` `native`, it **works for generic methods, `Span<T>`/`ref struct` signatures, `Vector128/256<T>` code, and shows the code as inlined into callers.**

```json
{"request":{"action":"capture_jit_disasm","method_filter":"ScratchScenario:Execute*","scenario_id":"scratch-bench","variant":"candidate","executable_path":"D:\\scratch\\bench\\bin\\Release\\net10.0\\ScratchBench.dll","idempotency_key":"jd-1"}}
```

- Provide **exactly one** of `executable_path` (an existing `.dll` with adjacent `.runtimeconfig.json`/`.deps.json`) or `build_id` (registered normal build). Optional: `operations` (default 1000), `warmup_batches` (5), `tiered_pgo` (`true`), `require_tier1` (default `true` when `tiered_pgo: true`—automatically retries warmup until matched methods promote to Tier 1), `command_args` (arbitrary CLI args for non-harness binaries), `maximum_duration_seconds` (60).
- For direct baseline-vs-candidate assembly diffs, use `lab.run` `action="compare_jit_disasm"` (runs both builds and persists a citeable `jit_disasm_diff` record), or diff any two existing `jit_disasm_result` records via `lab.inspect` `action="jit_disasm_diff"`. Score offline `DOTNET_JitDisasm` `.dasm` dumps via `lab.inspect` `action="score_disasm_file"`:
  ```json
  {"request":{"action":"compare_jit_disasm","method_filter":"ScratchScenario:Execute*","baseline_executable_path":"D:\\Workspaces\\AI\\base\\ScratchBench.dll","baseline_scenario_id":"scratch-bench","baseline_variant":"baseline","candidate_executable_path":"D:\\Workspaces\\AI\\cand\\ScratchBench.dll","candidate_scenario_id":"scratch-bench","candidate_variant":"candidate","wait_seconds":30,"idempotency_key":"jdiff-1"}}
  {"request":{"action":"jit_disasm_diff","baseline_result_id":"jit-disasm-base","candidate_result_id":"jit-disasm-cand","highest_tier_only":true}}
  {"request":{"action":"score_disasm_file","file_path":"D:\\Workspaces\\AI\\dump.dasm","highest_tier_only":true}}
  ```
- `method_filter` uses `DOTNET_JitDisasm` syntax: `Type:Method`, wildcards `*`, space-separated list; ≤ 256 printable ASCII chars. Keep it narrow—output is capped at 16 MiB.
- Poll `status` → `result_id`, then read parsed summaries and bounded assembly:
  ```json
  {"request":{"view":"jit_disasm","result_id":"jit-disasm-...","method_substring":"ExecuteCandidate","tier_filter":"Tier1","highest_tier_only":true,"include_asm":true,"max_asm_chars":16384}}
  ```
  Each method reports `tier`, `code_size_bytes`, `stack_alloc_bytes`, `prolog_zeroing_bytes`, `bounds_check_count` (`CORINFO_HELP_RNGCHKFAIL`), `allocation_helper_count`, `write_barrier_count`, `cast_helper_count`, `get_type_call_count`, `sign_extend_index_count`, `stack_reference_count`, `vzeroupper_count`, `direct_call_count`, `indirect_call_count`, `simd_instruction_count`, and `top_inlined_callees`—compare baseline vs candidate numbers **and the actual x64 lines** before spending a timed run, actively aiming to minimize `code_size_bytes`, reduce x64 instruction/line count, and avoid unnecessary C# code bloat (`JIT-03b`).
- Several listings for one method are normal (Tier 0 → instrumented → Tier 1/OSR). Use `highest_tier_only: true` or `tier_filter: "Tier1"` (matches `Tier1`, `Tier1-OSR`, `FullOpts`) to inspect the promoted Tier 1 listing.

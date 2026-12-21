# CLI and MCP Reference

This document covers the `Tedd.DotNetLab.Host` (`dotnetlab`) command-line interface and the MCP tool catalog exposed to AI coding agents.

> [!NOTE]
> If you installed `Tedd.DotNetLab` via `tools/install.ps1` or `tools/install.sh`, `dotnetlab` is available directly on your `PATH`. When running from a build directory or release ZIP without the shim, replace `dotnetlab` below with `dotnet /path/to/Tedd.DotNetLab.Host.dll`.

---

## CLI Commands

### Setup, Self-Update, and Client Configuration

```text
dotnetlab update [options]
dotnetlab install [all|codex|claude|cursor|antigravity] [options]
dotnetlab uninstall [all|codex|claude|cursor|antigravity] [options]
```

`dotnetlab update` detects where `Tedd.DotNetLab` is installed (archive/script directory or `.NET` tool), checks GitHub Releases, verifies the archive SHA-256 checksum, prompts to stop any running instances using that installation directory (or stops them automatically in batch mode with `--kill` / `--stop-running` / `--yes` / `-y`), and upgrades in place. Supported options: `--version <tag|latest>`, `--repo <owner/repo>`, `--install-dir <path>`, `--kill` (`--stop-running`, `--yes`, `-y`), `--batch` (`--no-prompt`), `--force`, and `--check` (`--dry-run`).

`dotnetlab install` copies the bundled `dotnetlab` agent skill and registers the `dotnetlab` MCP server idempotently (with `--roll-forward Major` and `DOTNET_ROLL_FORWARD_TO_PRERELEASE=1`) while preserving all unrelated client settings.

| Option | Description |
| --- | --- |
| `all \| codex \| claude \| cursor \| antigravity` | Target AI client(s) to configure—accepts `agy` as an alias for `antigravity` and comma-separated lists like `cursor,antigravity` (default: `all`). |
| `--workspace <path>` | Workspace directory for `catalog.sqlite` and `artifacts/`. Project scope defaults to `<project-dir>/.DotNetLab`. User scope defaults to `%LOCALAPPDATA%\Tedd.DotNetLab\workspace` on Windows or `~/.local/share/dotnetlab/workspace` on Linux. |
| `--scope <user\|project>` | Install into user-wide config (`~/.codex`, `~/.claude`, `~/.cursor`, `~/.gemini/config`) or project-scoped config (`.codex/config.toml`, `.agents/skills`, `.agents/mcp_config.json`, `.claude/skills`, `.mcp.json`, `.cursor/skills`, `.cursor/mcp.json`). Default: `user`. |
| `--project-dir <path>` | Target repository directory when `--scope project` is selected (default: current directory). |
| `--enable-native-extension` | Appends `--enable-native-extension` to the registered MCP server arguments so `lab.patch` is available. |
| `--underscore-tools` | Exposes MCP tool names with underscores (`lab_discover`, `lab_run`, …) instead of dots (`lab.discover`, …) for strict MCP hosts. |
| `--server-name <name>` | MCP server key and skill folder name (default: `dotnetlab`). |
| `--dotnet <executable>` | Explicit `dotnet` host path to record in MCP client configuration. |
| `--codex-home` / `--claude-home` / `--claude-config` / `--cursor-home` / `--antigravity-home` | Override user-scope client config directories/files (useful for custom home layouts or CI testing). |
| `--dry-run` | Prints the planned skill/config paths as JSON without writing files. |

### MCP Transport and Workspace Lifecycle

| Command | Description |
| --- | --- |
| `dotnetlab connect <workspace> [--enable-native-extension]` | **Recommended MCP entrypoint.** Connects stdio to the workspace's shared background controller (starting it automatically if needed). |
| `dotnetlab serve <workspace> [--enable-native-extension]` | Runs a dedicated single-client stdio MCP server with exclusive catalog ownership. |
| `dotnetlab init <workspace>` | Initializes `<workspace>` (`catalog.sqlite`, schema v5, resource policy) and prints its canonical root. |
| `dotnetlab compatibility` | Prints build pins, controller runtime state, dependency hashes, and platform feature matrix without opening a workspace. |
| `dotnetlab profiles` | Lists built-in diagnostic/capture profiles (`quiet-validation`, `baseline-context`, `cpu-diagnostic`, `allocation-diagnostic`, `runtime-metrics-context`, `targeted-probes`). |
| `dotnetlab schema <name>` | Prints a versioned JSON Schema (`measurement`, `plan`, `comparison`, `capabilities`, `error`, etc.) without opening a workspace. |
| `dotnetlab call <workspace> <tool> [--request <json>\|--request-file <path>] [--wait]` | Invokes any MCP tool (`lab.discover`/`lab_discover`, `lab.inspect`, `lab.experiment`, `lab.run`, `lab.query`, `lab.compare`, `lab.patch`) from CLI via `--request`, `--request-file`, or `stdin`, optionally polling accepted operations to terminal completion with `--wait`. |
| `dotnetlab capture <workspace> <pid> <profile> <seconds>` | Convenience command: captures an EventPipe trace from `<pid>`. |
| `dotnetlab hotspots <workspace> <pid-or-capture-id> [--profile <name>] [--seconds <n>] [--ranking self\|inclusive\|both] [--top <n>] [--exclude-idle] [--exclude-framework] [--exclude <pattern>]` | One-shot CPU/allocation hotspot analysis: captures (if given a PID), runs stack analysis, and prints top `self`/`inclusive` hotspots (optionally excluding idle/wait frames, `.NET` framework frames, or custom substrings). |
| `dotnetlab allocations <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--top <n>] [--no-stacks]` | One-shot allocation type & call-stack analysis (`allocation-diagnostic`): captures (if given a PID), aggregates top allocated types, and runs symbolized allocation stack analysis. |
| `dotnetlab inlining <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--all] [--top <n>]` | One-shot JIT inlining `FailReason` and lock-contention analysis (`jit-and-contention-diagnostic`). |
| `dotnetlab disasm <workspace> <dll-or-build-id> <method-filter> [--scenario <id>] [--variant <name>] [--method <substr>] [--tier <tier>]` | One-shot Tier 1 x64 JIT disassembly (`capture_jit_disasm`): warms Tiered PGO and prints codegen counters (`bounds_check_count`, `simd_instruction_count`, `stack_alloc_bytes`) plus assembly. |
| `dotnetlab import <workspace> <path> <media-type>` | Imports a local file (such as a `.dll`, `.json`, `.diff`, or `.nettrace`) into the content-addressed workspace store and prints its `Artifact` record. |
| `dotnetlab backup <workspace>` | Creates a verified consistent SQLite backup of the workspace catalog. |
| `dotnetlab checkpoint <workspace> [--truncate]` | Checkpoints the SQLite WAL journal (optionally truncating the WAL file). |

`dotnetlab call` starts or reuses the workspace's shared controller over its current-user-only named pipe. Accepted background operations continue after the CLI exits; poll `status` or request `cancel` with the returned operation ID. The controller exits after five seconds with no clients or active operations, once uncertain target measurements are reconciled.

---

## MCP Tool Catalog

Every MCP tool accepts a single top-level argument `{"request": { ... }}` using `action` (or `view` for `lab.query`) as the polymorphic discriminator. All 64-bit integers (`epoch`, `revision`, `seed`, `start_time_utc_ticks`, byte offsets) are serialized as canonical decimal strings to prevent IEEE-754 precision loss.

### 1. `lab.discover` — Environment, Targets, and Capabilities

| `action` | Purpose |
| --- | --- |
| `workspace` | Returns workspace identity, schema version, and active `WorkspacePolicyRevision` resource limits. |
| `compatibility` | Returns build pins, controller runtime compatibility, dependency hashes, and platform matrix (optionally including retained observations for `target_id`). |
| `profiles` | Lists diagnostic/capture profiles, EventPipe provider configurations, and data classes. |
| `targets` | Discovers local `.NET` processes with accessible diagnostic pipes and binds `(target_id, pid, start_time_utc_ticks)`. |
| `capabilities` | Evaluates live capabilities (`eventpipe`, `registered_scenarios`, `native_inspection`, `rejit`, `timing_probes`) on `target_id`. |
| `scenarios` | Performs a cooperative harness handshake with `target_id`, returning registered scenario IDs, versions, input hashes, variants, and runtime footprint (supports optional `filter`, `limit`, and `cursor`). |
| `profiler` | Queries the loaded CoreCLR native profiler handshake (`ICorProfilerInfo12`, startup vs. attach, inliner handling, active epoch). |
| `lock_status` | Probes (or optionally waits on) the machine-wide measurement mutex and reports active holder metadata (`active_holder`) and active concurrent `under_load` runs. |
| `host_status` | Samples host CPU load, memory pressure, power/CPU throttling, top busy external processes, and lock availability over a short bounded window (`sample_milliseconds`, default `150`, range `50..1000`) to check if the host is quiet before running or re-running benchmarks. |

### 2. `lab.inspect` — Records, Stored Assemblies, and Live Disassembly

| `action` | Purpose |
| --- | --- |
| `record` / `artifact` | Reads an immutable/versioned catalog record or artifact metadata descriptor. |
| `methods` | Lists managed methods, tokens, MVIDs, and signatures in an imported `.dll` PE image. |
| `il` | Disassembles stored CIL instructions and exception clauses for a method token in an imported `.dll`. |
| `native` | Captures a verified snapshot of JIT-compiled x64 machine code tiers from a live profiled target. |
| `offline_native` | Decodes x64 disassembly (`Iced`) from a previously captured native code snapshot artifact. |
| `native_diff` | Computes structured x64 instruction diffs between original and candidate native snapshots. |

### 3. `lab.experiment` — Notebook Ledger, Preregistered Plans, and Freezing

| `action` | Purpose |
| --- | --- |
| `create_hypothesis` / `revise_hypothesis` | Records falsifiable mechanism claims and quantitative predictions in the experiment ledger. |
| `create_work_item` / `revise_work_item` | Tracks investigation questions and DAG dependencies (rejecting cycles). |
| `record_investigation` | Claims or revises an area and approach, with notes, evidence references, and a pull request link. |
| `create_candidate` / `record_decision` | Registers optimization candidates and records evidence-backed adoption/rejection decisions. |
| `create_plan` | Freezes an experiment plan (1-variant non-confirmatory diagnostic/exploratory runs, 2-arm A/B, multi-variant, or $2 \times 2$ `FactorialDesign`, primary metric, guardrails, warmup, seed, optional `target_runtime_version`, and optional `expected_load`: `"quiet"` or `"under_load"`). |
| `create_quantile_plan` | Freezes a cluster-bootstrapped tail-latency quantile plan (e.g., p50, p95, p99) over paired runs or observation sets. |
| `create_individual_latency_plan` | Freezes a per-operation individual latency capture plan. |
| `create_baseline` / `set_baseline_alias` | Seals control runs into an immutable baseline fingerprint and binds named baseline aliases. |
| `register_normal_build` | Validates and pins a flat managed `.dll` + `.deps.json` + `.runtimeconfig.json` build bundle for fresh-process confirmation. |
| `create_confirmation_plan` | Freezes a confirmatory holdout plan binding baseline & candidate normal builds, source diff/manifest, equivalence rationale, and prior exploratory evidence. |
| `prepare_profiler_attachment` | Freezes target/runtime/binary SHA-256 identity for one-shot Windows live profiler attachment. |
| `register_cil_candidate` | Validates a replacement CIL method body against metadata/signature/local/branch safety contracts. |
| `register_compiled_candidate` | Extracts a selected method from an imported rebuilt assembly and remaps its CIL references into the live target's existing metadata; accepts `compiled_artifact_id`, `method_token`, `inspection_id`, `base_il_hash`, and `components`. Does not execute or load the candidate assembly. |
| `create_compilation_control` / `create_native_trial` / `create_native_series` | Freezes baseline ReJIT compilation controls and paired native ReJIT trials/multi-session series. |

### 4. `lab.run` — Asynchronous Execution, Capture, and Lifecycle Jobs

| `action` | Purpose |
| --- | --- |
| `start_capture` / `stop_capture` | Starts or stops a bounded EventPipe diagnostic trace capture on a target process. |
| `analyze_capture` / `analyze_stacks` | Launches isolated `TraceWorker` parsing for GC/counter timelines or inclusive/exclusive CPU & allocation call-stack hotspots. |
| `start` | Executes a frozen `ExperimentPlan` against a cooperative target harness (supports optional `expected_load` and `allow_concurrent` when `expected_load="under_load"`). |
| `live_benchmark` / `live_benchmark_batch` | Runs calibrated live benchmarks for one scenario or up to 32 scenarios under one measurement lock (supports optional `expected_load` and `allow_concurrent`). |
| `benchmarkdotnet` | Runs isolated Release BenchmarkDotNet microbenchmarks with process-tree accounting, full JSON/CSV retention, and host quality scoring (supports optional `expected_load` and `allow_concurrent`). |
| `individual_latencies` | Executes a frozen `IndividualLatencyPlan` and retains the per-operation latency vector (supports optional `expected_load` and `allow_concurrent`). |
| `compare_quantiles` | Runs deterministic cluster bootstrap inference over registered quantile blocks/observations. |
| `start_confirmation` | Launches fresh, diagnostics-disabled OS processes per randomized block arm to confirm a candidate in normal builds. |
| `attach_profiler` / `reconcile_profiler_attachment` | Executes or reconciles a prepared live Windows profiler attachment. |
| `compare_native_series` / `register_native_series_results` | Evaluates multi-session native ReJIT trial series. |
| `status` / `cancel` | Polls read-only operation state or requests cooperative/process cancellation. |

### 5. `lab.query` — Evidence Views and Bounded Slice Retrieval

Supported `view` values:
- **Hotspots & Traces:** `hotspots` (inclusive/exclusive rankings, with optional `exclude_idle`, `exclude_framework`, and `exclude_patterns`), `sampled_method` (exact or automatic substring matching with `top_callers` and `top_callees`), `allocations` (top allocated types with optional time-window slicing and filter), `allocation_stacks` (symbolized per-type allocation call stacks from `analyze_stacks`), `metric`, `gc_timeline`, `suspensions`, `counters`, `counter_window`, `run_window`, `available_evidence`.
- **Latencies & Native:** `individual_latency_slice`, `verify_native_trial`, `native_series_comparison`.
- **Catalog, Quality & Chunks:** `benchmark_quality` (full 0–100 benchmark quality score, host resource delta, timing noise metrics, ranked cause breakdown, top external processes, and monitor overhead by `operation_id`, `result_id`, or `report_id`), `operation`, `investigations` (exact target keys, area, or area and approach), `record`, `history`, `artifact_slice` (reads chunked oversized MCP responses or artifacts), `controller_resources`, `operation_policy`.

Evidence administration is available through `dotnetlab call <workspace> <tool>`, with a JSON request on stdin. These actions are excluded from connected MCP schemas:

| CLI tool | Actions / views |
| --- | --- |
| `lab.experiment` | `prepare_export`, `prepare_bundle_import`, `prepare_deletion`, `prepare_retention`, `pin_evidence`, `prepare_reference_release` |
| `lab.run` | `start_export`, `import_bundle`, `analyze_imported_capture`, `start_deletion`, `release_references`, `recover_artifacts`, `backup_catalog`, `checkpoint_catalog` |
| `lab.query` | `artifact_retention`, `artifact_references`, `artifact_recovery`, `verify_catalog_backup`, `verify_export`, `verify_bundle_import`, `imported_members` |

For example:

```powershell
'{"action":"backup_catalog","idempotency_key":"backup-1"}' | dotnetlab call <workspace> lab.run
```

### 6. `lab.compare` — Statistical Inference and Promotion Gates

Evaluates a completed `execution_id`:
- Standard exploratory/confirmatory paired block designs (`CompareRequest(ExecutionId)`): log-ratio Welch/paired $t$-intervals, Holm-Bonferroni family-wise error adjustment, TOST equivalence, and primary + guardrail `IncludeObjectives: true` Pareto vectors.
- $2 \times 2$ factorial designs (`IncludeFactorial: true`): main effects $A$, $B$, and interaction contrast $AB$ (detecting synergy vs. redundancy/interference).
- Fresh normal-build confirmation (`NormalBuildConfirmation: true`): verifies 100% session uniqueness, build hashes, quiet runtime invariants, and frozen exploratory provenance before setting `promotion_eligible: true`.

### 7. `lab.patch` — Optional Live Native Probes and CIL ReJIT (`--enable-native-extension`)

| `action` | Purpose |
| --- | --- |
| `prepare_probe` / `flush_probes` | Instruments qualified startup targets with low-overhead synchronous invocation/elapsed probes and flushes aggregated counters. |
| `preflight` | Verifies CIL replacement safety, caller inlining closure (up to 31 callers), and memory budgets without mutating execution. |
| `apply` | Applies a preflighted CIL ReJIT transaction, runs untimed correctness validation, advances target epoch, and records compilation state. |
| `restore_original` / `recover_interrupted` | Reverts a mutated method and its inliners back to original IL and verifies post-restore correctness. |
| `prepare_original_control` / `run_compilation_control` / `run_native_trial` | Runs ReJIT-of-original-IL compilation controls so ReJIT tiering mechanics are separated from candidate code changes. |

---

## Contract JSON Schemas (`schemas/api/v1`)

Machine-readable JSON Schemas (Draft 2020-12) for plans, measurements, capabilities, comparisons, and errors live under [`schemas/api/v1`](../schemas/api/v1). Regenerate them after contract changes via `tests/export-contract-schemas.ps1`, or print an individual schema with `dotnetlab schema <name>`.

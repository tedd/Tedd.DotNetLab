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
| `--mode <safe\|unsafe>` | Sets the initial workspace C# code safety mode (`safe` by default; preserves an existing workspace's current mode when omitted). Alias: `--code-safety-mode`. |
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
| `dotnetlab init <workspace> [--mode safe\|unsafe] [--rationale <text>]` | Initializes `<workspace>` (`catalog.sqlite`, schema v5, resource policy, and code safety mode, defaulting to `safe`) and prints its canonical root and active `code_safety` policy. |
| `dotnetlab mode <workspace> [safe\|unsafe] [--rationale <text>]` | Gets or sets the workspace C# code safety mode (`safe` by default, forbidding `/unsafe` / `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`, or `unsafe` to permit `/unsafe`). Forwards through an active shared controller automatically. |
| `dotnetlab scaffold <output-dir> [--scenario <id>] [--engine harness\|benchmarkdotnet] [--unsafe] [--force]` | Creates an isolated scratch benchmark project wired to the harness or BenchmarkDotNet (`<AllowUnsafeBlocks>false</AllowUnsafeBlocks>` by default; pass `--unsafe` to enable `/unsafe`). |
| `dotnetlab compatibility` | Prints build pins, controller runtime state, dependency hashes, and platform feature matrix without opening a workspace. |
| `dotnetlab profiles` | Lists built-in diagnostic/capture profiles (`quiet-validation`, `baseline-context`, `cpu-diagnostic`, `allocation-diagnostic`, `runtime-metrics-context`, `jit-and-contention-diagnostic`, `responsiveness-diagnostic`, `targeted-probes`). |
| `dotnetlab schema <name>` | Prints a versioned JSON Schema (`measurement`, `plan`, `comparison`, `capabilities`, `error`, etc.) without opening a workspace. |
| `dotnetlab call <workspace> <tool> [--request <json>\|--request-file <path>] [--wait]` | Invokes any MCP tool (`lab.discover`/`lab_discover`, `lab.inspect`, `lab.experiment`, `lab.run`, `lab.query`, `lab.compare`, `lab.patch`) from CLI via `--request`, `--request-file`, or `stdin`, optionally polling accepted operations to terminal completion with `--wait`. |
| `dotnetlab capture <workspace> <pid> <profile> <seconds>` | Convenience command: captures an EventPipe trace from `<pid>`. |
| `dotnetlab hotspots <workspace> <pid-or-capture-id> [--profile <name>] [--seconds <n>] [--ranking self\|inclusive\|both] [--top <n>] [--exclude-idle] [--exclude-framework] [--exclude <pattern>]` | One-shot CPU/allocation hotspot analysis: captures (if given a PID), runs stack analysis, and prints top `self`/`inclusive` hotspots (optionally excluding idle/wait frames, `.NET` framework frames, or custom substrings). |
| `dotnetlab allocations <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--top <n>] [--no-stacks]` | One-shot allocation type & call-stack analysis (`allocation-diagnostic`): captures (if given a PID), aggregates top allocated types, and runs symbolized allocation stack analysis. |
| `dotnetlab inlining <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--all] [--top <n>]` | One-shot JIT inlining `FailReason` and lock-contention analysis (`jit-and-contention-diagnostic`). |
| `dotnetlab disasm <workspace> <dll-or-build-id> <method-filter> [options]` | One-shot Tier 1 x64 JIT disassembly (`capture_jit_disasm`) with guaranteed Tier 1 warmup retry, full codegen scorecard (`prolog_zeroing_bytes`, `bounds_check_count`, `cast_helper_count`, `get_type_call_count`, `write_barrier_count`, `simd_instruction_count`, `top_inlined_callees`), `--args` CLI support, `--scorecard`, and `--diff <candidate>` two-build diffing. |
| `dotnetlab compare-builds <workspace> <baseline> <candidate> [options]` | One-step randomized interleaved `A/B/A/B` build suite comparison (`compare_builds`) across harness DLLs or CLI executables, with default quiet-CPU gating (`--quiet-cpu`), physical-core/CCD/custom affinity (`--affinity none\|physical\|ccd\|single-core\|<mask>`), intentional `--under-load`, thread cycle ratios, and optional `--reference <native-exe>` ratios. |
| `dotnetlab screen <workspace> --pid <pid> --scenario <id> [options]` | Low-ceremony randomized screening pass (`screen`) with auto-calibrated operations, AutoSettle warmup, quiet-CPU gating (`--quiet-cpu`, `--affinity`, `--under-load`), and persisted `screen_result` evidence IDs. |
| `dotnetlab launch-capture <workspace> <exe-or-dll> <profile> <seconds> [options]` | Launches a `.NET` target directly under EventPipe (`launch_capture`) with immediate, `--delay-ms`, `--stdout-regex`, `--event-provider`/`--event-name`, or `--gc-spike-ms` triggers and clean `completed_partial` exit handling. |
| `dotnetlab diff-analysis <workspace> <baseline-id> <candidate-id> [options]` | Duration-normalized EventPipe diff (`compare_analyses`) across two trace analyses, stack analyses, or captures, ranking top improvements and regressions. |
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
| `workspace` | Returns workspace identity, schema version, inferred `default_repository`, `known_repositories`, active `code_safety` mode (`safe` default vs `unsafe`, `allow_unsafe_blocks`, consultation policy, and guidance), and active `WorkspacePolicyRevision` resource limits. |
| `compatibility` | Returns build pins, controller runtime compatibility, dependency hashes, and platform matrix (optionally including retained observations for `target_id`). |
| `profiles` | Lists diagnostic/capture profiles, EventPipe provider configurations, and data classes. |
| `targets` | Discovers local `.NET` processes with accessible diagnostic pipes and binds `(target_id, pid, start_time_utc_ticks)`. |
| `capabilities` | Evaluates live capabilities (`eventpipe`, `registered_scenarios`, `native_inspection`, `rejit`, `timing_probes`) on `target_id`. |
| `scenarios` | Performs a cooperative harness handshake with `target_id`, returning registered scenario IDs, versions, input hashes, variants, and runtime footprint (supports optional `filter`, `limit`, and `cursor`). |
| `profiler` | Queries the loaded CoreCLR native profiler handshake (`ICorProfilerInfo12`, startup vs. attach, inliner handling, active epoch). |
| `lock_status` | Probes (or optionally waits on) the machine-wide measurement mutex and reports active holder metadata (`active_holder`) and active concurrent `under_load` runs. |
| `host_status` | Samples host CPU load, memory pressure, GPU/disk queue pressure, power/CPU throttling, CPU topology (`cpu_topology`: physical cores, SMT, LLC/CCD masks), top busy external processes, and lock availability over a short bounded window (`sample_milliseconds`, default `150`, range `50..1000`). |

### 2. `lab.inspect` — Records, Stored Assemblies, and Live Disassembly

| `action` | Purpose |
| --- | --- |
| `record` / `artifact` | Reads an immutable/versioned catalog record (supports `include_assembly_hashes: false` / `compact: true`) or artifact metadata descriptor. |
| `jit_disasm_diff` | Diffs two retained `jit_disasm_result` records across matched methods (code size, stack frame, prolog zeroing, bounds checks, casts, write barriers, SIMD, inlined callees, regression flags) and persists a `jit_disasm_diff` record. |
| `score_disasm_file` | Parses and scores an existing offline `.dasm` text file without launching a target process. |
| `methods` | Lists managed methods, tokens, MVIDs, and signatures in an imported `.dll` PE image. |
| `il` | Disassembles stored CIL instructions and exception clauses for a method token in an imported `.dll`. |
| `native` | Captures a verified snapshot of JIT-compiled x64 machine code tiers from a live profiled target. |
| `offline_native` | Decodes x64 disassembly (`Iced`) from a previously captured native code snapshot artifact. |
| `native_diff` | Computes structured x64 instruction diffs between original and candidate native snapshots. |

### 3. `lab.experiment` — Notebook Ledger, Preregistered Plans, and Freezing

| `action` | Purpose |
| --- | --- |
| `set_code_safety_mode` | Switches the workspace C# code safety mode (`safe` or `unsafe`). Switching to `unsafe` requires `user_approved: true` (attesting explicit user consultation) and a non-empty `rationale`. |
| `create_hypothesis` / `revise_hypothesis` | Records falsifiable mechanism claims and quantitative predictions in the experiment ledger. |
| `create_work_item` / `revise_work_item` | Tracks repository-scoped investigation questions and DAG dependencies (rejecting cycles). `revise_work_item` supports partial patch updates plus `append_dependencies` and `append_evidence_ids`. |
| `record_investigation` | Claims or revises a repository-scoped area and approach (up to 160 chars), with notes, evidence references, `target_keys`, and optional PR link. |
| `create_candidate` / `record_decision` | Registers optimization candidates and records evidence-backed adoption/rejection decisions. |
| `create_plan` | Freezes an experiment plan (1-variant diagnostic, 2-arm A/B, multi-variant, or $2 \times 2$ `FactorialDesign`, primary metric, guardrails with auto-defaulted `analysis.family_size`, `quiet_gate`, `warmup_policy`, seed, optional `target_runtime_version`, and `expected_load`). |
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
| `start_capture` / `stop_capture` | Starts or stops a bounded EventPipe diagnostic trace capture on a target process (supports `allow_early_exit`, `extra_providers`, `trigger`, and automatic host-noise quality tagging). |
| `launch_capture` | Launches a `.NET` executable/DLL directly under EventPipe with immediate, delay, stdout-regex, custom `EventSource` marker, or GC/allocation spike triggers, retaining bounded stdio and clean `completed_partial` exit handling. |
| `compare_builds` | Runs interleaved randomized `A/B/A/B` build comparison across up to 100 harness or CLI scenarios with default quiet-CPU gating, physical-core/CCD affinity, AutoSettle warmup, thread cycles, and optional native `reference` ratios. |
| `screen` | Runs a low-ceremony screening pass (live two-variant target with auto-calibrated ops, or two builds) and persists a citeable `screen_result` (`promotion_eligible: false`). |
| `capture_jit_disasm` / `compare_jit_disasm` | Captures Tier 1 x64 disassembly + full codegen scorecard (harness or arbitrary `--args` CLI target, with automatic Tier 1 warmup retry), or captures & diffs baseline vs candidate builds in one step. |
| `analyze_capture` / `analyze_stacks` | Launches isolated `TraceWorker` parsing for GC/counter/WaitHandle/custom-marker timelines or inclusive/exclusive CPU & allocation call-stack hotspots (with per-thread summaries, thread/time/marker slicing, and local PE-export native symbol resolution). |
| `start` | Executes a frozen `ExperimentPlan` against a cooperative target harness (auto-discovers unregistered live targets; supports optional `expected_load`, `allow_concurrent`, and `quiet_gate`). |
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
- **Hotspots, Threads & Traces:** `hotspots` (supports `thread_id`/`thread_name`/`start_milliseconds`/`end_milliseconds`, `exclude_idle`, `exclude_framework`, `exclude_patterns`), `threads` (per-thread sample & allocation summary), `sampled_method` (accepts `selector` or `filter` alias, thread/time slicing, `top_callers`, `top_callees`), `allocations`, `allocation_stacks` (accepts `type_filter` or `filter` alias, thread/time slicing), `timeline` (bucketed GC/allocation/contention/wait/marker timeline), `marker_correlation` (correlates slow custom `EventSource` frames/phases with GC pauses, allocations, contentions, and waits), `compare_analyses` (duration-normalized before/after EventPipe diff across two analyses, stack analyses, or captures), `metric`, `gc_timeline`, `suspensions`, `counters`, `counter_window`, `run_window`, `available_evidence`. All trace/stack views accept both `analysis_id` and `result_id` aliases interchangeably.
- **Builds, Disasm, Latencies & Native:** `build_comparison` (filtered/paginated rows from `compare_builds`), `jit_disasm` (`highest_tier_only` default `true`, normalized `Tier1` filter, full scorecard), `individual_latency_summary` (compact quantiles without 60+ `assembly_hashes`), `individual_latency_slice`, `verify_native_trial`, `native_series_comparison`.
- **Catalog, Quality & Chunks:** `benchmark_quality` (host quietness score, timing stability score, SNR `signal_to_noise_ratio`/`effect_resolved_above_noise`, `quiet_gate` contention evidence, GPU/disk queue & external process causes), `operation`, `investigations` (`repository`, `all_repositories`, `status`, `prefix`, `sort="recent"`, `compact: true`), `work_items`, `hypotheses`, `record` (`include_assembly_hashes: false`, `compact: true`), `history` (filtered & sorted), `artifact_slice`, `controller_resources`, `operation_policy`.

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

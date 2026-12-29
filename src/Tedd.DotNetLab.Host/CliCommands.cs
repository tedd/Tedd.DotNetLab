using System.Globalization;
using System.Text;
using System.Text.Json;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Mcp;

namespace Tedd.DotNetLab.Host;

internal record CliForwardRequest(string SchemaVersion, string[] Args, string? StandardInput);
internal record CliForwardReply(string SchemaVersion, int ExitCode, string StandardOutput, string StandardError);

internal static class CliCommands
{
    public static bool TryGetHelpText(string[] args, out string helpText)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            helpText = GeneralHelp();
            return true;
        }
        if (args[0] == "help")
        {
            helpText = args.Length >= 2 ? CommandHelp(args[1]) : GeneralHelp();
            return true;
        }
        if (args.Length >= 2 && args[1] is "--help" or "-h")
        {
            helpText = CommandHelp(args[0]);
            return true;
        }
        if (args[0] != "call" && args.Any(a => a is "--help" or "-h"))
        {
            helpText = CommandHelp(args[0]);
            return true;
        }
        helpText = "";
        return false;
    }

    private static string GeneralHelp() =>
        """
        Tedd.DotNetLab CLI

        Usage:
          dotnetlab <command> [arguments]

        Commands:
          version | --version               Print installed version info
          update [options]                  Download and upgrade this dotnetlab installation
          install [clients] [options]       Configure AI clients and copy bundled skill
          uninstall [clients] [options]     Remove AI client configuration and bundled skill
          compatibility                     Check runtime and profiler compatibility
          profiles                          List available EventPipe capture profiles
          schema <name>                     Print wire JSON schema
          scaffold <output-dir> [options]   Create a scratch benchmark harness project
          init <workspace> [options]        Initialize a DotNetLab workspace
          mode <workspace> [safe|unsafe]    Get or set workspace C# code safety mode (default: safe)
          serve <workspace> [options]       Run MCP stdio server
          connect <workspace> [options]     Connect to shared controller MCP stdio
          call <workspace> <tool> [options] Invoke an MCP tool via CLI
          disasm <workspace> <dll-or-build-id> <method-filter> [options]
          compare-builds <workspace> <baseline> <candidate> [options]
          screen <workspace> [options]
          launch-capture <workspace> <exe-or-dll> <profile> <seconds> [options]
          diff-analysis <workspace> <baseline-id> <candidate-id> [options]
          hotspots <workspace> <pid-or-capture-id> [options]
          allocations <workspace> <pid-or-capture-or-analysis-id> [options]
          inlining <workspace> <pid-or-capture-or-analysis-id> [options]
          capture <workspace> <pid> <profile> <seconds>

        Run 'dotnetlab <command> --help' for command-specific options.
        """;

    private static string CommandHelp(string command) => command switch
    {
        "disasm" =>
            "Usage: dotnetlab disasm <workspace> <dll-or-build-id> <method-filter> [--scenario <id>] [--variant <name>] [--args <args>] [--diff <candidate-dll-or-build-id>] [--scorecard] [--all-tiers] [--allow-tier0] [--method <substr>] [--tier <tier>] [--operations <n>] [--warmup <n>] [--no-pgo] [--duration <sec>] [--max-asm-chars <n>]",
        "hotspots" =>
            "Usage: dotnetlab hotspots <workspace> <pid-or-capture-id> [--profile <name>] [--seconds <n>] [--ranking self|inclusive|both] [--top <n>] [--exclude-idle] [--exclude-framework] [--exclude <pattern>]",
        "allocations" =>
            "Usage: dotnetlab allocations <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--top <n>] [--no-stacks]",
        "inlining" =>
            "Usage: dotnetlab inlining <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--all] [--top <n>]",
        "call" =>
            "Usage: dotnetlab call <workspace> <tool> [--request <json>|--request-file <path>] [--wait]",
        "scaffold" =>
            "Usage: dotnetlab scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--unsafe] [--force]",
        "init" =>
            "Usage: dotnetlab init <workspace> [--mode safe|unsafe] [--rationale <text>]",
        "mode" =>
            "Usage: dotnetlab mode <workspace> [safe|unsafe] [--rationale <text>]",
        "update" =>
            SelfUpdater.UsageText,
        "capture" =>
            "Usage: dotnetlab capture <workspace> <pid> <profile> <seconds>",
        "compare-builds" =>
            "Usage: dotnetlab compare-builds <workspace> <baseline-path-or-build-id> <candidate-path-or-build-id> [--reference <path>] [--mode screen|confirmatory] [--filter <glob>] [--blocks <n>] [--operations <n>] [--args <cli-args>] [--format auto|jsonl|json|csv|regex] [--quiet-cpu <pct>] [--affinity none|physical|ccd|single-core|<mask>] [--under-load] [--no-quiet-gate] [--duration <sec>]",
        "screen" =>
            "Usage: dotnetlab screen <workspace> --pid <pid> --scenario <id> [--baseline-variant <v>] [--candidate-variant <v>] [--blocks <n>] [--operations <n>] [--quiet-cpu <pct>] [--affinity none|physical|ccd|single-core|<mask>] [--under-load] [--no-quiet-gate]",
        "launch-capture" =>
            "Usage: dotnetlab launch-capture <workspace> <exe-or-dll> <profile> <seconds> [--args <args>] [--delay-ms <ms>] [--stdout-regex <pattern>] [--event-provider <name>] [--event-name <substr>] [--gc-spike-ms <ms>] [--post-trigger-seconds <n>]",
        "diff-analysis" =>
            "Usage: dotnetlab diff-analysis <workspace> <baseline-id> <candidate-id> [--no-normalize] [--include-idle] [--exclude-framework] [--thread-id <tid>] [--thread-name <substr>] [--top <n>]",
        _ => GeneralHelp()
    };

    public static async Task<(int ExitCode, string Output)> ExecuteAsync(LabService service, string[] args, string? stdIn)
    {
        if(args.Length<2||!Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1])).Equals(
            Path.TrimEndingDirectorySeparator(service.Catalog.Root),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new LabException("invalid_workspace","CLI workspace differs from the connected controller.");
        string command = args[0];
        var stdout = new StringBuilder();
        int exitCode = 0;

        if (command == "init")
        {
            CodeSafetyMode? requestedMode = null;
            string? rationale = null;
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--mode" && i + 1 < args.Length) requestedMode = ParseCodeSafetyMode(args[++i]);
                else if (args[i] == "--rationale" && i + 1 < args.Length) rationale = args[++i];
                else throw new LabException("invalid_request", CommandHelp("init"));
            }
            var safety = requestedMode.HasValue
                ? service.SetCodeSafetyPolicy(requestedMode.Value, rationale ?? (requestedMode.Value == CodeSafetyMode.Unsafe ? "Configured via dotnetlab init" : null), userApproved: true)
                : service.GetCodeSafetyPolicy();
            stdout.AppendLine(Wire.Serialize(new { schema_version = Wire.Version, workspace = service.Catalog.Root, code_safety = safety }));
            return (0, stdout.ToString());
        }
        if (command == "mode")
        {
            if (args.Length == 2)
            {
                stdout.AppendLine(Wire.Serialize(service.GetCodeSafetyPolicy()));
                return (0, stdout.ToString());
            }
            CodeSafetyMode requestedMode = ParseCodeSafetyMode(args[2]);
            string? rationale = null;
            for (int i = 3; i < args.Length; i++)
            {
                if (args[i] == "--rationale" && i + 1 < args.Length) rationale = args[++i];
                else throw new LabException("invalid_request", CommandHelp("mode"));
            }
            var updated = service.SetCodeSafetyPolicy(
                requestedMode,
                rationale ?? (requestedMode == CodeSafetyMode.Unsafe ? "Configured via dotnetlab mode CLI" : null),
                userApproved: true);
            stdout.AppendLine(Wire.Serialize(updated));
            return (0, stdout.ToString());
        }
        if (command == "backup" && args.Length == 2)
        {
            stdout.AppendLine(Wire.Serialize(service.Catalog.CreateBackup()));
            return (0, stdout.ToString());
        }
        if (command == "checkpoint" && args.Length is 2 or 3)
        {
            if (args.Length == 3 && args[2] != "--truncate")
                throw new LabException("invalid_request", "Unknown checkpoint option.");
            stdout.AppendLine(Wire.Serialize(service.Catalog.Checkpoint(args.Length == 3)));
            return (0, stdout.ToString());
        }
        if (command == "call" && args.Length >= 3)
        {
            var parsed = ParseCallOptions(args);
            string body = parsed.InlineRequest ?? stdIn ?? "";
            if (body.Length > 1048576) throw new LabException("resource_limit", "CLI request exceeds 1 MiB.");
            var tools = new LabTools(service);
            var response = await tools.InvokeAsync(args[2], body);
            if (parsed.Wait && response.Status == "ok" && response.Data is { ValueKind: JsonValueKind.Object } dataObj &&
                dataObj.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String &&
                dataObj.TryGetProperty("state", out var stateProp) && stateProp.ValueKind == JsonValueKind.String &&
                stateProp.GetString() is "accepted" or "running" or "cancellation_requested")
            {
                string opId = idProp.GetString()!;
                Operation operation = service.Status(opId);
                while (!Lifecycle.Terminal(operation.State))
                {
                    await Task.Delay(100);
                    operation = service.Status(opId);
                }
                response = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(operation, Wire.Json), null, null, null);
                if (operation.State != OperationState.Completed) exitCode = 1;
            }
            if (response.Status == "error") exitCode = 1;
            stdout.AppendLine(Wire.Serialize(response));
            return (exitCode, stdout.ToString());
        }
        if (command == "import" && args.Length == 4)
        {
            stdout.AppendLine(Wire.Serialize(await service.ImportAsync(args[2], args[3])));
            return (0, stdout.ToString());
        }
        if (command == "capture" && args.Length == 5)
        {
            int pid = int.Parse(args[2], CultureInfo.InvariantCulture), seconds = int.Parse(args[4], CultureInfo.InvariantCulture);
            var target = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var operation = service.StartCapture(target.Id, target.Epoch, args[3], seconds, Wire.Id("cli"));
            stdout.AppendLine(Wire.Serialize(operation));
            while (!Lifecycle.Terminal((operation = service.Status(operation.Id)).State)) await Task.Delay(100);
            stdout.AppendLine(Wire.Serialize(operation));
            if (operation.State != OperationState.Completed) exitCode = 1;
            return (exitCode, stdout.ToString());
        }
        if (command == "disasm" && args.Length >= 4)
        {
            return await ExecuteDisasmAsync(service, args);
        }
        if (command == "hotspots" && args.Length >= 3)
        {
            return await ExecuteHotspotsAsync(service, args);
        }
        if (command == "inlining" && args.Length >= 3)
        {
            return await ExecuteInliningAsync(service, args);
        }
        if (command == "allocations" && args.Length >= 3)
        {
            return await ExecuteAllocationsAsync(service, args);
        }
        if (command == "compare-builds" && args.Length >= 4)
        {
            return await ExecuteCompareBuildsAsync(service, args);
        }
        if (command == "screen" && args.Length >= 3)
        {
            return await ExecuteScreenAsync(service, args);
        }
        if (command == "launch-capture" && args.Length >= 5)
        {
            return await ExecuteLaunchCaptureAsync(service, args);
        }
        if (command == "diff-analysis" && args.Length >= 4)
        {
            return await ExecuteDiffAnalysisAsync(service, args);
        }

        throw new LabException("invalid_request",
            "Usage: dotnetlab compatibility | profiles | scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--unsafe] [--force] | init <workspace> [--mode safe|unsafe] | mode <workspace> [safe|unsafe] [--rationale <text>] | connect <workspace> | serve <workspace> | call <workspace> <tool> [--request <json>|--request-file <path>] [--wait] | disasm <workspace> <dll-or-build-id> <method-filter> [options] | hotspots <workspace> <pid-or-capture-id> [options] | allocations <workspace> <pid-or-capture-or-analysis-id> [options] | inlining <workspace> <pid-or-capture-or-analysis-id> [options] | capture <workspace> <pid> <profile> <seconds>");
    }

    internal static CodeSafetyMode ParseCodeSafetyMode(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new LabException("invalid_request", "Code safety mode cannot be empty. Expected 'safe' or 'unsafe'.");
        return value.Trim().ToLowerInvariant() switch
        {
            "safe" => CodeSafetyMode.Safe,
            "unsafe" => CodeSafetyMode.Unsafe,
            _ => throw new LabException("invalid_request", $"Invalid code safety mode '{value}'. Expected 'safe' or 'unsafe'.")
        };
    }

    internal static async Task<string?> ReadCallBodyAsync(string[] args)
    {
        var parsed = ParseCallOptions(args);
        if (parsed.InlineRequest is not null)
        {
            if (parsed.InlineRequest.Length > 1048576)
                throw new LabException("resource_limit", "CLI request exceeds 1 MiB.");
            return parsed.InlineRequest;
        }
        if (parsed.RequestFile is not null)
        {
            string fullPath = Path.GetFullPath(parsed.RequestFile);
            if (!File.Exists(fullPath))
                throw new LabException("invalid_path", $"Request file '{fullPath}' was not found.");
            var info = new FileInfo(fullPath);
            if (info.Length > 1048576)
                throw new LabException("resource_limit", "CLI request exceeds 1 MiB.");
            string fileText = await File.ReadAllTextAsync(fullPath, Encoding.UTF8);
            if (fileText.Length > 1048576)
                throw new LabException("resource_limit", "CLI request exceeds 1 MiB.");
            return fileText;
        }
        var input = new StringBuilder();
        char[] buffer = new char[4096];
        int read;
        while ((read = await Console.In.ReadAsync(buffer)) > 0)
        {
            input.Append(buffer, 0, read);
            if (input.Length > 1048576) throw new LabException("resource_limit", "CLI request exceeds 1 MiB.");
        }
        return input.ToString();
    }

    internal static string[] NormalizeCallArgsForForward(string[] args)
    {
        // Strip --request / --request-file before forwarding because their payload is already carried in StandardInput.
        var parsed = ParseCallOptions(args);
        return parsed.Wait ? [args[0], args[1], args[2], "--wait"] : [args[0], args[1], args[2]];
    }

    private static (string? InlineRequest, string? RequestFile, bool Wait) ParseCallOptions(string[] args)
    {
        string? inline = null;
        string? file = null;
        bool wait = false;
        for (int i = 3; i < args.Length; i++)
        {
            string flag = args[i];
            if (flag == "--wait")
            {
                wait = true;
            }
            else if (flag == "--request" && i + 1 < args.Length && inline is null && file is null)
            {
                inline = args[++i];
            }
            else if (flag == "--request-file" && i + 1 < args.Length && inline is null && file is null)
            {
                file = args[++i];
            }
            else
            {
                throw new LabException("invalid_request",
                    "Usage: dotnetlab call <workspace> <tool> [--request <json>|--request-file <path>] [--wait]");
            }
        }
        return (inline, file, wait);
    }

    private static async Task<Operation> WaitOperationAsync(LabService service, Operation operation)
    {
        while (!Lifecycle.Terminal((operation = service.Status(operation.Id)).State))
            await Task.Delay(100);
        return operation;
    }

    private static async Task<(int ExitCode, string Output)> ExecuteDisasmAsync(LabService service, string[] args)
    {
        string targetOrBuild = args[2];
        string methodFilter = args[3];
        string scenarioId = "scratch-bench";
        string variant = "candidate";
        string? methodSubstring = null;
        string? tierFilter = null;
        bool tierExplicit = false;
        int operations = 1000;
        int warmupBatches = 5;
        bool tieredPgo = true;
        bool requireTier1 = true;
        bool highestTierOnly = true;
        bool scorecardOnly = false;
        string? diffTarget = null;
        string[]? commandArgs = null;
        int maxDuration = 60;
        int maxAsmChars = 32768;

        for (int i = 4; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--scenario": scenarioId = Next(); break;
                case "--variant": variant = Next(); break;
                case "--method": methodSubstring = Next(); break;
                case "--tier": tierFilter = Next(); tierExplicit = true; break;
                case "--operations": operations = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--warmup": warmupBatches = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--no-pgo": tieredPgo = false; break;
                case "--allow-tier0": requireTier1 = false; break;
                case "--all-tiers": highestTierOnly = false; break;
                case "--scorecard": scorecardOnly = true; break;
                case "--diff": diffTarget = Next(); break;
                case "--args": commandArgs = Next().Split(' ', StringSplitOptions.RemoveEmptyEntries); break;
                case "--duration": maxDuration = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--max-asm-chars": maxAsmChars = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default:
                    throw new LabException("invalid_request", CommandHelp("disasm"));
            }
        }

        string? buildId = null;
        string? executablePath = null;
        string candidatePath = Path.GetFullPath(targetOrBuild);
        if (File.Exists(candidatePath))
            executablePath = candidatePath;
        else
            buildId = targetOrBuild;

        if (diffTarget is not null)
        {
            string? candBuildId = null, candExePath = null;
            string candPath = Path.GetFullPath(diffTarget);
            if (File.Exists(candPath)) candExePath = candPath;
            else candBuildId = diffTarget;

            var cmpOp = service.StartCompareJitDisasm(methodFilter, Wire.Id("cli-disasm-diff"),
                baselineBuildId: buildId, baselineExecutablePath: executablePath,
                baselineScenarioId: commandArgs is null ? scenarioId : null, baselineVariant: commandArgs is null ? "baseline" : null, baselineCommandArgs: commandArgs,
                candidateBuildId: candBuildId, candidateExecutablePath: candExePath,
                candidateScenarioId: commandArgs is null ? scenarioId : null, candidateVariant: commandArgs is null ? variant : null, candidateCommandArgs: commandArgs,
                operations: operations, warmupBatches: warmupBatches, tieredPgo: tieredPgo, requireTier1: requireTier1,
                maximumDurationSeconds: Math.Max(maxDuration, 120));
            cmpOp = await WaitOperationAsync(service, cmpOp);
            if (cmpOp.State != OperationState.Completed || cmpOp.ResultId is null)
            {
                var errPayload = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(cmpOp, Wire.Json),
                    cmpOp.ErrorCode ?? "disasm_diff_failed", $"JIT disassembly diff finished in state '{cmpOp.State}' ({cmpOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(cmpOp.ErrorCode ?? "invalid_request"));
                return (1, Wire.Serialize(errPayload) + Environment.NewLine);
            }
            var diffRecord = service.Catalog.Get<JitDisasmDiffResult>(cmpOp.ResultId);
            var diffOk = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(diffRecord, Wire.Json), null, null, null);
            return (0, Wire.Serialize(diffOk) + Environment.NewLine);
        }

        var op = service.StartJitDisasm(methodFilter, commandArgs is null ? scenarioId : null, commandArgs is null ? variant : null, Wire.Id("cli-disasm"),
            buildId: buildId, executablePath: executablePath, operations: operations, warmupBatches: warmupBatches,
            tieredPgo: tieredPgo, maximumDurationSeconds: maxDuration, requireTier1: requireTier1, commandArgs: commandArgs);
        op = await WaitOperationAsync(service, op);
        if (op.State != OperationState.Completed || op.ResultId is null)
        {
            var errPayload = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(op, Wire.Json),
                op.ErrorCode ?? "disasm_failed", $"JIT disassembly finished in state '{op.State}' ({op.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(op.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(errPayload) + Environment.NewLine);
        }

        string? effectiveTier = tierExplicit ? (string.IsNullOrEmpty(tierFilter) ? null : tierFilter) : (highestTierOnly ? "Tier1" : null);
        object disasmView = await service.QueryJitDisasmAsync(op.ResultId, methodSubstring, effectiveTier, includeAsm: !scorecardOnly, maxAsmChars: maxAsmChars, highestTierOnly: highestTierOnly);
        if (!tierExplicit && highestTierOnly)
        {
            var elem = JsonSerializer.SerializeToElement(disasmView, Wire.Json);
            if (elem.TryGetProperty("matched_methods", out var matched) && matched.GetInt32() == 0)
                disasmView = await service.QueryJitDisasmAsync(op.ResultId, methodSubstring, tierFilter: null, includeAsm: !scorecardOnly, maxAsmChars: maxAsmChars, highestTierOnly: highestTierOnly);
        }
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(disasmView, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteHotspotsAsync(LabService service, string[] args)
    {
        string targetOrCapture = args[2];
        string profile = "cpu-diagnostic";
        int seconds = 5;
        string ranking = "both";
        int top = 20;
        bool excludeIdle = false;
        bool excludeFramework = false;
        var excludePatterns = new List<string>();

        for (int i = 3; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--profile": profile = Next(); break;
                case "--seconds": seconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--ranking": ranking = Next().ToLowerInvariant(); break;
                case "--top": top = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--exclude-idle": excludeIdle = true; break;
                case "--exclude-framework": excludeFramework = true; break;
                case "--exclude": excludePatterns.Add(Next()); break;
                default:
                    throw new LabException("invalid_request",
                        "Usage: dotnetlab hotspots <workspace> <pid-or-capture-id> [--profile <name>] [--seconds <n>] [--ranking self|inclusive|both] [--top <n>] [--exclude-idle] [--exclude-framework] [--exclude <pattern>]");
            }
        }
        if (ranking is not ("self" or "inclusive" or "both"))
            throw new LabException("invalid_request", "Option '--ranking' must be 'self', 'inclusive', or 'both'.");
        if (top is < 1 or > 1000)
            throw new LabException("resource_limit", "Option '--top' must be 1..1000.");

        string captureId;
        if (int.TryParse(targetOrCapture, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
        {
            var target = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, profile, seconds, Wire.Id("cli-hotspots-cap")));
            if (capOp.State != OperationState.Completed || capOp.ResultId is null)
            {
                var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(capOp, Wire.Json),
                    capOp.ErrorCode ?? "capture_failed", $"Capture finished in state '{capOp.State}' ({capOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(capOp.ErrorCode ?? "invalid_request"));
                return (1, Wire.Serialize(err) + Environment.NewLine);
            }
            captureId = capOp.ResultId;
        }
        else
        {
            captureId = targetOrCapture;
        }

        var stackOp = await WaitOperationAsync(service, service.StartStackAnalysis(captureId, Wire.Id("cli-hotspots-stk")));
        if (stackOp.State != OperationState.Completed || stackOp.ResultId is null)
        {
            var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(stackOp, Wire.Json),
                stackOp.ErrorCode ?? "analysis_failed", $"Stack analysis finished in state '{stackOp.State}' ({stackOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(stackOp.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(err) + Environment.NewLine);
        }

        var tools = new LabTools(service);
        IReadOnlyList<string>? patterns = excludePatterns.Count > 0 ? excludePatterns : null;
        object? selfRows = ranking is "self" or "both" ? (await tools.Query(new QueryHotspots(stackOp.ResultId, Limit: top, Ranking: "self", ExcludeIdle: excludeIdle, ExcludeFramework: excludeFramework, ExcludePatterns: patterns))).Data : null;
        object? inclusiveRows = ranking is "inclusive" or "both" ? (await tools.Query(new QueryHotspots(stackOp.ResultId, Limit: top, Ranking: "inclusive", ExcludeIdle: excludeIdle, ExcludeFramework: excludeFramework, ExcludePatterns: patterns))).Data : null;
        var payload = new
        {
            capture_id = captureId,
            stack_analysis_id = stackOp.ResultId,
            self = selfRows,
            inclusive = inclusiveRows
        };
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(payload, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteInliningAsync(LabService service, string[] args)
    {
        string targetOrId = args[2];
        int seconds = 5;
        string? filter = null;
        bool failuresOnly = true;
        int top = 50;

        for (int i = 3; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--seconds": seconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--filter": filter = Next(); break;
                case "--all": failuresOnly = false; break;
                case "--top": top = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default:
                    throw new LabException("invalid_request",
                        "Usage: dotnetlab inlining <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--all] [--top <n>]");
            }
        }
        if (top is < 1 or > 1000)
            throw new LabException("resource_limit", "Option '--top' must be 1..1000.");

        string? captureId = null;
        string analysisId;
        if (int.TryParse(targetOrId, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
        {
            var target = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, "jit-and-contention-diagnostic", seconds, Wire.Id("cli-inline-cap")));
            if (capOp.State != OperationState.Completed || capOp.ResultId is null)
            {
                var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(capOp, Wire.Json),
                    capOp.ErrorCode ?? "capture_failed", $"Capture finished in state '{capOp.State}' ({capOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(capOp.ErrorCode ?? "invalid_request"));
                return (1, Wire.Serialize(err) + Environment.NewLine);
            }
            captureId = capOp.ResultId;
            var traceOp = await WaitOperationAsync(service, service.StartTraceAnalysis(captureId, Wire.Id("cli-inline-trc")));
            if (traceOp.State != OperationState.Completed || traceOp.ResultId is null)
            {
                var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(traceOp, Wire.Json),
                    traceOp.ErrorCode ?? "analysis_failed", $"Trace analysis finished in state '{traceOp.State}' ({traceOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(traceOp.ErrorCode ?? "invalid_request"));
                return (1, Wire.Serialize(err) + Environment.NewLine);
            }
            analysisId = traceOp.ResultId;
        }
        else
        {
            var record = service.Catalog.Get(targetOrId);
            if (record.Kind == "capture")
            {
                captureId = targetOrId;
                var traceOp = await WaitOperationAsync(service, service.StartTraceAnalysis(captureId, Wire.Id("cli-inline-trc")));
                if (traceOp.State != OperationState.Completed || traceOp.ResultId is null)
                {
                    var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(traceOp, Wire.Json),
                        traceOp.ErrorCode ?? "analysis_failed", $"Trace analysis finished in state '{traceOp.State}' ({traceOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(traceOp.ErrorCode ?? "invalid_request"));
                    return (1, Wire.Serialize(err) + Environment.NewLine);
                }
                analysisId = traceOp.ResultId;
            }
            else
            {
                analysisId = targetOrId;
            }
        }

        var tools = new LabTools(service);
        var inlining = (await tools.Query(new QueryJitInlining(analysisId, Filter: filter, FailuresOnly: failuresOnly, Limit: top))).Data;
        var contentions = (await tools.Query(new QueryContentions(analysisId, Limit: top))).Data;
        var payload = new
        {
            capture_id = captureId,
            analysis_id = analysisId,
            jit_inlining = inlining,
            contentions
        };
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(payload, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteAllocationsAsync(LabService service, string[] args)
    {
        string targetOrId = args[2];
        int seconds = 5;
        string? filter = null;
        int top = 30;
        bool includeStacks = true;

        for (int i = 3; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--seconds": seconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--filter": filter = Next(); break;
                case "--top": top = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--no-stacks": includeStacks = false; break;
                default:
                    throw new LabException("invalid_request",
                        "Usage: dotnetlab allocations <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--top <n>] [--no-stacks]");
            }
        }
        if (top is < 1 or > 1000)
            throw new LabException("resource_limit", "Option '--top' must be 1..1000.");

        string? captureId = null;
        string? analysisId = null;
        string? stackResultId = null;

        if (int.TryParse(targetOrId, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
        {
            var target = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, "allocation-diagnostic", seconds, Wire.Id("cli-alloc-cap")));
            if (capOp.State != OperationState.Completed || capOp.ResultId is null)
            {
                var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(capOp, Wire.Json),
                    capOp.ErrorCode ?? "capture_failed", $"Capture finished in state '{capOp.State}' ({capOp.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(capOp.ErrorCode ?? "invalid_request"));
                return (1, Wire.Serialize(err) + Environment.NewLine);
            }
            captureId = capOp.ResultId;
        }
        else
        {
            var record = service.Catalog.Get(targetOrId);
            if (record.Kind == "capture") captureId = targetOrId;
            else if (record.Kind == "stack_analysis") stackResultId = targetOrId;
            else analysisId = targetOrId;
        }

        if (captureId is not null)
        {
            var traceOp = await WaitOperationAsync(service, service.StartTraceAnalysis(captureId, Wire.Id("cli-alloc-trc")));
            if (traceOp.State == OperationState.Completed && traceOp.ResultId is not null)
                analysisId = traceOp.ResultId;
            if (includeStacks)
            {
                var stackOp = await WaitOperationAsync(service, service.StartStackAnalysis(captureId, Wire.Id("cli-alloc-stk")));
                if (stackOp.State == OperationState.Completed && stackOp.ResultId is not null)
                    stackResultId = stackOp.ResultId;
            }
        }

        var tools = new LabTools(service);
        object? typesView = analysisId is not null ? (await tools.Query(new QueryAllocations(analysisId, Filter: filter, Limit: top))).Data : null;
        object? stacksView = stackResultId is not null ? (await tools.Query(new QueryAllocationStacks(stackResultId, TypeFilter: filter, Limit: Math.Min(top, 50)))).Data : null;
        var payload = new
        {
            capture_id = captureId,
            analysis_id = analysisId,
            stack_analysis_id = stackResultId,
            allocations = typesView,
            allocation_stacks = stacksView
        };
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(payload, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static BuildTargetSpec ParseBuildSpecArg(string value, string[]? cliArgs, string? format)
    {
        string full = Path.GetFullPath(value);
        if (Directory.Exists(full))
            return new BuildTargetSpec(Directory: full, CommandArgs: cliArgs, OutputFormat: format);
        if (File.Exists(full))
            return new BuildTargetSpec(ExecutablePath: full, CommandArgs: cliArgs, OutputFormat: format);
        return new BuildTargetSpec(BuildId: value, CommandArgs: cliArgs, OutputFormat: format);
    }

    internal static (CpuAffinityMode Mode, string? Mask) ParseCliAffinity(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new LabException("invalid_request", "Option '--affinity' cannot be empty. Expected none, physical, ccd, single-core, or a hex/decimal CPU mask (e.g. 0x5555).");
        string trimmed = value.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "none" => (CpuAffinityMode.None, null),
            "physical" or "physical-cores" or "physical_cores" => (CpuAffinityMode.PhysicalCores, null),
            "ccd" or "single-ccd" or "single_ccd" or "single-ccd-physical" or "single_ccd_physical" => (CpuAffinityMode.SingleCcdPhysical, null),
            "single" or "single-core" or "single_core" => (CpuAffinityMode.SingleCore, null),
            _ when QuietGatePolicy.TryParseAffinityMask(trimmed, out ulong mask) && mask != 0 => (CpuAffinityMode.ExplicitMask, trimmed),
            _ => throw new LabException("invalid_request", $"Invalid '--affinity' value '{value}'. Expected none, physical, ccd, single-core, or a non-zero hex/decimal CPU mask.")
        };
    }

    internal static QuietGatePolicy? BuildCliQuietGate(bool quietGateEnabled, double? quietCpuPercent, (CpuAffinityMode Mode, string? Mask)? affinity, BenchmarkLoadMode expectedLoad, int defaultWaitSeconds)
    {
        if (!quietGateEnabled)
        {
            return affinity is { } a
                ? new QuietGatePolicy(Enabled: false, AffinityMode: a.Mode, AffinityMask: a.Mask)
                : new QuietGatePolicy(Enabled: false);
        }
        if (expectedLoad == BenchmarkLoadMode.UnderLoad)
        {
            return affinity is { } a
                ? new QuietGatePolicy(Enabled: false, AffinityMode: a.Mode, AffinityMask: a.Mask)
                : null;
        }
        if (quietCpuPercent is null && affinity is null)
            return null;

        double maxCpu = quietCpuPercent ?? 15.0;
        double maxBlockCpu = quietCpuPercent.HasValue ? Math.Min(100.0, Math.Max(maxCpu, maxCpu + 5.0)) : 20.0;
        var mode = affinity?.Mode ?? CpuAffinityMode.SingleCcdPhysical;
        string? mask = affinity?.Mask;
        var policy = new QuietGatePolicy(
            Enabled: true,
            MaxExternalCpuPercent: maxCpu,
            MaxBlockExternalCpuPercent: maxBlockCpu,
            MaxWaitSeconds: defaultWaitSeconds,
            MaxRetriesPerBlock: 2,
            AffinityMode: mode,
            AffinityMask: mask);
        policy.Validate();
        return policy;
    }

    private static async Task<(int ExitCode, string Output)> ExecuteCompareBuildsAsync(LabService service, string[] args)
    {
        string baselineArg = args[2];
        string candidateArg = args[3];
        string? referenceArg = null;
        var mode = BuildComparisonMode.Screen;
        string? filter = null;
        int? blocks = null;
        int? operations = null;
        string[]? cliArgs = null;
        string? format = null;
        bool quietGate = true;
        double? quietCpu = null;
        (CpuAffinityMode Mode, string? Mask)? affinity = null;
        var expectedLoad = BenchmarkLoadMode.Quiet;
        int duration = 300;

        for (int i = 4; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--reference": referenceArg = Next(); break;
                case "--mode": mode = Next().Equals("confirmatory", StringComparison.OrdinalIgnoreCase) ? BuildComparisonMode.Confirmatory : BuildComparisonMode.Screen; break;
                case "--filter": filter = Next(); break;
                case "--blocks": blocks = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--operations": operations = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--args": cliArgs = Next().Split(' ', StringSplitOptions.RemoveEmptyEntries); break;
                case "--format": format = Next(); break;
                case "--quiet-cpu": quietCpu = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--affinity": affinity = ParseCliAffinity(Next()); break;
                case "--under-load": expectedLoad = BenchmarkLoadMode.UnderLoad; break;
                case "--no-quiet-gate": quietGate = false; break;
                case "--duration": duration = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default: throw new LabException("invalid_request", CommandHelp("compare-builds"));
            }
        }

        var gatePolicy = BuildCliQuietGate(quietGate, quietCpu, affinity, expectedLoad, defaultWaitSeconds: 10);
        var op = service.StartCompareBuilds(
            ParseBuildSpecArg(baselineArg, cliArgs, format),
            ParseBuildSpecArg(candidateArg, cliArgs, format),
            Wire.Id("cli-cmp"),
            reference: referenceArg is null ? null : ParseBuildSpecArg(referenceArg, cliArgs, format),
            mode: mode, scenarioFilter: filter, blocks: blocks, operationsPerRun: operations,
            maximumDurationSeconds: duration, expectedLoad: expectedLoad,
            quietGate: gatePolicy);
        op = await WaitOperationAsync(service, op);
        if (op.State != OperationState.Completed || op.ResultId is null)
        {
            var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(op, Wire.Json),
                op.ErrorCode ?? "compare_builds_failed", op.ErrorDetail ?? $"compare-builds finished in state '{op.State}'.", RecoveryHints.ForCode(op.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(err) + Environment.NewLine);
        }
        var view = service.QueryBuildComparison(op.ResultId);
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(view, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteScreenAsync(LabService service, string[] args)
    {
        int? pid = null;
        string? targetId = null;
        string? scenarioId = null;
        string baseVar = "baseline";
        string candVar = "candidate";
        int blocks = 5;
        int? ops = null;
        bool quietGate = true;
        double? quietCpu = null;
        (CpuAffinityMode Mode, string? Mask)? affinity = null;
        var expectedLoad = BenchmarkLoadMode.Quiet;
        for (int i = 2; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--pid": pid = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--target": targetId = Next(); break;
                case "--scenario": scenarioId = Next(); break;
                case "--baseline-variant": baseVar = Next(); break;
                case "--candidate-variant": candVar = Next(); break;
                case "--blocks": blocks = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--operations": ops = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--quiet-cpu": quietCpu = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--affinity": affinity = ParseCliAffinity(Next()); break;
                case "--under-load": expectedLoad = BenchmarkLoadMode.UnderLoad; break;
                case "--no-quiet-gate": quietGate = false; break;
                default: throw new LabException("invalid_request", CommandHelp("screen"));
            }
        }
        var gatePolicy = BuildCliQuietGate(quietGate, quietCpu, affinity, expectedLoad, defaultWaitSeconds: 8);
        var op = await service.StartScreenAsync(Wire.Id("cli-screen"), targetId: targetId, processId: pid,
            scenarioId: scenarioId, baselineVariant: baseVar, candidateVariant: candVar,
            blocks: blocks, operationsPerRun: ops, expectedLoad: expectedLoad,
            quietGate: gatePolicy);
        op = await WaitOperationAsync(service, op);
        if (op.State != OperationState.Completed || op.ResultId is null)
        {
            var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(op, Wire.Json),
                op.ErrorCode ?? "screen_failed", op.ErrorDetail ?? $"screen finished in state '{op.State}'.", RecoveryHints.ForCode(op.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(err) + Environment.NewLine);
        }
        var record = service.Catalog.Get<ScreenResult>(op.ResultId);
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(record, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteLaunchCaptureAsync(LabService service, string[] args)
    {
        string exePath = Path.GetFullPath(args[2]);
        string profile = args[3];
        int seconds = int.Parse(args[4], CultureInfo.InvariantCulture);
        string[]? cliArgs = null;
        var mode = CaptureTriggerMode.Immediate;
        int delayMs = 0;
        string? stdoutRegex = null;
        string? eventProvider = null;
        string? eventName = null;
        double? gcSpikeMs = null;
        int postTriggerSec = seconds;

        for (int i = 5; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--args": cliArgs = Next().Split(' ', StringSplitOptions.RemoveEmptyEntries); break;
                case "--delay-ms": mode = CaptureTriggerMode.Delay; delayMs = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--stdout-regex": mode = CaptureTriggerMode.StdoutRegex; stdoutRegex = Next(); break;
                case "--event-provider": mode = CaptureTriggerMode.EventSourceMarker; eventProvider = Next(); break;
                case "--event-name": eventName = Next(); break;
                case "--gc-spike-ms": mode = CaptureTriggerMode.Spike; gcSpikeMs = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--post-trigger-seconds": postTriggerSec = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default: throw new LabException("invalid_request", CommandHelp("launch-capture"));
            }
        }
        var trigger = new CaptureTriggerPolicy(mode, delayMs, stdoutRegex, eventProvider, eventName, gcSpikeMs, null, postTriggerSec);
        var op = service.StartLaunchCapture(exePath, profile, seconds, Wire.Id("cli-lcap"), commandArgs: cliArgs, trigger: trigger);
        op = await WaitOperationAsync(service, op);
        if (op.State != OperationState.Completed || op.ResultId is null)
        {
            var err = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(op, Wire.Json),
                op.ErrorCode ?? "launch_capture_failed", op.ErrorDetail ?? $"launch-capture finished in state '{op.State}'.", RecoveryHints.ForCode(op.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(err) + Environment.NewLine);
        }
        var record = service.Catalog.Get<LaunchCaptureResult>(op.ResultId);
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(record, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    private static async Task<(int ExitCode, string Output)> ExecuteDiffAnalysisAsync(LabService service, string[] args)
    {
        string baseId = args[2];
        string candId = args[3];
        bool normalize = true;
        bool excludeIdle = true;
        bool excludeFramework = false;
        int? threadId = null;
        string? threadName = null;
        int top = 25;

        for (int i = 4; i < args.Length; i++)
        {
            string flag = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new LabException("invalid_request", $"Option '{flag}' requires a value.");
            switch (flag)
            {
                case "--no-normalize": normalize = false; break;
                case "--include-idle": excludeIdle = false; break;
                case "--exclude-framework": excludeFramework = true; break;
                case "--thread-id": threadId = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--thread-name": threadName = Next(); break;
                case "--top": top = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default: throw new LabException("invalid_request", CommandHelp("diff-analysis"));
            }
        }
        var diff = await service.CompareAnalysesAsync(baseId, candId, null, normalize, excludeIdle, excludeFramework, threadId, threadName, top);
        var ok = new LabResponse(Wire.Version, "ok", JsonSerializer.SerializeToElement(diff, Wire.Json), null, null, null);
        return (0, Wire.Serialize(ok) + Environment.NewLine);
    }

    public static async Task<CliForwardReply> ExecuteCapturedAsync(LabService service, string[] args, string? stdIn)
    {
        try
        {
            var (exit, output) = await ExecuteAsync(service, args, stdIn);
            return new CliForwardReply(Wire.Version, exit, output, "");
        }
        catch (LabException e)
        {
            string err = Wire.Serialize(new { schema_version = Wire.Version, status = "error", code = e.Code, message = e.Message, recovery = e.Recovery }) + Environment.NewLine;
            return new CliForwardReply(Wire.Version, 1, "", err);
        }
        catch (Exception e) when (e is FormatException or OverflowException or IOException or ArgumentException)
        {
            string err = Wire.Serialize(new { schema_version = Wire.Version, status = "error", code = "invalid_request", message = e.Message }) + Environment.NewLine;
            return new CliForwardReply(Wire.Version, 1, "", err);
        }
    }
}

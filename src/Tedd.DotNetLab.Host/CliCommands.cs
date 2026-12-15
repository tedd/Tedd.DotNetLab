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
          compatibility                     Check runtime and profiler compatibility
          profiles                          List available EventPipe capture profiles
          schema <name>                     Print wire JSON schema
          scaffold <output-dir> [options]   Create a scratch benchmark harness project
          init <workspace>                  Initialize a DotNetLab workspace
          serve <workspace> [options]       Run MCP stdio server
          connect <workspace> [options]     Connect to shared controller MCP stdio
          call <workspace> <tool> [options] Invoke an MCP tool via CLI
          disasm <workspace> <dll-or-build-id> <method-filter> [options]
          hotspots <workspace> <pid-or-capture-id> [options]
          allocations <workspace> <pid-or-capture-or-analysis-id> [options]
          inlining <workspace> <pid-or-capture-or-analysis-id> [options]
          capture <workspace> <pid> <profile> <seconds>
          grant / grant-scratch / renew-grant / grant-build / grant-profiler-attach / ...

        Run 'dotnetlab <command> --help' for command-specific options.
        """;

    private static string CommandHelp(string command) => command switch
    {
        "disasm" =>
            "Usage: dotnetlab disasm <workspace> <dll-or-build-id> <method-filter> [--scenario <id>] [--variant <name>] [--method <substr>] [--tier <tier>] [--operations <n>] [--warmup <n>] [--no-pgo] [--duration <sec>] [--max-asm-chars <n>]",
        "hotspots" =>
            "Usage: dotnetlab hotspots <workspace> <pid-or-capture-id> [--profile <name>] [--seconds <n>] [--ranking self|inclusive|both] [--top <n>] [--exclude-idle] [--exclude-framework] [--exclude <pattern>]",
        "allocations" =>
            "Usage: dotnetlab allocations <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--top <n>] [--no-stacks]",
        "inlining" =>
            "Usage: dotnetlab inlining <workspace> <pid-or-capture-or-analysis-id> [--seconds <n>] [--filter <substr>] [--all] [--top <n>]",
        "call" =>
            "Usage: dotnetlab call <workspace> <tool> [--request <json>|--request-file <path>] [--wait]",
        "scaffold" =>
            "Usage: dotnetlab scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--force]",
        "grant-scratch" =>
            "Usage: dotnetlab grant-scratch <workspace> <scratch-dir> [observe|execute_registered_scenario] <seconds> <maximum-operations>",
        "renew-grant" =>
            "Usage: dotnetlab renew-grant <workspace> <grant-id> <seconds> [additional-operations]",
        "capture" =>
            "Usage: dotnetlab capture <workspace> <pid> <profile> <seconds>",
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

        if (command == "init" && args.Length == 2)
        {
            stdout.AppendLine(Wire.Serialize(new { schema_version = Wire.Version, workspace = service.Catalog.Root }));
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
        if (command == "grant" && args.Length == 6)
        {
            int pid = int.Parse(args[2], CultureInfo.InvariantCulture);
            var identity = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var permission = args[3] switch
            {
                "observe" => Permission.Observe,
                "execute_registered_scenario" => Permission.ExecuteRegisteredScenario,
                "inspect_live_code" => Permission.InspectLiveCode,
                _ => throw new LabException("invalid_request", "Unsupported permission class.")
            };
            if (permission == Permission.InspectLiveCode) await service.ProfilerAsync(identity.Id, CancellationToken.None);
            var grant = service.IssueGrant(identity.Id, permission, int.Parse(args[4], CultureInfo.InvariantCulture), int.Parse(args[5], CultureInfo.InvariantCulture));
            stdout.AppendLine(Wire.Serialize(grant));
            return (0, stdout.ToString());
        }
        if (command == "grant-scratch" && args.Length is 5 or 6)
        {
            string scratchDir = args[2];
            if (args.Length == 5)
            {
                int seconds = int.Parse(args[3], CultureInfo.InvariantCulture);
                int maxOps = int.Parse(args[4], CultureInfo.InvariantCulture);
                stdout.AppendLine(Wire.Serialize(service.IssueScratchGrantPair(scratchDir, seconds, maxOps)));
                return (0, stdout.ToString());
            }
            var permission = args[3] switch
            {
                "observe" => Permission.Observe,
                "execute_registered_scenario" => Permission.ExecuteRegisteredScenario,
                _ => throw new LabException("invalid_request", "Scratch grant permission must be observe or execute_registered_scenario.")
            };
            stdout.AppendLine(Wire.Serialize(service.IssueScratchGrant(scratchDir, permission,
                int.Parse(args[4], CultureInfo.InvariantCulture), int.Parse(args[5], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "grant-build" && args.Length == 5)
        {
            stdout.AppendLine(Wire.Serialize(service.IssueBuildGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "renew-grant" && args.Length is 4 or 5)
        {
            int? additionalOps = args.Length == 5 ? int.Parse(args[4], CultureInfo.InvariantCulture) : null;
            stdout.AppendLine(Wire.Serialize(service.RenewGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), additionalOps)));
            return (0, stdout.ToString());
        }
        if (command == "import" && args.Length == 4)
        {
            stdout.AppendLine(Wire.Serialize(await service.ImportAsync(args[2], args[3])));
            return (0, stdout.ToString());
        }
        if (command == "grant-cil" && args.Length == 5)
        {
            var candidate = service.Catalog.Get<CilCandidateRecord>(args[2]);
            service.Discover();
            await service.ProfilerAsync(candidate.SourceTarget.Id, CancellationToken.None);
            stdout.AppendLine(Wire.Serialize(service.IssueMutationGrant(candidate.SourceTarget.Id, candidate.Id,
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "grant-profiler-attach" && args.Length == 5)
        {
            stdout.AppendLine(Wire.Serialize(service.IssueProfilerAttachmentGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "grant-confirmation" && args.Length == 5)
        {
            stdout.AppendLine(Wire.Serialize(service.IssueConfirmationGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "grant-export" && args.Length is 5 or 6)
        {
            if (args.Length == 6 && args[5] != "--include-raw-traces")
                throw new LabException("invalid_request", "Unknown export consent option.");
            stdout.AppendLine(Wire.Serialize(service.IssueExportGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture), args.Length == 6)));
            return (0, stdout.ToString());
        }
        if (command == "grant-deletion" && args.Length == 5)
        {
            stdout.AppendLine(Wire.Serialize(service.IssueDeletionGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "grant-release" && args.Length == 5)
        {
            stdout.AppendLine(Wire.Serialize(service.IssueReferenceReleaseGrant(args[2],
                int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture))));
            return (0, stdout.ToString());
        }
        if (command == "capture" && args.Length == 5)
        {
            int pid = int.Parse(args[2], CultureInfo.InvariantCulture), seconds = int.Parse(args[4], CultureInfo.InvariantCulture);
            var target = service.Discover().SingleOrDefault(t => t.Identity.ProcessId == pid)?.Identity
                ?? throw new LabException("target_gone", "Diagnostic target is not accessible.");
            var grant = service.IssueGrant(target.Id, Permission.Observe, Math.Min(3600, seconds + 60), 1);
            var operation = service.StartCapture(target.Id, target.Epoch, args[3], seconds, grant.Id, Wire.Id("cli"));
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

        throw new LabException("invalid_request",
            "Usage: dotnetlab compatibility | profiles | scaffold <output-dir> [--scenario <id>] [--force] | init <workspace> | connect <workspace> | serve <workspace> | call <workspace> <tool> [--request <json>|--request-file <path>] [--wait] | disasm <workspace> <dll-or-build-id> <method-filter> [options] | hotspots <workspace> <pid-or-capture-id> [options] | allocations <workspace> <pid-or-capture-or-analysis-id> [options] | inlining <workspace> <pid-or-capture-or-analysis-id> [options] | grant <workspace> <pid> <permission> <seconds> <maximum-operations> | grant-scratch <workspace> <scratch-dir> [permission] <seconds> <maximum-operations> | grant-build <workspace> <build-id> <seconds> <maximum-operations> | grant-profiler-attach <workspace> <plan-id> <seconds> 1 | capture <workspace> <pid> <profile> <seconds>");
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
                case "--duration": maxDuration = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--max-asm-chars": maxAsmChars = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                default:
                    throw new LabException("invalid_request",
                        "Usage: dotnetlab disasm <workspace> <dll-or-build-id> <method-filter> [--scenario <id>] [--variant <name>] [--method <substr>] [--tier <tier>] [--operations <n>] [--warmup <n>] [--no-pgo] [--max-asm-chars <n>]");
            }
        }

        string? buildId = null;
        string? executablePath = null;
        Grant grant;
        int grantSeconds = Math.Clamp(maxDuration + 60, 60, 3600);
        string candidatePath = Path.IsPathFullyQualified(targetOrBuild) ? Path.GetFullPath(targetOrBuild) : Path.GetFullPath(targetOrBuild);
        if (File.Exists(candidatePath))
        {
            executablePath = candidatePath;
            string scratchDir = Path.GetDirectoryName(candidatePath)
                ?? throw new LabException("invalid_path", "Executable path must reside inside a local directory.");
            grant = service.IssueScratchGrant(scratchDir, Permission.ExecuteRegisteredScenario, grantSeconds, 1);
        }
        else
        {
            buildId = targetOrBuild;
            grant = service.IssueBuildGrant(buildId, grantSeconds, 1);
        }

        var op = service.StartJitDisasm(methodFilter, scenarioId, variant, grant.Id, Wire.Id("cli-disasm"),
            buildId: buildId, executablePath: executablePath, operations: operations, warmupBatches: warmupBatches,
            tieredPgo: tieredPgo, maximumDurationSeconds: maxDuration);
        op = await WaitOperationAsync(service, op);
        if (op.State != OperationState.Completed || op.ResultId is null)
        {
            var errPayload = new LabResponse(Wire.Version, "error", JsonSerializer.SerializeToElement(op, Wire.Json),
                op.ErrorCode ?? "disasm_failed", $"JIT disassembly finished in state '{op.State}' ({op.ErrorCode ?? "no_code"}).", RecoveryHints.ForCode(op.ErrorCode ?? "invalid_request"));
            return (1, Wire.Serialize(errPayload) + Environment.NewLine);
        }

        string? effectiveTier = tierExplicit ? (string.IsNullOrEmpty(tierFilter) ? null : tierFilter) : "Tier1";
        object disasmView = await service.QueryJitDisasmAsync(op.ResultId, methodSubstring, effectiveTier, includeAsm: true, maxAsmChars: maxAsmChars);
        if (!tierExplicit)
        {
            var elem = JsonSerializer.SerializeToElement(disasmView, Wire.Json);
            if (elem.TryGetProperty("matched_methods", out var matched) && matched.GetInt32() == 0)
                disasmView = await service.QueryJitDisasmAsync(op.ResultId, methodSubstring, tierFilter: null, includeAsm: true, maxAsmChars: maxAsmChars);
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
            var grant = service.IssueGrant(target.Id, Permission.Observe, Math.Clamp(seconds + 60, 60, 3600), 1);
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, profile, seconds, grant.Id, Wire.Id("cli-hotspots-cap")));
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
            var grant = service.IssueGrant(target.Id, Permission.Observe, Math.Clamp(seconds + 60, 60, 3600), 1);
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, "jit-and-contention-diagnostic", seconds, grant.Id, Wire.Id("cli-inline-cap")));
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
            var grant = service.IssueGrant(target.Id, Permission.Observe, Math.Clamp(seconds + 60, 60, 3600), 1);
            var capOp = await WaitOperationAsync(service, service.StartCapture(target.Id, target.Epoch, "allocation-diagnostic", seconds, grant.Id, Wire.Id("cli-alloc-cap")));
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

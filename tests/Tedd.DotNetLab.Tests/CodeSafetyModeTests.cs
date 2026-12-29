using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Host;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class CodeSafetyModeTests
{
    private static string HostDllPath =>
        Path.Combine(TestWorkspace.TaskRoot, "bin", "Tedd.DotNetLab.Host", "Release", "net10.0", "Tedd.DotNetLab.Host.dll");

    private static async Task<McpClient> ConnectMcpAsync(string workspace, CancellationToken cancellation, bool shared = false)
    {
        var args = new List<string> { "exec", "--fx-version", RuntimeSupport.Current, HostDllPath, shared ? "connect" : "serve", workspace };
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Tedd.DotNetLab safety test",
            Command = RuntimeSupport.StartInfo(RuntimeSupport.Current).FileName,
            Arguments = args,
            ShutdownTimeout = TimeSpan.FromSeconds(10)
        });
        return await McpClient.CreateAsync(transport, cancellationToken: cancellation);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string workingDirectory, params string[] cliArgs)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        start.ArgumentList.Add(HostDllPath);
        foreach (string arg in cliArgs) start.ArgumentList.Add(arg);
        using var process = Process.Start(TestWorkspace.PinRuntime(start))!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, await stdout, await stderr);
    }

    [Fact, Case("UT-SAFETY-001", "FR-060,FR-072", "M1", "Unit")]
    public async Task WorkspaceDefaultsToSafeMode_EnforcesApprovalOnUnsafe_AndPersistsAcrossRestarts()
    {
        using var workspace = new TestWorkspace();
        string policyId;
        await using (var service = new LabService(workspace.Root))
        {
            policyId = service.Workspace.Policy.Id;
            var tools = new LabTools(service);

            var wsResp = await tools.Discover(new DiscoverWorkspace());
            Assert.Equal("ok", wsResp.Status);
            var safety = wsResp.Data!.Value.GetProperty("code_safety").Deserialize<CodeSafetyPolicy>(Wire.Json)!;
            Assert.Equal(CodeSafetyMode.Safe, safety.Mode);
            Assert.False(safety.AllowUnsafeBlocks);
            Assert.True(safety.ConsultUserOnUnsafeOpportunity);
            Assert.Equal(0, safety.Revision);
            Assert.Contains("AllowUnsafeBlocks", safety.Guidance);

            // Reject switching to unsafe without user_approved=true.
            var unapproved = await tools.Experiment(new SetCodeSafetyMode(CodeSafetyMode.Unsafe, UserApproved: false, Rationale: "Want SkipLocalsInit"));
            Assert.Equal("error", unapproved.Status);
            Assert.Equal("invalid_request", unapproved.Code);
            Assert.Contains("user_approved=true", unapproved.Message);

            // Reject switching to unsafe without non-empty rationale.
            var noRationale = await tools.Experiment(new SetCodeSafetyMode(CodeSafetyMode.Unsafe, UserApproved: true, Rationale: "   "));
            Assert.Equal("error", noRationale.Status);
            Assert.Equal("invalid_request", noRationale.Code);
            Assert.Contains("rationale", noRationale.Message);

            // Still safe after rejected attempts.
            Assert.Equal(CodeSafetyMode.Safe, service.GetCodeSafetyPolicy().Mode);

            // Approve switching to unsafe with rationale.
            var enabled = await tools.Experiment(new SetCodeSafetyMode(CodeSafetyMode.Unsafe, UserApproved: true, Rationale: "User approved [SkipLocalsInit] for parser stackalloc."));
            Assert.Equal("ok", enabled.Status);
            var enabledPolicy = enabled.Data!.Value.Deserialize<CodeSafetyPolicy>(Wire.Json)!;
            Assert.Equal(CodeSafetyMode.Unsafe, enabledPolicy.Mode);
            Assert.True(enabledPolicy.AllowUnsafeBlocks);
            Assert.False(enabledPolicy.ConsultUserOnUnsafeOpportunity);
            Assert.Equal(1, enabledPolicy.Revision);
            Assert.Equal("User approved [SkipLocalsInit] for parser stackalloc.", enabledPolicy.Rationale);
            Assert.NotNull(enabledPolicy.UpdatedAt);

            // Stale expected_revision is rejected.
            var stale = await tools.Experiment(new SetCodeSafetyMode(CodeSafetyMode.Safe, ExpectedRevision: "0"));
            Assert.Equal("error", stale.Status);
            Assert.Equal("revision_conflict", stale.Code);
        }

        // Reopen workspace: unsafe mode persists and resource policy revision remains intact.
        await using (var reopened = new LabService(workspace.Root))
        {
            Assert.Equal(policyId, reopened.Workspace.Policy.Id);
            var persisted = reopened.GetCodeSafetyPolicy();
            Assert.Equal(CodeSafetyMode.Unsafe, persisted.Mode);
            Assert.True(persisted.AllowUnsafeBlocks);
            Assert.Equal(1, persisted.Revision);
            Assert.Equal("User approved [SkipLocalsInit] for parser stackalloc.", persisted.Rationale);

            // Switching back to safe does not require user_approved or rationale.
            var tools = new LabTools(reopened);
            var backToSafe = await tools.Experiment(new SetCodeSafetyMode(CodeSafetyMode.Safe, ExpectedRevision: "1"));
            Assert.Equal("ok", backToSafe.Status);
            var safeAgain = backToSafe.Data!.Value.Deserialize<CodeSafetyPolicy>(Wire.Json)!;
            Assert.Equal(CodeSafetyMode.Safe, safeAgain.Mode);
            Assert.False(safeAgain.AllowUnsafeBlocks);
            Assert.True(safeAgain.ConsultUserOnUnsafeOpportunity);
            Assert.Equal(2, safeAgain.Revision);
        }
    }

    [Fact, Case("IT-SAFETY-MCP-001", "FR-060,FR-061", "M7", "Integration")]
    public async Task McpServerInstructions_AndSharedControllerCliForwarding_ReflectSafetyMode()
    {
        using var workspace = new TestWorkspace();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        McpClient? first = null;
        McpClient? second = null;
        try
        {
            first = await ConnectMcpAsync(workspace.Root, timeout.Token, shared: true);
            Assert.Contains("Code safety mode: safe (default)", first.ServerInstructions);

            var toolsList = await first.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.Contains("set_code_safety_mode", toolsList.Single(t => t.Name == "lab.experiment").JsonSchema.ToString());

            // Switch to unsafe via MCP after user approval.
            var setReq = JsonSerializer.SerializeToElement(new
            {
                action = "set_code_safety_mode",
                mode = "unsafe",
                user_approved = true,
                rationale = "User approved Sse.Prefetch0 in lookup table"
            }, Wire.Json);
            var setResult = await first.CallToolAsync("lab.experiment", new Dictionary<string, object?> { ["request"] = setReq }, cancellationToken: timeout.Token);
            Assert.False(setResult.IsError == true);

            // New MCP session on the same shared controller immediately receives unsafe mode in ServerInstructions.
            second = await ConnectMcpAsync(workspace.Root, timeout.Token, shared: true);
            Assert.Contains("Code safety mode: unsafe", second.ServerInstructions);
            Assert.Contains("User approved Sse.Prefetch0 in lookup table", second.ServerInstructions);

            // CLI `dotnetlab mode` forwards through the active shared controller without lock contention.
            var getCli = await RunCliAsync(workspace.Root, "mode", workspace.Root);
            Assert.True(getCli.ExitCode == 0, getCli.StdErr);
            var cliPolicy = Wire.Deserialize<CodeSafetyPolicy>(getCli.StdOut);
            Assert.Equal(CodeSafetyMode.Unsafe, cliPolicy.Mode);

            var setSafeCli = await RunCliAsync(workspace.Root, "mode", workspace.Root, "safe", "--rationale", "Done with unsafe pass");
            Assert.True(setSafeCli.ExitCode == 0, setSafeCli.StdErr);
            var updatedCliPolicy = Wire.Deserialize<CodeSafetyPolicy>(setSafeCli.StdOut);
            Assert.Equal(CodeSafetyMode.Safe, updatedCliPolicy.Mode);
            Assert.Equal("Done with unsafe pass", updatedCliPolicy.Rationale);

            // Connected MCP client immediately observes the CLI change via lab.discover workspace.
            var wsReq = JsonSerializer.SerializeToElement(new { action = "workspace" }, Wire.Json);
            var wsResult = await first.CallToolAsync("lab.discover", new Dictionary<string, object?> { ["request"] = wsReq }, cancellationToken: timeout.Token);
            Assert.False(wsResult.IsError == true);
            var wsEnvelope = Wire.Deserialize<LabResponse>(Assert.Single(wsResult.Content.OfType<TextContentBlock>()).Text);
            Assert.Equal("safe", wsEnvelope.Data!.Value.GetProperty("code_safety").GetProperty("mode").GetString());
        }
        finally
        {
            if (first is not null) await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (File.Exists(Path.Combine(workspace.Root, "controller.lock")))
            {
                try { using var unlocked = new FileStream(Path.Combine(workspace.Root, "controller.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
                catch (IOException) { await Task.Delay(50, shutdown.Token); }
            }
        }
    }

    [Fact, Case("IT-SAFETY-SCAFFOLD-001", "FR-060,FR-074", "M7", "Integration")]
    public async Task ScaffoldDefaultsToSafeCompile_RejectsUnsafeSyntax_AndAllowsUnsafeWhenOptedIn()
    {
        using var workspace = new TestWorkspace();
        string harnessDir = Path.Combine(workspace.Root, "harness-safe");
        string bdnDir = Path.Combine(workspace.Root, "bdn-safe");

        var safeHarness = ScaffoldService.Create(harnessDir, "safe-check", overwrite: true);
        Assert.False(safeHarness.AllowUnsafeBlocks);
        Assert.Contains("<AllowUnsafeBlocks>false</AllowUnsafeBlocks>", await File.ReadAllTextAsync(safeHarness.ProjectPath));

        var safeBdn = ScaffoldService.Create(bdnDir, "bdn-check", overwrite: true, engine: "benchmarkdotnet");
        Assert.False(safeBdn.AllowUnsafeBlocks);
        Assert.Contains("<AllowUnsafeBlocks>false</AllowUnsafeBlocks>", await File.ReadAllTextAsync(safeBdn.ProjectPath));

        var unsafeBdn = ScaffoldService.Create(bdnDir, "bdn-check", overwrite: true, engine: "benchmarkdotnet", allowUnsafe: true);
        Assert.True(unsafeBdn.AllowUnsafeBlocks);
        Assert.Contains("<AllowUnsafeBlocks>true</AllowUnsafeBlocks>", await File.ReadAllTextAsync(unsafeBdn.ProjectPath));

        async Task<(int ExitCode, string Output)> BuildAsync(string projectPath, string workingDir)
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment["TEMP"] = workspace.Root;
            psi.Environment["TMP"] = workspace.Root;
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(projectPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Release");
            psi.ArgumentList.Add("-nologo");
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return (p.ExitCode, await outTask + "\n" + await errTask);
        }

        // 1. Default safe scaffold builds cleanly without /unsafe.
        var baselineBuild = await BuildAsync(safeHarness.ProjectPath, harnessDir);
        Assert.True(baselineBuild.ExitCode == 0, baselineBuild.Output);

        // 2. Adding C# unsafe syntax fails compilation in safe scaffold (CS0227).
        string safeProgram = await File.ReadAllTextAsync(safeHarness.ProgramPath);
        string unsafeProgram = safeProgram + "\npublic static class UnsafeProbe { public static unsafe int Read(int x) { int* p = &x; return *p; } }\n";
        await File.WriteAllTextAsync(safeHarness.ProgramPath, unsafeProgram);
        var rejectedBuild = await BuildAsync(safeHarness.ProjectPath, harnessDir);
        Assert.NotEqual(0, rejectedBuild.ExitCode);
        Assert.Contains("CS0227", rejectedBuild.Output);

        // 3. CLI `scaffold --unsafe --force` enables AllowUnsafeBlocks=true and compiles the unsafe probe cleanly.
        var cliUnsafe = await RunCliAsync(workspace.Root, "scaffold", harnessDir, "--scenario", "safe-check", "--unsafe", "--force");
        Assert.True(cliUnsafe.ExitCode == 0, cliUnsafe.StdErr);
        var cliScaffold = Wire.Deserialize<ScaffoldResult>(cliUnsafe.StdOut);
        Assert.True(cliScaffold.AllowUnsafeBlocks);
        Assert.Contains("<AllowUnsafeBlocks>true</AllowUnsafeBlocks>", await File.ReadAllTextAsync(cliScaffold.ProjectPath));

        string rebuiltProgram = await File.ReadAllTextAsync(cliScaffold.ProgramPath);
        await File.WriteAllTextAsync(cliScaffold.ProgramPath, rebuiltProgram + "\npublic static class UnsafeProbe { public static unsafe int Read(int x) { int* p = &x; return *p; } }\n");
        var allowedBuild = await BuildAsync(cliScaffold.ProjectPath, harnessDir);
        Assert.True(allowedBuild.ExitCode == 0, allowedBuild.Output);
    }

    [Fact, Case("IT-SAFETY-CLI-INSTALL-001", "FR-060", "M7", "Integration")]
    public async Task CliInitAndInstaller_DefaultToSafe_SupportModeFlag_AndPreserveExistingMode()
    {
        using var workspace = new TestWorkspace();
        string initWs = Path.Combine(workspace.Root, "init-unsafe-ws");

        var initRes = await RunCliAsync(workspace.Root, "init", initWs, "--mode", "unsafe", "--rationale", "Init unsafe");
        Assert.True(initRes.ExitCode == 0, initRes.StdErr);
        using (var doc = JsonDocument.Parse(initRes.StdOut))
        {
            Assert.Equal("unsafe", doc.RootElement.GetProperty("code_safety").GetProperty("mode").GetString());
        }

        string installWs = Path.Combine(workspace.Root, "install-ws");
        string codexHome = Path.Combine(workspace.Root, "codex-home");

        // Fresh install defaults to safe.
        var first = await Installer.RunAsync(["install", "codex", "--workspace", installWs, "--codex-home", codexHome]);
        Assert.Equal("safe", first.CodeSafetyMode);
        await using (var svc = new LabService(installWs))
            Assert.Equal(CodeSafetyMode.Safe, svc.GetCodeSafetyPolicy().Mode);

        // Explicit --mode unsafe sets workspace to unsafe.
        var second = await Installer.RunAsync(["install", "codex", "--workspace", installWs, "--codex-home", codexHome, "--mode", "unsafe"]);
        Assert.Equal("unsafe", second.CodeSafetyMode);
        await using (var svc = new LabService(installWs))
            Assert.Equal(CodeSafetyMode.Unsafe, svc.GetCodeSafetyPolicy().Mode);

        // Reinstall without --mode preserves existing unsafe mode.
        var third = await Installer.RunAsync(["install", "codex", "--workspace", installWs, "--codex-home", codexHome]);
        Assert.Equal("unsafe", third.CodeSafetyMode);
        await using (var svc = new LabService(installWs))
            Assert.Equal(CodeSafetyMode.Unsafe, svc.GetCodeSafetyPolicy().Mode);

        // Explicit --mode safe switches back to safe.
        var fourth = await Installer.RunAsync(["install", "codex", "--workspace", installWs, "--codex-home", codexHome, "--mode", "safe"]);
        Assert.Equal("safe", fourth.CodeSafetyMode);
        await using (var svc = new LabService(installWs))
            Assert.Equal(CodeSafetyMode.Safe, svc.GetCodeSafetyPolicy().Mode);
    }
}

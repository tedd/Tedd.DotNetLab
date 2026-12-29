using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Host;

public record RunningInstanceInfo(int ProcessId, string Name, string CommandLine);

public record UpdateResult(
    string SchemaVersion,
    string Status,
    string Action,
    string InstallDir,
    string InstallKind,
    string InstalledVersion,
    string? TargetVersion,
    bool Updated,
    bool DryRun,
    string Reason,
    IReadOnlyList<int> StoppedProcessIds,
    IReadOnlyList<RunningInstanceInfo> RunningInstances,
    bool CleanupDeferred);

internal sealed record DetectedInstallation(string InstallDir, string InstallKind, string AssemblyDirectory);

internal sealed record UpdateOptions(
    string Version,
    string Repo,
    string? InstallDir,
    bool KillRunning,
    bool NonInteractive,
    bool Force,
    bool DryRun);

internal sealed class SelfUpdaterEnvironment
{
    public HttpClient? HttpClient { get; init; }
    public string? InstalledVersion { get; init; }
    public string? AssemblyLocation { get; init; }
    public int? CurrentProcessId { get; init; }
    public bool? IsWindows { get; init; }
    public Architecture? ProcessArchitecture { get; init; }
    public bool? IsInputRedirected { get; init; }
    public TextReader? Input { get; init; }
    public TextWriter? StatusOutput { get; init; }
    public Func<string, int, IReadOnlyList<RunningInstanceInfo>>? FindRunningInstances { get; init; }
    public Func<int, bool>? KillProcess { get; init; }
    public Action<string>? ScheduleDeferredCleanup { get; init; }
    public Func<string, string?, string, bool, Task<int>>? RunDotnetToolUpdate { get; init; }
}

public static class SelfUpdater
{
    internal const string DefaultRepo = "tedd/Tedd.DotNetLab";

    public const string UsageText =
        "Usage: dotnetlab update [--version <tag|latest>] [--repo <owner/repo>] [--install-dir <path>] [--kill|--stop-running|-y|--yes] [--batch|--no-prompt] [--force] [--check|--dry-run]";

    public static Task<UpdateResult> RunAsync(string[] args, CancellationToken cancellation = default) =>
        RunAsync(args, new SelfUpdaterEnvironment(), cancellation);

    internal static async Task<UpdateResult> RunAsync(
        string[] args,
        SelfUpdaterEnvironment env,
        CancellationToken cancellation = default)
    {
        var options = ParseOptions(args);
        bool isWindows = env.IsWindows ?? OperatingSystem.IsWindows();
        Architecture architecture = env.ProcessArchitecture ?? RuntimeInformation.ProcessArchitecture;
        string installedVersion = env.InstalledVersion ?? ReleaseUpdates.InstalledVersion;
        int currentPid = env.CurrentProcessId ?? Environment.ProcessId;
        TextReader input = env.Input ?? Console.In;
        TextWriter status = env.StatusOutput ?? Console.Error;
        bool isInputRedirected = env.IsInputRedirected ?? Console.IsInputRedirected;

        var installation = DetectInstallation(env.AssemblyLocation, options.InstallDir);
        Func<string, int, IReadOnlyList<RunningInstanceInfo>> findProcesses =
            env.FindRunningInstances ?? ((dir, pid) => FindRunningInstancesDefault(dir, pid, isWindows));
        Func<int, bool> killProcess = env.KillProcess ?? KillProcessDefault;

        if (env.HttpClient is not null)
        {
            return await ExecuteAsync(
                options, installation, installedVersion, currentPid, isWindows, architecture, isInputRedirected,
                input, status, env.HttpClient, findProcesses, killProcess,
                env.ScheduleDeferredCleanup, env.RunDotnetToolUpdate, cancellation);
        }

        using var httpClient = CreateHttpClient();
        return await ExecuteAsync(
            options, installation, installedVersion, currentPid, isWindows, architecture, isInputRedirected,
            input, status, httpClient, findProcesses, killProcess,
            env.ScheduleDeferredCleanup, env.RunDotnetToolUpdate, cancellation);
    }

    internal static UpdateOptions ParseOptions(string[] args)
    {
        if (args.Length == 0 || args[0] != "update")
            throw new LabException("invalid_request", UsageText);

        string version = "latest";
        string repo = DefaultRepo;
        string? installDir = null;
        bool killRunning = false;
        bool nonInteractive = false;
        bool force = false;
        bool dryRun = false;

        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            string RequireValue()
            {
                if (i + 1 >= args.Length)
                    throw new LabException("invalid_request", $"Option '{flag}' requires a value. {UsageText}");
                return args[++i];
            }

            switch (flag)
            {
                case "--version": version = RequireValue().Trim(); break;
                case "--repo": repo = RequireValue().Trim(); break;
                case "--install-dir": installDir = RequireValue().Trim(); break;
                case "--kill" or "--stop-running" or "--yes" or "-y": killRunning = true; break;
                case "--batch" or "--no-prompt": nonInteractive = true; break;
                case "--force": force = true; break;
                case "--check" or "--dry-run": dryRun = true; break;
                case "--help" or "-h":
                    throw new LabException("invalid_request", UsageText);
                default:
                    throw new LabException("invalid_request", $"Unknown update option '{flag}'. {UsageText}");
            }
        }

        if (string.IsNullOrWhiteSpace(version))
            throw new LabException("invalid_request", "Option '--version' cannot be empty.");
        if (!Regex.IsMatch(repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
            throw new LabException("invalid_request", $"Invalid repository '{repo}'. Expected '<owner>/<repo>'.");

        return new UpdateOptions(version, repo, installDir, killRunning, nonInteractive, force, dryRun);
    }

    internal static DetectedInstallation DetectInstallation(string? assemblyLocationOverride = null, string? installDirOverride = null)
    {
        string rawAssembly = assemblyLocationOverride ?? typeof(SelfUpdater).Assembly.Location;
        string assemblyDir;
        if (string.IsNullOrWhiteSpace(rawAssembly))
        {
            assemblyDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        }
        else
        {
            string fullAssembly = Path.GetFullPath(rawAssembly);
            string? parent = fullAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || File.Exists(fullAssembly)
                ? Path.GetDirectoryName(fullAssembly)
                : fullAssembly;
            assemblyDir = Path.TrimEndingDirectorySeparator(parent ?? fullAssembly);
        }

        if (!string.IsNullOrWhiteSpace(installDirOverride))
        {
            string explicitDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirOverride));
            return new DetectedInstallation(explicitDir, "directory", assemblyDir);
        }

        // Detect .NET tool installation: .../<toolRoot>/.store/tedd.dotnetlab/<ver>/tedd.dotnetlab/<ver>/tools/net10.0/any
        string normalized = assemblyDir.Replace('\\', '/');
        const string storeMarker = "/.store/tedd.dotnetlab/";
        int storeIndex = normalized.IndexOf(storeMarker, StringComparison.OrdinalIgnoreCase);
        if (storeIndex > 0)
        {
            string toolRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized[..storeIndex]));
            string defaultGlobalTools = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools")));
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string kind = toolRoot.Equals(defaultGlobalTools, cmp) ? "dotnet_tool_global" : "dotnet_tool_path";
            return new DetectedInstallation(toolRoot, kind, assemblyDir);
        }

        return new DetectedInstallation(assemblyDir, "directory", assemblyDir);
    }

    private static async Task<UpdateResult> ExecuteAsync(
        UpdateOptions options,
        DetectedInstallation installation,
        string installedVersion,
        int currentPid,
        bool isWindows,
        Architecture architecture,
        bool isInputRedirected,
        TextReader input,
        TextWriter status,
        HttpClient httpClient,
        Func<string, int, IReadOnlyList<RunningInstanceInfo>> findProcesses,
        Func<int, bool> killProcess,
        Action<string>? scheduleDeferredCleanup,
        Func<string, string?, string, bool, Task<int>>? runDotnetToolUpdate,
        CancellationToken cancellation)
    {
        WriteStatus(status, $"Detected installation ({installation.InstallKind}): {installation.InstallDir}");
        WriteStatus(status, $"Checking GitHub Releases ({options.Repo} @ {options.Version})...");

        var release = await FetchReleaseAsync(httpClient, options.Repo, options.Version, installedVersion, cancellation);
        bool isLatestRequest = options.Version.Equals("latest", StringComparison.OrdinalIgnoreCase);

        if (!options.Force && ReleaseUpdates.TryCompareVersions(installedVersion, release.TagName, out int cmp))
        {
            if (isLatestRequest && cmp <= 0)
            {
                WriteStatus(status, $"Already up to date (installed: {installedVersion}, latest: {release.TagName}).");
                return new UpdateResult(
                    Wire.Version, "ok", "update", installation.InstallDir, installation.InstallKind,
                    installedVersion, release.TagName, Updated: false, DryRun: options.DryRun,
                    Reason: "already_up_to_date", StoppedProcessIds: [], RunningInstances: [], CleanupDeferred: false);
            }
            if (!isLatestRequest && cmp == 0)
            {
                WriteStatus(status, $"Requested version {release.TagName} is already installed ({installedVersion}).");
                return new UpdateResult(
                    Wire.Version, "ok", "update", installation.InstallDir, installation.InstallKind,
                    installedVersion, release.TagName, Updated: false, DryRun: options.DryRun,
                    Reason: "already_installed", StoppedProcessIds: [], RunningInstances: [], CleanupDeferred: false);
            }
        }

        var runningInitial = findProcesses(installation.InstallDir, currentPid);

        if (options.DryRun)
        {
            WriteStatus(status, $"Update available: {installedVersion} -> {release.TagName} (dry-run; no changes made).");
            if (runningInitial.Count > 0)
                WriteStatus(status, $"Detected {runningInitial.Count} running Tedd.DotNetLab process(es) using '{installation.InstallDir}'.");
            return new UpdateResult(
                Wire.Version, "ok", "update", installation.InstallDir, installation.InstallKind,
                installedVersion, release.TagName, Updated: false, DryRun: true,
                Reason: "update_available", StoppedProcessIds: [], RunningInstances: runningInitial, CleanupDeferred: false);
        }

        var stoppedPids = new List<int>();
        bool killApproved = options.KillRunning;

        if (runningInitial.Count > 0)
        {
            if (!EnsureKillApproval(runningInitial, installation.InstallDir, ref killApproved, options.NonInteractive, isInputRedirected, input, status))
            {
                WriteStatus(status, "Update cancelled by user.");
                return new UpdateResult(
                    Wire.Version, "cancelled", "update", installation.InstallDir, installation.InstallKind,
                    installedVersion, release.TagName, Updated: false, DryRun: false,
                    Reason: "cancelled_by_user", StoppedProcessIds: [], RunningInstances: runningInitial, CleanupDeferred: false);
            }

            StopRunningInstances(runningInitial, installation.InstallDir, currentPid, findProcesses, killProcess, status, stoppedPids);
        }

        if (installation.InstallKind is "dotnet_tool_global" or "dotnet_tool_path")
        {
            string? targetToolVersion = isLatestRequest ? null : release.TagName.TrimStart('v', 'V');
            WriteStatus(status, $"Updating .NET tool installation in '{installation.InstallDir}' to {release.TagName}...");
            var toolUpdater = runDotnetToolUpdate ?? RunDotnetToolUpdateDefaultAsync;
            int exitCode = await toolUpdater(installation.InstallDir, targetToolVersion, installation.InstallKind, isWindows);
            if (exitCode != 0)
                throw new LabException("update_failed", $"'dotnet tool update' failed with exit code {exitCode}.");

            WriteStatus(status, $"Updated Tedd.DotNetLab from {installedVersion} to {release.TagName}.");
            return new UpdateResult(
                Wire.Version, "ok", "update", installation.InstallDir, installation.InstallKind,
                installedVersion, release.TagName, Updated: true, DryRun: false,
                Reason: "updated", StoppedProcessIds: stoppedPids, RunningInstances: [], CleanupDeferred: false);
        }

        var asset = SelectPlatformAsset(release, isWindows, architecture);
        CleanupStaleStagingDirectories(installation.InstallDir);

        string stagingRoot = CreateStagingDirectory(installation.InstallDir);
        bool cleanupDeferred = false;
        try
        {
            string archivePath = Path.Combine(stagingRoot, asset.Name);
            WriteStatus(status, $"Downloading {asset.Name} ({release.TagName})...");
            await DownloadFileAsync(httpClient, asset.DownloadUrl, archivePath, installedVersion, cancellation);

            string? expectedHash = await ResolveExpectedSha256Async(httpClient, release, asset, installedVersion, cancellation);
            if (!string.IsNullOrEmpty(expectedHash))
            {
                string actualHash = ComputeSha256Hex(archivePath);
                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new LabException("checksum_mismatch", $"SHA-256 mismatch for '{asset.Name}': expected {expectedHash}, got {actualHash}.");
                WriteStatus(status, $"Verified SHA-256 checksum ({actualHash[..12]}...).");
            }

            string extractDir = Path.Combine(stagingRoot, "extracted");
            Directory.CreateDirectory(extractDir);
            ExtractArchiveSafely(archivePath, extractDir);

            string extractedHostDll = Path.Combine(extractDir, "Tedd.DotNetLab.Host.dll");
            if (!File.Exists(extractedHostDll))
                throw new LabException("update_failed", $"Downloaded archive '{asset.Name}' does not contain Tedd.DotNetLab.Host.dll.");

            // Re-check for running instances right before replacing binaries.
            var runningBeforeReplace = findProcesses(installation.InstallDir, currentPid);
            if (runningBeforeReplace.Count > 0)
            {
                if (!EnsureKillApproval(runningBeforeReplace, installation.InstallDir, ref killApproved, options.NonInteractive, isInputRedirected, input, status))
                {
                    WriteStatus(status, "Update cancelled by user.");
                    return new UpdateResult(
                        Wire.Version, "cancelled", "update", installation.InstallDir, installation.InstallKind,
                        installedVersion, release.TagName, Updated: false, DryRun: false,
                        Reason: "cancelled_by_user", StoppedProcessIds: stoppedPids, RunningInstances: runningBeforeReplace, CleanupDeferred: false);
                }

                StopRunningInstances(runningBeforeReplace, installation.InstallDir, currentPid, findProcesses, killProcess, status, stoppedPids);
            }

            WriteStatus(status, $"Installing {release.TagName} into '{installation.InstallDir}'...");
            string backupDir = Path.Combine(stagingRoot, "backup");
            ApplyExtractedFiles(extractDir, installation.InstallDir, backupDir);

            if (!TryDeleteDirectory(stagingRoot))
            {
                cleanupDeferred = true;
                (scheduleDeferredCleanup ?? (dir => ScheduleDeferredCleanupDefault(dir, isWindows)))(stagingRoot);
            }

            WriteStatus(status, $"Successfully updated Tedd.DotNetLab from {installedVersion} to {release.TagName}.");
            WriteStatus(status, "Restart any connected AI clients (Codex, Claude Code, Cursor, Antigravity) to load the updated version.");

            return new UpdateResult(
                Wire.Version, "ok", "update", installation.InstallDir, installation.InstallKind,
                installedVersion, release.TagName, Updated: true, DryRun: false,
                Reason: "updated", StoppedProcessIds: stoppedPids, RunningInstances: [], CleanupDeferred: cleanupDeferred);
        }
        finally
        {
            if (!cleanupDeferred)
                TryDeleteDirectory(stagingRoot);
        }
    }

    private static bool EnsureKillApproval(
        IReadOnlyList<RunningInstanceInfo> running,
        string installDir,
        ref bool killApproved,
        bool nonInteractive,
        bool isInputRedirected,
        TextReader input,
        TextWriter status)
    {
        if (killApproved)
            return true;

        var details = new StringBuilder();
        foreach (var proc in running)
            details.AppendLine($"  PID {proc.ProcessId} ({proc.Name}): {proc.CommandLine}");

        if (nonInteractive || isInputRedirected)
        {
            throw new LabException(
                "running_instances",
                $"Cannot update '{installDir}' because {running.Count} running Tedd.DotNetLab process(es) are using files there:{Environment.NewLine}{details}" +
                "Re-run with --kill (or --stop-running / --yes) to stop them automatically, or close connected AI clients first.");
        }

        WriteStatus(status, $"Detected {running.Count} running Tedd.DotNetLab process(es) using '{installDir}':");
        status.Write(details.ToString());
        status.Write("[Tedd.DotNetLab] Stop these running instance(s) and continue updating? [y/N]: ");
        status.Flush();

        string? answer = input.ReadLine()?.Trim();
        if (answer is not null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            killApproved = true;
            return true;
        }

        return false;
    }

    private static void StopRunningInstances(
        IReadOnlyList<RunningInstanceInfo> running,
        string installDir,
        int currentPid,
        Func<string, int, IReadOnlyList<RunningInstanceInfo>> findProcesses,
        Func<int, bool> killProcess,
        TextWriter status,
        List<int> stoppedPids)
    {
        WriteStatus(status, $"Stopping {running.Count} running Tedd.DotNetLab process(es)...");
        foreach (var proc in running)
        {
            if (proc.ProcessId == currentPid) continue;
            WriteStatus(status, $"  Stopping PID {proc.ProcessId} ({proc.Name})...");
            if (killProcess(proc.ProcessId) && !stoppedPids.Contains(proc.ProcessId))
                stoppedPids.Add(proc.ProcessId);
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = findProcesses(installDir, currentPid);
            if (remaining.Count == 0)
                return;
            Thread.Sleep(150);
        }

        var stillRunning = findProcesses(installDir, currentPid);
        if (stillRunning.Count > 0)
        {
            string pids = string.Join(", ", stillRunning.Select(p => p.ProcessId));
            throw new LabException("running_instances", $"Timed out waiting for running Tedd.DotNetLab process(es) to exit (PIDs: {pids}).");
        }
    }

    internal static void ApplyExtractedFiles(string extractDir, string installDir, string backupDir)
    {
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(backupDir);

        var placedFiles = new List<(string DestPath, string SourcePath)>();
        var backedUpFiles = new List<(string DestPath, string BackupPath)>();

        try
        {
            foreach (string sourcePath in Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories))
            {
                string relativePath = Path.GetRelativePath(extractDir, sourcePath);
                string destPath = Path.Combine(installDir, relativePath);
                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                if (File.Exists(destPath))
                {
                    string backupPath = Path.Combine(backupDir, relativePath);
                    string? backupParent = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupParent))
                        Directory.CreateDirectory(backupParent);

                    // Moving an existing file to a sibling directory on the same volume works even for
                    // loaded DLLs (including the currently running Tedd.DotNetLab.Host.dll) on Windows NTFS
                    // and atomically unlinks without truncating mapped files on Linux.
                    File.Move(destPath, backupPath, overwrite: true);
                    backedUpFiles.Add((destPath, backupPath));
                }

                File.Move(sourcePath, destPath, overwrite: true);
                placedFiles.Add((destPath, sourcePath));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort rollback so the installation is not left partially updated.
            for (int i = placedFiles.Count - 1; i >= 0; i--)
            {
                var (dest, src) = placedFiles[i];
                try
                {
                    if (File.Exists(dest))
                        File.Move(dest, src, overwrite: true);
                }
                catch { }
            }
            for (int i = backedUpFiles.Count - 1; i >= 0; i--)
            {
                var (dest, backup) = backedUpFiles[i];
                try
                {
                    if (File.Exists(backup))
                        File.Move(backup, dest, overwrite: true);
                }
                catch { }
            }

            throw new LabException(
                "update_failed",
                $"Failed to replace files in '{installDir}': {ex.Message} Close any processes using files in that directory and retry with --kill.");
        }
    }

    internal static void ExtractArchiveSafely(string archivePath, string extractDir)
    {
        string fullExtractDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractDir)) + Path.DirectorySeparatorChar;

        string ResolveSafeDestination(string entryName)
        {
            string cleaned = entryName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(cleaned))
                return fullExtractDir;
            string destPath = Path.GetFullPath(Path.Combine(extractDir, cleaned));
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!destPath.StartsWith(fullExtractDir, cmp))
                throw new LabException("update_failed", $"Archive entry '{entryName}' escapes the extraction directory.");
            return destPath;
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                {
                    string dirPath = ResolveSafeDestination(entry.FullName);
                    Directory.CreateDirectory(dirPath);
                    continue;
                }
                string destPath = ResolveSafeDestination(entry.FullName);
                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(destPath, overwrite: true);
            }
            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var fileStream = File.OpenRead(archivePath);
            using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            using var tarReader = new TarReader(gzipStream);
            TarEntry? entry;
            while ((entry = tarReader.GetNextEntry()) is not null)
            {
                if (entry.EntryType is TarEntryType.Directory)
                {
                    string dirPath = ResolveSafeDestination(entry.Name);
                    Directory.CreateDirectory(dirPath);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    string destPath = ResolveSafeDestination(entry.Name);
                    string? parent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }
            return;
        }

        throw new LabException("update_failed", $"Unsupported archive format for '{Path.GetFileName(archivePath)}'.");
    }

    internal static IReadOnlyList<RunningInstanceInfo> ParseWindowsProcessJson(string json, string installDir, int currentPid)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        string normalizedDir = NormalizeForMatch(installDir);
        var results = new List<RunningInstanceInfo>();

        using var doc = JsonDocument.Parse(json);
        void InspectElement(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object) return;
            if (!el.TryGetProperty("ProcessId", out var pidProp) || !pidProp.TryGetInt32(out int pid)) return;
            if (pid == currentPid) return;
            string name = el.TryGetProperty("Name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()! : "dotnet.exe";
            string cmdLine = el.TryGetProperty("CommandLine", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String
                ? cmdProp.GetString()! : "";
            if (IsDotNetLabProcessForDir(cmdLine, normalizedDir, caseInsensitive: true))
                results.Add(new RunningInstanceInfo(pid, name, cmdLine));
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
                InspectElement(item);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            InspectElement(doc.RootElement);
        }

        return results;
    }

    internal static bool IsDotNetLabProcessForDir(string commandLine, string normalizedInstallDir, bool caseInsensitive)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;

        StringComparison cmp = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool isDotNetLab =
            commandLine.Contains("Tedd.DotNetLab.Host.dll", StringComparison.OrdinalIgnoreCase) ||
            commandLine.Contains("Tedd.DotNetLab.TraceWorker.dll", StringComparison.OrdinalIgnoreCase) ||
            commandLine.Contains("Tedd.DotNetLab.Profiler", StringComparison.OrdinalIgnoreCase) ||
            commandLine.Contains("dotnetlab", StringComparison.OrdinalIgnoreCase);

        if (!isDotNetLab)
            return false;

        string normalizedCmd = commandLine.Replace('\\', '/');
        return normalizedCmd.Contains(normalizedInstallDir, cmp);
    }

    private static string NormalizeForMatch(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\', '/');

    private static IReadOnlyList<RunningInstanceInfo> FindRunningInstancesDefault(string installDir, int currentPid, bool isWindows)
    {
        if (isWindows)
            return FindRunningInstancesWindows(installDir, currentPid);
        return FindRunningInstancesLinux(installDir, currentPid);
    }

    private static IReadOnlyList<RunningInstanceInfo> FindRunningInstancesWindows(string installDir, int currentPid)
    {
        const string psCommand =
            "Get-CimInstance Win32_Process -Filter \"Name='dotnet.exe' OR Name='dotnetlab.exe'\" | Select-Object ProcessId, Name, CommandLine | ConvertTo-Json -Compress";

        foreach (string shell in new[] { "powershell.exe", "pwsh" })
        {
            try
            {
                var start = new ProcessStartInfo(shell)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(psCommand);

                using var proc = Process.Start(start);
                if (proc is null) continue;
                string stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(10000);
                if (proc.ExitCode == 0)
                    return ParseWindowsProcessJson(stdout, installDir, currentPid);
            }
            catch
            {
                // Try fallback shell.
            }
        }

        return [];
    }

    private static IReadOnlyList<RunningInstanceInfo> FindRunningInstancesLinux(string installDir, int currentPid)
    {
        if (!Directory.Exists("/proc"))
            return [];

        string normalizedDir = NormalizeForMatch(installDir);
        var results = new List<RunningInstanceInfo>();

        foreach (string entry in Directory.EnumerateDirectories("/proc"))
        {
            string pidText = Path.GetFileName(entry);
            if (!int.TryParse(pidText, out int pid) || pid == currentPid)
                continue;

            try
            {
                byte[] rawCmd = File.ReadAllBytes(Path.Combine(entry, "cmdline"));
                if (rawCmd.Length == 0) continue;
                for (int i = 0; i < rawCmd.Length; i++)
                {
                    if (rawCmd[i] == 0) rawCmd[i] = (byte)' ';
                }
                string cmdLine = Encoding.UTF8.GetString(rawCmd).Trim();
                if (!IsDotNetLabProcessForDir(cmdLine, normalizedDir, caseInsensitive: false))
                    continue;

                string commPath = Path.Combine(entry, "comm");
                string name = File.Exists(commPath) ? File.ReadAllText(commPath).Trim() : "dotnet";
                results.Add(new RunningInstanceInfo(pid, name, cmdLine));
            }
            catch
            {
                // Process may have exited or be inaccessible.
            }
        }

        return results;
    }

    private static bool KillProcessDefault(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch (ArgumentException)
        {
            // Already exited.
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task<int> RunDotnetToolUpdateDefaultAsync(
        string toolRoot,
        string? targetVersion,
        string installKind,
        bool isWindows)
    {
        string dotnetExe = ResolveDotnetExecutable();
        var args = new List<string> { "tool", "update", "Tedd.DotNetLab" };
        if (installKind == "dotnet_tool_global")
            args.Add("-g");
        else
        {
            args.Add("--tool-path");
            args.Add(toolRoot);
        }
        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            args.Add("--version");
            args.Add(targetVersion);
        }

        var start = new ProcessStartInfo(dotnetExe)
        {
            UseShellExecute = false,
            CreateNoWindow = false
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);

        using var proc = Process.Start(start)
            ?? throw new LabException("update_failed", $"Could not start '{dotnetExe}'.");
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }

    private static string ResolveDotnetExecutable()
    {
        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string candidate = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", exeName));
        return File.Exists(candidate) ? candidate : exeName;
    }

    private sealed record GitHubAsset(string Name, string DownloadUrl, string? Digest);
    private sealed record GitHubRelease(string TagName, bool Draft, bool Prerelease, IReadOnlyList<GitHubAsset> Assets);

    private static async Task<GitHubRelease> FetchReleaseAsync(
        HttpClient client,
        string repo,
        string version,
        string installedVersion,
        CancellationToken cancellation)
    {
        string url = version.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? $"https://api.github.com/repos/{repo}/releases/latest"
            : $"https://api.github.com/repos/{repo}/releases/tags/{NormalizeTag(version)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Tedd.DotNetLab/" + installedVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, cancellation);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new LabException("update_unavailable", $"Failed to query GitHub Releases ({url}): {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new LabException("update_unavailable", $"GitHub Releases API returned HTTP {(int)response.StatusCode} for '{url}'.");

            string json = await response.Content.ReadAsStringAsync(cancellation);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()!
                : throw new LabException("update_unavailable", "GitHub Release response is missing 'tag_name'.");
            bool draft = root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True;
            bool prerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;

            var assets = new List<GitHubAsset>();
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsProp.EnumerateArray())
                {
                    if (!a.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                    if (!a.TryGetProperty("browser_download_url", out var u) || u.ValueKind != JsonValueKind.String) continue;
                    string? digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    assets.Add(new GitHubAsset(n.GetString()!, u.GetString()!, digest));
                }
            }

            return new GitHubRelease(tagName, draft, prerelease, assets);
        }
    }

    private static string NormalizeTag(string version) =>
        version.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "v" + version[1..] : "v" + version;

    private static GitHubAsset SelectPlatformAsset(GitHubRelease release, bool isWindows, Architecture architecture)
    {
        string linuxRid = architecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        GitHubAsset? asset = isWindows
            ? release.Assets.FirstOrDefault(a => a.Name.EndsWith("windows-x64.zip", StringComparison.OrdinalIgnoreCase))
            : release.Assets.FirstOrDefault(a => a.Name.EndsWith(linuxRid + ".tar.gz", StringComparison.OrdinalIgnoreCase))
              ?? release.Assets.FirstOrDefault(a => a.Name.EndsWith(linuxRid + ".zip", StringComparison.OrdinalIgnoreCase));

        if (asset is null)
        {
            string expected = isWindows ? "*-windows-x64.zip" : $"*-{linuxRid}.tar.gz";
            throw new LabException("update_unavailable", $"Release '{release.TagName}' does not contain a '{expected}' asset.");
        }

        return asset;
    }

    private static async Task DownloadFileAsync(
        HttpClient client,
        string url,
        string destinationPath,
        string installedVersion,
        CancellationToken cancellation)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new LabException("update_unavailable", $"Refusing to download from non-HTTPS URL '{url}'.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Tedd.DotNetLab/" + installedVersion);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode)
            throw new LabException("update_unavailable", $"Failed to download '{url}' (HTTP {(int)response.StatusCode}).");

        await using var source = await response.Content.ReadAsStreamAsync(cancellation);
        await using var target = File.Create(destinationPath);
        await source.CopyToAsync(target, cancellation);
    }

    private static async Task<string?> ResolveExpectedSha256Async(
        HttpClient client,
        GitHubRelease release,
        GitHubAsset asset,
        string installedVersion,
        CancellationToken cancellation)
    {
        if (!string.IsNullOrWhiteSpace(asset.Digest))
        {
            var match = Regex.Match(asset.Digest, @"\Asha256:([0-9a-fA-F]{64})\z");
            if (match.Success)
                return match.Groups[1].Value.ToLowerInvariant();
        }

        var sumsAsset = release.Assets.FirstOrDefault(a => a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset is null)
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, sumsAsset.DownloadUrl);
        request.Headers.UserAgent.ParseAdd("Tedd.DotNetLab/" + installedVersion);
        using var response = await client.SendAsync(request, cancellation);
        if (!response.IsSuccessStatusCode)
            return null;

        string content = await response.Content.ReadAsStringAsync(cancellation);
        foreach (string line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(line.Trim(), @"\A([0-9a-fA-F]{64})\s+\*?(.+)\z");
            if (m.Success && m.Groups[2].Value.Trim().Equals(asset.Name, StringComparison.Ordinal))
                return m.Groups[1].Value.ToLowerInvariant();
        }

        return null;
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static string CreateStagingDirectory(string installDir)
    {
        string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir)))
            ?? Path.GetFullPath(installDir);
        Directory.CreateDirectory(parent);
        string dir = Path.Combine(parent, ".dotnetlab-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupStaleStagingDirectories(string installDir)
    {
        try
        {
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir)));
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return;
            foreach (string dir in Directory.EnumerateDirectories(parent, ".dotnetlab-update-*"))
                TryDeleteDirectory(dir);
        }
        catch
        {
            // Best effort only.
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleDeferredCleanupDefault(string stagingDir, bool isWindows)
    {
        try
        {
            if (isWindows)
            {
                string safePath = stagingDir.Replace("\"", "");
                var start = new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    Arguments = $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{safePath}\""
                };
                Process.Start(start);
            }
            else
            {
                var start = new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("sleep 2 && rm -rf -- \"$1\"");
                start.ArgumentList.Add("_");
                start.ArgumentList.Add(stagingDir);
                Process.Start(start);
            }
        }
        catch
        {
            // Stale staging directories are also swept on the next update run.
        }
    }

    private static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

    private static void WriteStatus(TextWriter writer, string message) =>
        writer.WriteLine($"[Tedd.DotNetLab] {message}");
}

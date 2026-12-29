using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Host;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class SelfUpdaterTests
{
    [Fact]
    public void DetectInstallation_IdentifiesDirectoryAndDotnetToolLocations()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string globalToolDll = Path.Combine(
            userProfile, ".dotnet", "tools", ".store", "tedd.dotnetlab", "1.4.0", "tedd.dotnetlab", "1.4.0", "tools", "net10.0", "any", "Tedd.DotNetLab.Host.dll");
        var globalDetected = SelfUpdater.DetectInstallation(globalToolDll, null);
        Assert.Equal("dotnet_tool_global", globalDetected.InstallKind);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(userProfile, ".dotnet", "tools"))), globalDetected.InstallDir);

        string customToolDll = Path.Combine(
            Path.GetTempPath(), "custom-tools", ".store", "tedd.dotnetlab", "1.4.0", "tedd.dotnetlab", "1.4.0", "tools", "net10.0", "any", "Tedd.DotNetLab.Host.dll");
        var customDetected = SelfUpdater.DetectInstallation(customToolDll, null);
        Assert.Equal("dotnet_tool_path", customDetected.InstallKind);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "custom-tools"))), customDetected.InstallDir);

        string binDll = Path.Combine(Path.GetTempPath(), "dotnetlab-bin", "Tedd.DotNetLab.Host.dll");
        var dirDetected = SelfUpdater.DetectInstallation(binDll, null);
        Assert.Equal("directory", dirDetected.InstallKind);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dotnetlab-bin"))), dirDetected.InstallDir);

        string overrideDir = Path.Combine(Path.GetTempPath(), "override-bin");
        var overridden = SelfUpdater.DetectInstallation(globalToolDll, overrideDir);
        Assert.Equal("directory", overridden.InstallKind);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(overrideDir)), overridden.InstallDir);
    }

    [Fact]
    public void ParseWindowsProcessJson_MatchesOnlyOtherProcessesInTargetInstallDir()
    {
        string installDir = @"C:\Users\alice\AppData\Local\Tedd.DotNetLab\bin";
        string json = """
        [
          { "ProcessId": 100, "Name": "dotnet.exe", "CommandLine": "dotnet \"C:\\Users\\alice\\AppData\\Local\\Tedd.DotNetLab\\bin\\Tedd.DotNetLab.Host.dll\" --shared-controller ws" },
          { "ProcessId": 200, "Name": "dotnet.exe", "CommandLine": "dotnet \"C:\\Users\\alice\\AppData\\Local\\Tedd.DotNetLab\\bin\\Tedd.DotNetLab.Host.dll\" update" },
          { "ProcessId": 300, "Name": "dotnet.exe", "CommandLine": "dotnet \"D:\\Other\\Tedd.DotNetLab.Host.dll\" serve ws" },
          { "ProcessId": 400, "Name": "dotnet.exe", "CommandLine": "dotnet build MyApp.csproj" },
          { "ProcessId": 500, "Name": "dotnet.exe", "CommandLine": "dotnet \"C:/Users/alice/AppData/Local/Tedd.DotNetLab/bin/Tedd.DotNetLab.TraceWorker.dll\"" }
        ]
        """;

        var matches = SelfUpdater.ParseWindowsProcessJson(json, installDir, currentPid: 200);
        Assert.Equal(2, matches.Count);
        Assert.Contains(matches, m => m.ProcessId == 100);
        Assert.Contains(matches, m => m.ProcessId == 500);
        Assert.DoesNotContain(matches, m => m.ProcessId == 200);

        string singleJson = """
        { "ProcessId": 777, "Name": "dotnet.exe", "CommandLine": "dotnet \"C:\\Users\\alice\\AppData\\Local\\Tedd.DotNetLab\\bin\\Tedd.DotNetLab.Host.dll\" connect ws" }
        """;
        var single = SelfUpdater.ParseWindowsProcessJson(singleJson, installDir, currentPid: 200);
        Assert.Single(single);
        Assert.Equal(777, single[0].ProcessId);
    }

    [Fact]
    public async Task Update_AlreadyUpToDate_SkipsDownload()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "v1.5.0");

        int downloadRequests = 0;
        using var client = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("/releases/latest", StringComparison.Ordinal))
                return JsonReply("""{"tag_name":"v1.5.0","draft":false,"prerelease":false,"assets":[]}""");
            downloadRequests++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var result = await SelfUpdater.RunAsync(["update"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => []
        });

        Assert.Equal("ok", result.Status);
        Assert.False(result.Updated);
        Assert.Equal("already_up_to_date", result.Reason);
        Assert.Equal("v1.5.0", result.TargetVersion);
        Assert.Equal(0, downloadRequests);
    }

    [Fact]
    public async Task Update_DryRun_ReportsAvailableUpdateAndRunningInstancesWithoutModifying()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "old");

        using var client = new HttpClient(new StubHandler(_ =>
            JsonReply("""{"tag_name":"v1.6.0","draft":false,"prerelease":false,"assets":[]}""")));

        var running = new List<RunningInstanceInfo>
        {
            new(4321, "dotnet.exe", $"dotnet {Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")} --shared-controller")
        };
        bool killed = false;

        var result = await SelfUpdater.RunAsync(["update", "--check"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => running,
            KillProcess = _ => { killed = true; return true; }
        });

        Assert.Equal("ok", result.Status);
        Assert.True(result.DryRun);
        Assert.False(result.Updated);
        Assert.Equal("update_available", result.Reason);
        Assert.Single(result.RunningInstances);
        Assert.Equal(4321, result.RunningInstances[0].ProcessId);
        Assert.False(killed);
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
    }

    [Fact]
    public async Task Update_InteractivePrompt_DeclineCancelsWithoutKillingOrModifying()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "old");

        using var client = new HttpClient(new StubHandler(_ =>
            JsonReply("""{"tag_name":"v1.6.0","draft":false,"prerelease":false,"assets":[]}""")));

        var running = new List<RunningInstanceInfo>
        {
            new(5555, "dotnet.exe", $"dotnet {Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")} serve")
        };
        bool killed = false;
        var statusOut = new StringWriter();

        var result = await SelfUpdater.RunAsync(["update"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            IsInputRedirected = false,
            Input = new StringReader("n\n"),
            StatusOutput = statusOut,
            FindRunningInstances = (_, _) => running,
            KillProcess = _ => { killed = true; return true; }
        });

        Assert.Equal("cancelled", result.Status);
        Assert.False(result.Updated);
        Assert.Equal("cancelled_by_user", result.Reason);
        Assert.False(killed);
        Assert.Contains("Stop these running instance(s)", statusOut.ToString());
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
    }

    [Fact]
    public async Task Update_InteractivePrompt_AcceptKillsAndUpgradesWindowsZipWithSha256Sums()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "old-host");
        await File.WriteAllTextAsync(Path.Combine(installDir, "dotnetlab.cmd"), "@echo off\r\n");

        byte[] zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["Tedd.DotNetLab.Host.dll"] = "new-host-v1.6.0",
            ["skills/dotnetlab/SKILL.md"] = "# Updated Skill v1.6.0"
        });
        string zipHash = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        using var client = CreateReleaseHttpClient("v1.6.0", "Tedd.DotNetLab-1.6.0-windows-x64.zip", zipBytes, sha256SumsHash: zipHash);

        var running = new List<RunningInstanceInfo>
        {
            new(8101, "dotnet.exe", $"dotnet {Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")} --shared-controller")
        };
        var killedPids = new List<int>();

        var result = await SelfUpdater.RunAsync(["update"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            IsInputRedirected = false,
            Input = new StringReader("y\n"),
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => running.ToArray(),
            KillProcess = pid => { killedPids.Add(pid); running.RemoveAll(p => p.ProcessId == pid); return true; }
        });

        Assert.Equal("ok", result.Status);
        Assert.True(result.Updated);
        Assert.Equal("v1.6.0", result.TargetVersion);
        Assert.Equal([8101], result.StoppedProcessIds);
        Assert.Equal([8101], killedPids);
        Assert.Equal("new-host-v1.6.0", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
        Assert.Equal("# Updated Skill v1.6.0", await File.ReadAllTextAsync(Path.Combine(installDir, "skills", "dotnetlab", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(installDir, "dotnetlab.cmd")));
    }

    [Theory]
    [InlineData("--kill")]
    [InlineData("--stop-running")]
    [InlineData("--yes")]
    [InlineData("-y")]
    public async Task Update_BatchKillFlag_KillsWithoutPromptingAndUpgrades(string killFlag)
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "old-host");

        byte[] tarGzBytes = CreateTarGzBytes(new Dictionary<string, string>
        {
            ["Tedd.DotNetLab.Host.dll"] = "new-linux-host-v1.6.0"
        });
        string tarHash = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));

        using var client = CreateReleaseHttpClient("v1.6.0", "Tedd.DotNetLab-1.6.0-linux-x64.tar.gz", tarGzBytes, assetDigest: "sha256:" + tarHash);

        var running = new List<RunningInstanceInfo>
        {
            new(9001, "dotnet", $"dotnet {Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")} connect")
        };

        var result = await SelfUpdater.RunAsync(["update", killFlag], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = false,
            ProcessArchitecture = Architecture.X64,
            IsInputRedirected = true,
            Input = new StringReader(""),
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => running.ToArray(),
            KillProcess = pid => { running.RemoveAll(p => p.ProcessId == pid); return true; }
        });

        Assert.Equal("ok", result.Status);
        Assert.True(result.Updated);
        Assert.Equal([9001], result.StoppedProcessIds);
        Assert.Equal("new-linux-host-v1.6.0", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
    }

    [Fact]
    public async Task Update_LinuxArm64_SelectsArm64ArchiveAndUpgrades()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "old-host");

        byte[] tarGzBytes = CreateTarGzBytes(new Dictionary<string, string>
        {
            ["Tedd.DotNetLab.Host.dll"] = "new-linux-arm64-host-v1.7.3"
        });
        string tarHash = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));

        using var client = CreateReleaseHttpClient("v1.7.3", "Tedd.DotNetLab-1.7.3-linux-arm64.tar.gz", tarGzBytes, assetDigest: "sha256:" + tarHash);

        var result = await SelfUpdater.RunAsync(["update", "--yes"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.7.2",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = false,
            ProcessArchitecture = Architecture.Arm64,
            IsInputRedirected = true,
            Input = new StringReader(""),
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => [],
            KillProcess = _ => false
        });

        Assert.Equal("ok", result.Status);
        Assert.True(result.Updated);
        Assert.Equal("new-linux-arm64-host-v1.7.3", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
    }

    [Fact]
    public async Task Update_NonInteractiveWithoutKill_ThrowsRunningInstancesError()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);

        using var client = new HttpClient(new StubHandler(_ =>
            JsonReply("""{"tag_name":"v1.6.0","draft":false,"prerelease":false,"assets":[]}""")));

        var running = new List<RunningInstanceInfo>
        {
            new(7777, "dotnet.exe", $"dotnet {Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")} serve")
        };

        var ex = await Assert.ThrowsAsync<LabException>(() => SelfUpdater.RunAsync(["update", "--batch"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            IsInputRedirected = false,
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => running
        }));

        Assert.Equal("running_instances", ex.Code);
        Assert.Contains("7777", ex.Message);
        Assert.Contains("--kill", ex.Message);
    }

    [Fact]
    public async Task Update_ChecksumMismatch_RejectsArchiveAndLeavesInstallUntouched()
    {
        using var workspace = new TestWorkspace();
        string installDir = Path.Combine(workspace.Root, "bin");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"), "original-host");

        byte[] zipBytes = CreateZipBytes(new Dictionary<string, string>
        {
            ["Tedd.DotNetLab.Host.dll"] = "tampered-host"
        });

        using var client = CreateReleaseHttpClient(
            "v1.6.0",
            "Tedd.DotNetLab-1.6.0-windows-x64.zip",
            zipBytes,
            assetDigest: "sha256:" + new string('0', 64));

        var ex = await Assert.ThrowsAsync<LabException>(() => SelfUpdater.RunAsync(["update", "--kill"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = Path.Combine(installDir, "Tedd.DotNetLab.Host.dll"),
            IsWindows = true,
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => []
        }));

        Assert.Equal("checksum_mismatch", ex.Code);
        Assert.Equal("original-host", await File.ReadAllTextAsync(Path.Combine(installDir, "Tedd.DotNetLab.Host.dll")));
    }

    [Fact]
    public async Task Update_DotnetGlobalTool_KillsRunningAndInvokesDotnetToolUpdate()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string globalToolDll = Path.Combine(
            userProfile, ".dotnet", "tools", ".store", "tedd.dotnetlab", "1.5.0", "tedd.dotnetlab", "1.5.0", "tools", "net10.0", "any", "Tedd.DotNetLab.Host.dll");

        using var client = new HttpClient(new StubHandler(_ =>
            JsonReply("""{"tag_name":"v1.6.0","draft":false,"prerelease":false,"assets":[]}""")));

        var running = new List<RunningInstanceInfo>
        {
            new(6060, "dotnet.exe", $"dotnet {globalToolDll} serve")
        };
        string? capturedKind = null;
        string? capturedVersion = null;

        var result = await SelfUpdater.RunAsync(["update", "--version", "1.6.0", "--kill"], new SelfUpdaterEnvironment
        {
            HttpClient = client,
            InstalledVersion = "1.5.0",
            AssemblyLocation = globalToolDll,
            IsWindows = true,
            StatusOutput = new StringWriter(),
            FindRunningInstances = (_, _) => running.ToArray(),
            KillProcess = pid => { running.RemoveAll(p => p.ProcessId == pid); return true; },
            RunDotnetToolUpdate = (_, ver, kind, _) =>
            {
                capturedVersion = ver;
                capturedKind = kind;
                return Task.FromResult(0);
            }
        });

        Assert.Equal("ok", result.Status);
        Assert.True(result.Updated);
        Assert.Equal("dotnet_tool_global", capturedKind);
        Assert.Equal("1.6.0", capturedVersion);
        Assert.Equal([6060], result.StoppedProcessIds);
    }

    [Fact]
    public void HelpAndOptionParsing_WorkForUpdateCommand()
    {
        Assert.True(CliCommands.TryGetHelpText(["update", "--help"], out string help));
        Assert.Contains("dotnetlab update", help);
        Assert.Contains("--kill", help);

        Assert.Throws<LabException>(() => SelfUpdater.ParseOptions(["update", "--unknown"]));
        Assert.Throws<LabException>(() => SelfUpdater.ParseOptions(["update", "--repo", "not-a-valid-repo"]));
    }

    private static HttpClient CreateReleaseHttpClient(
        string tag,
        string assetName,
        byte[] archiveBytes,
        string? assetDigest = null,
        string? sha256SumsHash = null)
    {
        string assetUrl = $"https://github.com/tedd/Tedd.DotNetLab/releases/download/{tag}/{assetName}";
        string sumsUrl = $"https://github.com/tedd/Tedd.DotNetLab/releases/download/{tag}/SHA256SUMS.txt";
        string digestJson = assetDigest is null ? "" : $",\"digest\":\"{assetDigest}\"";
        string sumsAssetJson = sha256SumsHash is null
            ? ""
            : $",{{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"{sumsUrl}\"}}";
        string releaseJson = $$"""
        {
          "tag_name": "{{tag}}",
          "draft": false,
          "prerelease": false,
          "assets": [
            { "name": "{{assetName}}", "browser_download_url": "{{assetUrl}}"{{digestJson}} }{{sumsAssetJson}}
          ]
        }
        """;

        return new HttpClient(new StubHandler(req =>
        {
            string uri = req.RequestUri!.AbsoluteUri;
            if (uri.Contains("/releases/latest", StringComparison.Ordinal) || uri.Contains("/releases/tags/", StringComparison.Ordinal))
                return JsonReply(releaseJson);
            if (uri == assetUrl)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) };
            if (uri == sumsUrl && sha256SumsHash is not null)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha256SumsHash}  {assetName}\n", Encoding.UTF8, "text/plain") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
    }

    private static HttpResponseMessage JsonReply(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] CreateZipBytes(Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static byte[] CreateTarGzBytes(Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(bytes)
                };
                tar.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}

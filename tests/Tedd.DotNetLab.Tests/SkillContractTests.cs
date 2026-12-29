using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Host;
using Tedd.DotNetLab.Mcp;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class SkillContractTests
{
    private static string FindRepoRoot([System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        string?[] roots = [AppContext.BaseDirectory, Environment.CurrentDirectory, Path.GetDirectoryName(sourcePath)];
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Tedd.DotNetLab.sln")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "skills", "dotnetlab")))
                {
                    return dir.FullName;
                }
            }
        }
        throw new InvalidOperationException("Could not locate repository root containing skills/dotnetlab.");
    }

    private static Dictionary<string, Type> BuildActionRequestMap()
    {
        var map = new Dictionary<string, Type>(StringComparer.Ordinal);
        Type[] polymorphicRoots =
        [
            typeof(DiscoverRequest),
            typeof(InspectRequest),
            typeof(ExperimentRequest),
            typeof(Tedd.DotNetLab.Mcp.RunRequest),
            typeof(PatchRequest)
        ];
        foreach (var root in polymorphicRoots)
        {
            foreach (var attr in root.GetCustomAttributes<JsonDerivedTypeAttribute>())
            {
                if (attr.TypeDiscriminator is string action)
                    map[action] = root;
            }
        }
        return map;
    }

    private static string SlugifyGitHubHeading(string headingText)
    {
        // Strip backticks and markdown emphasis, lowercase, keep ASCII letters/digits/underscore/hyphen/spaces, collapse spaces to '-'.
        string text = headingText.Trim();
        text = text.Replace("`", "", StringComparison.Ordinal)
                   .Replace("*", "", StringComparison.Ordinal);
        var chars = new List<char>(text.Length);
        foreach (char ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                chars.Add(ch);
            else if (char.IsWhiteSpace(ch))
                chars.Add('-');
        }
        return new string(chars.ToArray()).Trim('-');
    }

    [Fact, Case("CT-SKILL-LINKS-001", "FR-060,FR-074", "M7", "Contract")]
    public void AllBundledSkillMarkdownLinksAndHeadingAnchorsResolve()
    {
        string skillRoot = Path.Combine(FindRepoRoot(), "skills", "dotnetlab");
        string[] markdownFiles = Directory.GetFiles(skillRoot, "*.md", SearchOption.AllDirectories);
        Assert.True(markdownFiles.Length >= 10, "Expected SKILL.md, 4 references, and 5 playbooks.");

        var linkRegex = new Regex(@"\]\(([^)]+)\)", RegexOptions.Compiled);
        var headingRegex = new Regex(@"^#{1,6}\s+(.+)$", RegexOptions.Multiline | RegexOptions.Compiled);

        foreach (string sourceFile in markdownFiles)
        {
            string content = File.ReadAllText(sourceFile);
            foreach (Match match in linkRegex.Matches(content))
            {
                string rawTarget = match.Groups[1].Value.Trim();
                if (rawTarget.Contains("://", StringComparison.Ordinal) || rawTarget.StartsWith("mailto:", StringComparison.Ordinal))
                    continue;

                string[] parts = rawTarget.Split('#', 2);
                string relPath = parts[0];
                string? anchor = parts.Length > 1 ? parts[1] : null;

                string targetPath = string.IsNullOrEmpty(relPath)
                    ? sourceFile
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, relPath));

                Assert.True(File.Exists(targetPath),
                    $"Broken relative link '{rawTarget}' in '{Path.GetRelativePath(skillRoot, sourceFile)}' -> '{targetPath}'.");

                if (!string.IsNullOrEmpty(anchor))
                {
                    string targetText = File.ReadAllText(targetPath);
                    var slugs = headingRegex.Matches(targetText)
                        .Select(m => SlugifyGitHubHeading(m.Groups[1].Value))
                        .ToHashSet(StringComparer.Ordinal);
                    Assert.True(slugs.Contains(anchor),
                        $"Broken heading anchor '#{anchor}' in '{Path.GetRelativePath(skillRoot, sourceFile)}' targeting '{Path.GetRelativePath(skillRoot, targetPath)}'. Available: [{string.Join(", ", slugs)}]");
                }
            }
        }
    }

    [Fact, Case("CT-SKILL-WIRE-001", "FR-060,FR-074", "M7", "Contract")]
    public void AllBundledSkillRequestJsonExamplesConformToMcpWireSchemas()
    {
        string skillRoot = Path.Combine(FindRepoRoot(), "skills", "dotnetlab");
        string[] markdownFiles = Directory.GetFiles(skillRoot, "*.md", SearchOption.AllDirectories);
        var actionMap = BuildActionRequestMap();

        var fencedJsonRegex = new Regex(@"```json\r?\n(.*?)```", RegexOptions.Singleline | RegexOptions.Compiled);
        var inlineRequestRegex = new Regex(@"`(\{""request"":\{[^`]+\}\})`", RegexOptions.Compiled);

        int validatedCount = 0;

        void ValidateRequestEnvelope(string jsonText, string location)
        {
            using var doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("request", out var reqElem) ||
                reqElem.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // Skip schematic placeholders such as {"action":"record","id":"..."} only if '...' is used as a field name,
            // NOT when '...' is a valid string value! Every real example in skill files must deserialize cleanly.
            Type? targetType = null;
            if (reqElem.TryGetProperty("view", out var viewProp) && viewProp.ValueKind == JsonValueKind.String)
            {
                targetType = typeof(QueryRequest);
            }
            else if (reqElem.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String)
            {
                string action = actionProp.GetString()!;
                Assert.True(actionMap.TryGetValue(action, out targetType),
                    $"Unknown MCP action discriminator '{action}' in {location}: {jsonText}");
            }
            else if (reqElem.TryGetProperty("execution_id", out _))
            {
                targetType = typeof(CompareRequest);
            }

            Assert.True(targetType is not null, $"Could not resolve MCP tool request type in {location}: {jsonText}");

            string rawRequestJson = reqElem.GetRawText();
            try
            {
                object? parsed = JsonSerializer.Deserialize(rawRequestJson, targetType!, McpCatalog.Json);
                Assert.NotNull(parsed);
                validatedCount++;
            }
            catch (JsonException ex)
            {
                string mismatch = McpCatalog.DescribeSchemaMismatch(targetType!, rawRequestJson, mcpSurface: true, ex);
                Assert.Fail($"Invalid MCP request JSON in {location}: {mismatch}\nPayload: {rawRequestJson}");
            }
        }

        foreach (string sourceFile in markdownFiles)
        {
            string relFile = Path.GetRelativePath(skillRoot, sourceFile);
            string content = File.ReadAllText(sourceFile);

            foreach (Match blockMatch in fencedJsonRegex.Matches(content))
            {
                string body = blockMatch.Groups[1].Value.Trim();
                if (string.IsNullOrEmpty(body))
                    continue;

                // A fenced block may be a single multi-line JSON object or multiple one-line JSON objects (JSONL).
                bool parsedWhole = false;
                try
                {
                    using var testDoc = JsonDocument.Parse(body);
                    parsedWhole = true;
                }
                catch (JsonException)
                {
                    parsedWhole = false;
                }

                if (parsedWhole)
                {
                    ValidateRequestEnvelope(body, $"{relFile} (fenced block)");
                }
                else
                {
                    int lineNo = 0;
                    foreach (string rawLine in body.Split('\n'))
                    {
                        lineNo++;
                        string trimmed = rawLine.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;
                        ValidateRequestEnvelope(trimmed, $"{relFile} (fenced JSONL line {lineNo})");
                    }
                }
            }

            foreach (Match inlineMatch in inlineRequestRegex.Matches(content))
            {
                string snippet = inlineMatch.Groups[1].Value;
                if (snippet is "{\"request\":{...}}")
                    continue;
                ValidateRequestEnvelope(snippet, $"{relFile} (inline snippet)");
            }
        }

        Assert.True(validatedCount >= 30, $"Expected to validate at least 30 MCP JSON examples across skill files, got {validatedCount}.");
    }

    [Fact, Case("UT-CLI-QUIET-AFFINITY-001", "FR-COMPARE-BUILDS,FR-SCREEN", "M1", "Unit")]
    public void CliQuietGateAndAffinityParsing_SupportsNonePhysicalCcdSingleCoreMasksAndUnderLoad()
    {
        Assert.Equal((CpuAffinityMode.None, null), CliCommands.ParseCliAffinity("none"));
        Assert.Equal((CpuAffinityMode.PhysicalCores, null), CliCommands.ParseCliAffinity("physical"));
        Assert.Equal((CpuAffinityMode.SingleCcdPhysical, null), CliCommands.ParseCliAffinity("ccd"));
        Assert.Equal((CpuAffinityMode.SingleCore, null), CliCommands.ParseCliAffinity("single-core"));
        Assert.Equal((CpuAffinityMode.ExplicitMask, "0x5555"), CliCommands.ParseCliAffinity("0x5555"));
        Assert.Throws<LabException>(() => CliCommands.ParseCliAffinity("bogus"));

        var custom = CliCommands.BuildCliQuietGate(true, 25.0, (CpuAffinityMode.PhysicalCores, null), BenchmarkLoadMode.Quiet, 10);
        Assert.NotNull(custom);
        Assert.True(custom!.Enabled);
        Assert.Equal(25.0, custom.MaxExternalCpuPercent);
        Assert.Equal(CpuAffinityMode.PhysicalCores, custom.AffinityMode);

        var par05b = CliCommands.BuildCliQuietGate(true, null, (CpuAffinityMode.None, null), BenchmarkLoadMode.Quiet, 10);
        Assert.NotNull(par05b);
        Assert.True(par05b!.Enabled);
        Assert.Equal(CpuAffinityMode.None, par05b.AffinityMode);

        var underLoad = CliCommands.BuildCliQuietGate(true, null, null, BenchmarkLoadMode.UnderLoad, 10);
        Assert.Null(underLoad);
    }
}

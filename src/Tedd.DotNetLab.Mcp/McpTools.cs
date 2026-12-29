using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Mcp;

[McpServerToolType]
public sealed class McpTools(LabTools tools)
{
    private Task<CallToolResult> InvokeOrMissing(string tool, JsonElement? request, string expectedHint)
    {
        if (request is null || request.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            var err = new LabResponse(Wire.Version, "error", null, "invalid_request",
                $"Missing required 'request' wrapper object for '{tool}'. Pass {expectedHint}.",
                RecoveryHints.ForCode("invalid_request"));
            return McpResponse.Result(Task.FromResult(err));
        }
        return McpResponse.Result(tools.InvokeMcpAsync(tool, request.Value));
    }

    [McpServerTool(Name="lab.discover",ReadOnly=true,Destructive=false,UseStructuredContent=false)]
    [Description("Discover workspace policy/code safety mode, bounded local targets, capabilities, profiles, registered scenarios, cross-agent lock status, and current host load/noise status.")]
    public Task<CallToolResult> Discover(JsonElement? request=null)=>InvokeOrMissing("lab.discover",request,"{\"request\":{\"action\":\"workspace|targets|scenarios|capabilities|lock_status|host_status|...\"}}");

    [McpServerTool(Name="lab.inspect",ReadOnly=true,Destructive=false,UseStructuredContent=false)]
    [Description("Read retained records, artifact manifests, JIT disassembly diffs, or offline disassembly scorecards. Unqualified native inspection is explicitly unsupported.")]
    public Task<CallToolResult> Inspect(JsonElement? request=null)=>InvokeOrMissing("lab.inspect",request,"{\"request\":{\"action\":\"record|artifact|methods|il|jit_disasm_diff|score_disasm_file|...\"}}");

    [McpServerTool(Name="lab.experiment",Destructive=false,UseStructuredContent=false)]
    [Description("Maintain workspace code safety mode (safe/unsafe), investigation coverage and pull request links, hypotheses, baselines/aliases, frozen plans, verified observation datasets, registered builds, candidate metadata, work items, and decisions.")]
    public Task<CallToolResult> Experiment(JsonElement? request=null)=>InvokeOrMissing("lab.experiment",request,"{\"request\":{\"action\":\"create_plan|create_live_benchmark_plan|create_hypothesis|set_code_safety_mode|...\"}}");

    [McpServerTool(Name="lab.run",Destructive=true,UseStructuredContent=false)]
    [Description("Start capture, launch_capture (with delay/stdout/marker/spike triggers), compare_builds (multi-scenario A/B with optional native reference), screen, scenario, live_benchmark, capture_jit_disasm, compare_jit_disasm, BenchmarkDotNet, individual-operation timing, or confirmation jobs; poll, cancel, or stop by operation ID.")]
    public Task<CallToolResult> Run(JsonElement? request=null)=>InvokeOrMissing("lab.run",request,"{\"request\":{\"action\":\"start|screen|compare_builds|launch_capture|live_benchmark|capture_jit_disasm|compare_jit_disasm|status|...\"}}");

    [McpServerTool(Name="lab.query",ReadOnly=true,Destructive=false,UseStructuredContent=false)]
    [Description("Query repository-scoped investigations, work_items, hypotheses, build_comparison, compare_analyses (EventPipe diff), timeline, marker_correlation, threads, sliced hotspots/allocations/allocation_stacks, jit_disasm, individual_latency_summary, operation status, benchmark_quality, metrics, history, and bounded artifact slices.")]
    public Task<CallToolResult> Query(JsonElement? request=null)=>InvokeOrMissing("lab.query",request,"{\"request\":{\"view\":\"operation|benchmark_quality|record|investigations|work_items|hypotheses|build_comparison|compare_analyses|hotspots|threads|timeline|marker_correlation|allocations|jit_disasm|...\"}}");

    [McpServerTool(Name="lab.compare",Destructive=false,Idempotent=true,UseStructuredContent=false)]
    [Description("Compute frozen comparisons, bounded objective vectors, complete four-arm factorial effects/interactions, or normal-build promotion decisions.")]
    public Task<CallToolResult> Compare(JsonElement? request=null)=>InvokeOrMissing("lab.compare",request,"{\"request\":{\"execution_id\":\"...\"}}");
}

[McpServerToolType]
public sealed class McpPatchTools(LabTools tools)
{
    [McpServerTool(Name="lab.patch",Destructive=true,UseStructuredContent=false)]
    [Description("Prepare original-body compilation controls; run controls, preflight, apply, restore, or explicitly recover a CIL transaction with native reconciliation and scoped scenario oracles.")]
    public Task<CallToolResult> Patch(JsonElement? request=null)
    {
        if (request is null || request.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            var err = new LabResponse(Wire.Version, "error", null, "invalid_request",
                "Missing required 'request' wrapper object for 'lab.patch'. Pass {\"request\":{\"action\":\"preflight|apply|restore_original|...\"}}.",
                RecoveryHints.ForCode("invalid_request"));
            return McpResponse.Result(Task.FromResult(err));
        }
        return McpResponse.Result(tools.InvokeMcpAsync("lab.patch", request.Value));
    }
}

public static class McpToolRegistration
{
    private static readonly (string Method, string Name, Type RequestType)[] BaseSpecs =
    [
        (nameof(McpTools.Discover), "lab.discover", typeof(DiscoverRequest)),
        (nameof(McpTools.Inspect), "lab.inspect", typeof(InspectRequest)),
        (nameof(McpTools.Experiment), "lab.experiment", typeof(ExperimentRequest)),
        (nameof(McpTools.Run), "lab.run", typeof(RunRequest)),
        (nameof(McpTools.Query), "lab.query", typeof(QueryRequest)),
        (nameof(McpTools.Compare), "lab.compare", typeof(CompareRequest))
    ];

    public static IMcpServerBuilder WithLabTools(this IMcpServerBuilder builder, bool enableNativeExtension, bool underscoreNames = false)
    {
        foreach (var spec in BaseSpecs)
        {
            var current = spec;
            builder.Services.AddSingleton<McpServerTool>(sp =>
                BuildTool(typeof(McpTools), current.Method, current.Name, current.RequestType, new McpTools(sp.GetRequiredService<LabTools>()), underscoreNames));
        }
        if (enableNativeExtension)
        {
            builder.Services.AddSingleton<McpServerTool>(sp =>
                BuildTool(typeof(McpPatchTools), nameof(McpPatchTools.Patch), "lab.patch", typeof(PatchRequest), new McpPatchTools(sp.GetRequiredService<LabTools>()), underscoreNames));
        }
        return builder;
    }

    public static IReadOnlyList<McpServerTool> CreateTools(LabTools labTools, bool enableNativeExtension = false, bool underscoreNames = false)
    {
        var list = new List<McpServerTool>(enableNativeExtension ? 7 : 6);
        var baseTarget = new McpTools(labTools);
        foreach (var spec in BaseSpecs)
            list.Add(BuildTool(typeof(McpTools), spec.Method, spec.Name, spec.RequestType, baseTarget, underscoreNames));
        if (enableNativeExtension)
            list.Add(BuildTool(typeof(McpPatchTools), nameof(McpPatchTools.Patch), "lab.patch", typeof(PatchRequest), new McpPatchTools(labTools), underscoreNames));
        return list;
    }

    private static McpServerTool BuildTool(Type hostType, string methodName, string canonicalName, Type requestType, object target, bool underscoreNames)
    {
        var method = hostType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)!;
        string exposedName = underscoreNames ? canonicalName.Replace('.', '_') : canonicalName;
        var tool = McpServerTool.Create(method, target, new McpServerToolCreateOptions
        {
            Name = exposedName,
            SerializerOptions = McpCatalog.Json,
            UseStructuredContent = false
        });
        tool.ProtocolTool.InputSchema = McpCatalog.CreatePortableToolInputSchema(requestType, tool.ProtocolTool.Description);
        tool.ProtocolTool.OutputSchema = null;
        return tool;
    }
}

internal static class McpResponse
{
    public static async Task<CallToolResult> Result(Task<LabResponse> pending)
    {
        var response=await pending;
        return new CallToolResult { IsError=response.Status=="error",Content=[new TextContentBlock { Text=Wire.Serialize(response) }],
            StructuredContent=JsonSerializer.SerializeToElement(response,Wire.Json) };
    }
}

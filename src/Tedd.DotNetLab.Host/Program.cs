using System.Globalization;
using System.Text;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Tedd.DotNetLab.Mcp;
using Tedd.DotNetLab.Transport.Local;
using Tedd.DotNetLab.Host;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

try
{
    ConnectionLog.Start(args);
    if(CliCommands.TryGetHelpText(args,out string helpText))
    {
        Console.WriteLine(helpText); return;
    }
    if(args.Length==1&&args[0] is "version" or "--version")
    {
        Console.WriteLine(Wire.Serialize(await ReleaseUpdates.GetAsync())); return;
    }
    if(args.Length==2&&args[0]=="--shared-bootstrap")
    {
        await SharedController.BootstrapAsync(args[1]); return;
    }
    if(args.Length==2&&args[0]=="--shared-controller")
    {
        await SharedController.RunAsync(args[1]); return;
    }
    if(args.Length>0&&args[0]=="connect")
    {
        if(!ConnectionLog.TryParseMcpFlags(args,out bool connectNative,out bool connectUnderscore))
            throw new LabException("invalid_request","Usage: dotnetlab connect <workspace> [--enable-native-extension] [--underscore-tools]");
        await SharedController.ConnectAsync(args[1],connectNative,connectUnderscore); return;
    }
    if(args.Length==1&&args[0]=="--profiler-attach-worker")
    {
        try
        {
            var request=await Frames.ReadAsync<ProfilerAttachmentInvocation>(Console.OpenStandardInput(),CancellationToken.None);
            ProfilerAttachmentIdentity.RequireHost();
            if(request.SchemaVersion!=Wire.Version||!Path.IsPathFullyQualified(request.Workspace))
                throw new LabException("invalid_request","Invalid attachment invocation.");
            using var binary=ProfilerAttachmentIdentity.OpenBinary(request.BinaryPath);
            if(binary.Length!=request.BinaryLength||ProfilerAttachmentIdentity.Hash(binary)!=request.BinaryHash)
                throw new LabException("artifact_corrupt","Approved profiler bytes changed.");
            if(ProfilerAttachmentIdentity.VerifyRuntime(request.Target,true)!=request.RuntimeHash)
                throw new LabException("target_identity_changed","Approved runtime changed.");
            byte[] metadata=Encoding.UTF8.GetBytes(Wire.Serialize(new { schema_version=Wire.Version,target_id=request.Target.Id,
                process_id=request.Target.ProcessId,start_time_utc_ticks=request.Target.StartTimeUtcTicks,workspace=request.Workspace }));
            new DiagnosticsClient(request.Target.ProcessId).AttachProfiler(TimeSpan.FromSeconds(10),
                Guid.Parse(ProfilerAttachmentIdentity.ProfilerId),request.BinaryPath,metadata);
            await Frames.WriteAsync(Console.OpenStandardOutput(),new ProfilerAttachmentWorkerReply(Wire.Version,"ok",null),CancellationToken.None);
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            await Frames.WriteAsync(Console.OpenStandardOutput(),new ProfilerAttachmentWorkerReply(Wire.Version,"error",
                error is LabException lab?lab.Code:"profiler_attach_failed"),CancellationToken.None); Environment.ExitCode=1;
        }
        return;
    }
    if(args.Length==1&&args[0]=="profiles") { Console.WriteLine(Wire.Serialize(Profiles.Names)); return; }
    if(args.Length>0&&args[0]=="compatibility")
    {
        if(args.Length!=1) throw new LabException("invalid_request","Usage: dotnetlab compatibility (no workspace or target arguments)");
        Console.WriteLine(Wire.Serialize(CompatibilityReports.Create(Path.Combine(AppContext.BaseDirectory,"Tedd.DotNetLab.Profiler.dll")))); return;
    }
    if(args.Length==2&&args[0]=="schema")
    {
        Console.WriteLine(SchemaDocuments.Create(args[1]).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented=true })); return;
    }
    if(args.Length>0&&args[0] is "install" or "uninstall")
    {
        Console.WriteLine(Wire.Serialize(await Installer.RunAsync(args))); return;
    }
    if(args.Length>0&&args[0]=="update")
    {
        var updateResult=await SelfUpdater.RunAsync(args);
        Console.WriteLine(Wire.Serialize(updateResult));
        if(updateResult.Status=="cancelled") Environment.ExitCode=1;
        return;
    }
    if(args.Length>0&&args[0]=="scaffold")
    {
        if(args.Length<2||args.Length>8)
            throw new LabException("invalid_request","Usage: dotnetlab scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--unsafe] [--force]");
        string outputDir=args[1];
        string scenarioId="scratch-bench";
        string engine="harness";
        bool force=false;
        bool allowUnsafe=false;
        for(int i=2;i<args.Length;i++)
        {
            if(args[i]=="--force") force=true;
            else if(args[i]=="--unsafe") allowUnsafe=true;
            else if(args[i]=="--scenario"&&i+1<args.Length) scenarioId=args[++i];
            else if(args[i]=="--engine"&&i+1<args.Length) engine=args[++i];
            else throw new LabException("invalid_request","Usage: dotnetlab scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--unsafe] [--force]");
        }
        Console.WriteLine(Wire.Serialize(ScaffoldService.Create(outputDir,scenarioId,force,engine,allowUnsafe)));
        return;
    }
    if(args.Length<2) throw new LabException("invalid_request","Usage: dotnetlab <install|uninstall> [all|codex|claude|cursor|antigravity] [options] | update [options] | scaffold <output-dir> [--scenario <id>] [--engine harness|benchmarkdotnet] [--unsafe] [--force] | compatibility | profiles | schema <name> | <init|mode|serve|connect|call|disasm|hotspots|allocations|inlining|capture|backup|checkpoint|import> <workspace> [arguments]");
    bool serveNative=false,serveUnderscore=false;
    if(args[0]=="serve"&&!ConnectionLog.TryParseMcpFlags(args,out serveNative,out serveUnderscore))
        throw new LabException("invalid_request","Usage: dotnetlab serve <workspace> [--enable-native-extension] [--underscore-tools]");
    string command=args[0],workspace=args[1];
    if(workspace.StartsWith("-",StringComparison.Ordinal))
        throw new LabException("invalid_request",$"Workspace path '{workspace}' looks like an option flag. Pass a workspace directory path before options, or run 'dotnetlab {command} --help' for usage.");
    if(command=="serve")
    {
        await using var serveService=new LabService(workspace);
        var builder=Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options=>options.LogToStandardErrorThreshold=LogLevel.Trace);
        builder.Logging.AddProvider(new ConnectionLog.Provider());
        builder.Services.AddSingleton(serveService); builder.Services.AddSingleton<LabTools>();
        var release=await ReleaseUpdates.GetAsync();
        var server=builder.Services.AddMcpServer(options=>ReleaseUpdates.Configure(options,release,serveService.GetCodeSafetyPolicy())).WithStdioServerTransport().WithLabTools(serveNative,serveUnderscore).WithResources<LabTools>();
        using var host=builder.Build();
        ConnectionLog.Event("stdio_server_started");
        await host.RunAsync();
        ConnectionLog.Event("stdio_server_stopped");
        return;
    }
    string[] effectiveArgs=(string[])args.Clone();
    if(command is "disasm" or "import" or "compare-builds" or "screen" or "launch-capture" && effectiveArgs.Length>=3 && (File.Exists(effectiveArgs[2])||Directory.Exists(effectiveArgs[2])))
        effectiveArgs[2]=Path.GetFullPath(effectiveArgs[2]);
    if(command is "compare-builds" or "screen" && effectiveArgs.Length>=4 && (File.Exists(effectiveArgs[3])||Directory.Exists(effectiveArgs[3])))
        effectiveArgs[3]=Path.GetFullPath(effectiveArgs[3]);
    string? stdIn=null;
    if(command=="call"&&effectiveArgs.Length>=3)
    {
        stdIn=await CliCommands.ReadCallBodyAsync(effectiveArgs);
    }
    bool alwaysShareController=command is "call" or "disasm" or "hotspots" or "allocations" or "inlining" or "capture"
        or "import" or "compare-builds" or "screen" or "launch-capture" or "diff-analysis";
    var forwarded=alwaysShareController
        ?await SharedController.ForwardCliAsync(workspace,command=="call"&&effectiveArgs.Length>=3?CliCommands.NormalizeCallArgsForForward(effectiveArgs):effectiveArgs,stdIn)
        :await SharedController.TryForwardCliAsync(workspace,effectiveArgs,stdIn);
    if(forwarded is not null)
    {
        if(forwarded.StandardOutput.Length>0) Console.Out.Write(forwarded.StandardOutput);
        if(forwarded.StandardError.Length>0) Console.Error.Write(forwarded.StandardError);
        Environment.ExitCode=forwarded.ExitCode;
        return;
    }
    await using var service=new LabService(workspace);
    var (exitCode,output)=await CliCommands.ExecuteAsync(service,effectiveArgs,stdIn);
    if(output.Length>0) Console.Out.Write(output);
    Environment.ExitCode=exitCode;
    return;
}
catch(LabException e)
{
    ConnectionLog.Event("process_failed",error:e);
    Console.Error.WriteLine(Wire.Serialize(new { schema_version=Wire.Version,status="error",code=e.Code,message=e.Message,recovery=e.Recovery }));
    Environment.ExitCode=1;
}
catch(Exception e) when(e is FormatException or OverflowException or IOException or ArgumentException)
{
    ConnectionLog.Event("process_failed",error:e);
    Console.Error.WriteLine(Wire.Serialize(new { schema_version=Wire.Version,status="error",code="invalid_request",message=e.Message }));
    Environment.ExitCode=1;
}
catch(Exception e)
{
    ConnectionLog.Event("process_failed",error:e);
    throw;
}

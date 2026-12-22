using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Mcp;
using Tedd.DotNetLab.Transport.Local;

namespace Tedd.DotNetLab.Host;

public static class SharedController
{
    public static string PipeName(string workspace)
    {
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if(OperatingSystem.IsWindows()) root=root.ToUpperInvariant();
        string identity=Environment.UserDomainName+"\\"+Environment.UserName+"\n"+root;
        return "dotnetlab-controller-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }

    private static NamedPipeClientStream Client(string pipe)=>new(".",pipe,PipeDirection.InOut,
        PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);

    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern nint GetStdHandle(int standardHandle);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle,uint mask,uint flags);

    private static void IsolateStandardHandles()
    {
        if(!OperatingSystem.IsWindows()) return;
        // Process.Start redirects the child's standard streams, but Windows also inherits
        // other inheritable handles. A detached descendant must not retain our pipe ends.
        foreach(int kind in new[]{-10,-11,-12})
        {
            nint handle=GetStdHandle(kind);
            if(handle==0||handle==-1) continue;
            if(!SetHandleInformation(handle,1,0))
                throw new LabException("controller_unavailable","Could not isolate controller standard handles.");
        }
    }

    public const int MaxConcurrentMcpSessions = 256;

    private static bool IsControllerLockHeld(string workspace)
    {
        string lockPath=Path.Combine(Path.GetFullPath(workspace),"controller.lock");
        if(!File.Exists(lockPath)) return false;
        try
        {
            using var probe=new FileStream(lockPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            return false;
        }
        catch(IOException) { return true; }
        catch(UnauthorizedAccessException) { return false; }
    }

    private static async Task<NamedPipeClientStream> ConnectControllerAsync(string workspace,CancellationToken cancellation)
    {
        string fullWorkspace=Path.GetFullPath(workspace);
        string name=PipeName(fullWorkspace);
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        NamedPipeClientStream pipe;
        // Startup is serialized independently of measurement admission. Only the
        // controller opens the catalog; MCP connector processes never do so.
        using(await MachineMutex.AcquireAsync(name+"-startup",startup.Token))
        {
            pipe=Client(name);
            try { await pipe.ConnectAsync(150,startup.Token); }
            catch(TimeoutException)
            {
                if(IsControllerLockHeld(fullWorkspace))
                {
                    // Another process holds controller.lock: either a shared controller is starting up,
                    // or a short-lived admin CLI command (init/backup/checkpoint) is finishing.
                    var lockWait=Stopwatch.StartNew();
                    while(lockWait.Elapsed<TimeSpan.FromSeconds(5)&&IsControllerLockHeld(fullWorkspace))
                    {
                        pipe.Dispose(); pipe=Client(name);
                        try
                        {
                            await pipe.ConnectAsync(500,startup.Token);
                            return pipe;
                        }
                        catch(TimeoutException) { }
                    }
                    if(IsControllerLockHeld(fullWorkspace))
                    {
                        pipe.Dispose();
                        throw new LabException("controller_unavailable","Workspace catalog lock is held by an active controller that is not accepting shared pipe connections.");
                    }
                }
                ConnectionLog.Event("controller_start_required");
                pipe.Dispose(); pipe=Client(name);
                var start=RuntimeSupport.ControllerStartInfo();
                start.ArgumentList.Add(typeof(SharedController).Assembly.Location);
                start.ArgumentList.Add("--shared-bootstrap"); start.ArgumentList.Add(fullWorkspace);
                start.RedirectStandardInput=true; start.RedirectStandardOutput=true; start.RedirectStandardError=true;
                IsolateStandardHandles();
                using var controller=Process.Start(start)??throw new LabException("controller_unavailable","Shared controller could not start.");
                ConnectionLog.Event("bootstrap_started",new { bootstrap_process_id=controller.Id });
                controller.StandardInput.Close();
                var errors=controller.StandardError.ReadToEndAsync(startup.Token);
                try
                {
                    // Let the short-lived bootstrap exit before handing the client
                    // a session. MCP clients may kill their connector's process tree.
                    await controller.WaitForExitAsync(startup.Token);
                    ConnectionLog.Event("bootstrap_exited",new { bootstrap_process_id=controller.Id,exit_code=controller.ExitCode });
                    if(controller.ExitCode!=0) throw new IOException(await errors);
                    await pipe.ConnectAsync(12000,startup.Token);
                }
                catch(Exception error)
                {
                    ConnectionLog.Event("controller_start_failed",error:error);
                    pipe.Dispose();
                    string detail=controller.HasExited?await errors:"Shared controller startup timed out.";
                    throw new LabException("controller_unavailable",detail.Length<=4096?detail:detail[..4096]);
                }
            }
            catch { pipe.Dispose(); throw; }
        }
        return pipe;
    }

    public static async Task ConnectAsync(string workspace,bool nativeExtension,bool underscoreTools=false,CancellationToken cancellation=default)
    {
        ConnectionLog.Event("connector_starting",new { pipe=PipeName(workspace),native_extension=nativeExtension,underscore_tools=underscoreTools });
        using var pipe=await ConnectControllerAsync(workspace,cancellation);
        using(var connection=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            ConnectionLog.Event("connector_connected",new { controller_process_id=ConnectionLog.Peer(pipe.SafePipeHandle,true) });
            byte modeByte=underscoreTools?(nativeExtension?(byte)4:(byte)3):(nativeExtension?(byte)1:(byte)0);
            await pipe.WriteAsync(new byte[]{modeByte},connection.Token);
            var incoming=CopyAsync(Console.OpenStandardInput(),pipe,"client_input",connection.Token);
            var outgoing=CopyAsync(pipe,Console.OpenStandardOutput(),"controller_output",connection.Token);
            var finished=await Task.WhenAny(incoming,outgoing);
            ConnectionLog.Event("connector_closing",new { trigger=finished==incoming?"client_input":"controller_output",state=finished.Status.ToString(),cancellation_requested=cancellation.IsCancellationRequested });
            connection.Cancel(); pipe.Dispose();
            // A console read may remain blocked when the remote controller exits.
            // Do not wait for client input after the remote output has closed.
            try { await outgoing; }
            catch(Exception error) when(error is OperationCanceledException or IOException or ObjectDisposedException) { }
            _=incoming.ContinueWith(task=>_ = task.Exception,TaskContinuationOptions.OnlyOnFaulted);
            ConnectionLog.Event("connector_closed");
        }
    }

    private static async Task CopyAsync(Stream source,Stream destination,string direction,CancellationToken cancellation)
    {
        long bytes=0;
        string stage="read";
        try
        {
            byte[] buffer=new byte[81920];
            while(true)
            {
                stage="read";
                int read=await source.ReadAsync(buffer,cancellation);
                if(read==0) break;
                stage="write";
                await destination.WriteAsync(buffer.AsMemory(0,read),cancellation); bytes+=read;
            }
            ConnectionLog.Event("stream_eof",new { direction,bytes });
        }
        catch(Exception error)
        {
            ConnectionLog.Event("stream_failed",new { direction,stage,bytes,cancellation_requested=cancellation.IsCancellationRequested },error);
            throw;
        }
    }

    public static async Task BootstrapAsync(string workspace)
    {
        var start=RuntimeSupport.ControllerStartInfo();
        start.ArgumentList.Add(typeof(SharedController).Assembly.Location);
        start.ArgumentList.Add("--shared-controller"); start.ArgumentList.Add(Path.GetFullPath(workspace));
        start.RedirectStandardInput=true; start.RedirectStandardOutput=true; start.RedirectStandardError=true;
        IsolateStandardHandles();
        using var process=Process.Start(start)??throw new LabException("controller_unavailable","Shared controller could not start.");
        ConnectionLog.Event("controller_spawned",new { controller_process_id=process.Id });
        process.StandardInput.Close();
        var errors=process.StandardError.ReadToEndAsync();
        using var ready=Client(PipeName(workspace));
        try { await ready.ConnectAsync(10000); ConnectionLog.Event("controller_ready",new { controller_process_id=process.Id }); }
        catch(TimeoutException)
        {
            string detail=process.HasExited?await errors:"Shared controller startup timed out.";
            throw new LabException("controller_unavailable",detail.Length<=4096?detail:detail[..4096]);
        }
    }

    public static async Task RunAsync(string workspace,CancellationToken cancellation=default)=>
        await RunCoreAsync(workspace,MaxConcurrentMcpSessions,cancellation);

    internal static async Task RunCoreAsync(string workspace,int maxMcpSessions,CancellationToken cancellation=default)
    {
        ConnectionLog.Event("controller_starting",new { pipe=PipeName(workspace) });
        await using var service=new LabService(workspace);
        ConnectionLog.Event("controller_started",new { workspace_id=service.Workspace.Workspace.Id });
        string name=PipeName(workspace);
        var sessions=new List<Task>();
        int[] activeMcpSessions=[0];
        long lastHeartbeat=Stopwatch.GetTimestamp();
        try
        {
            while(!cancellation.IsCancellationRequested)
            {
                if(Stopwatch.GetElapsedTime(lastHeartbeat)>=TimeSpan.FromSeconds(30))
                {
                    sessions.RemoveAll(task=>task.IsCompleted);
                    ConnectionLog.Event("controller_heartbeat",new { sessions=Volatile.Read(ref activeMcpSessions[0]),active_operations=service.HasActiveOperations });
                    lastHeartbeat=Stopwatch.GetTimestamp();
                }
                var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                idle.CancelAfter(TimeSpan.FromSeconds(5));
                try { await pipe.WaitForConnectionAsync(idle.Token); }
                catch(OperationCanceledException) when(!cancellation.IsCancellationRequested)
                {
                    pipe.Dispose(); sessions.RemoveAll(task=>task.IsCompleted);
                    if(sessions.Count==0&&!service.HasActiveOperations)
                    {
                        ConnectionLog.Event("controller_idle_exit"); return;
                    }
                    continue;
                }
                catch { pipe.Dispose(); throw; }
                sessions.RemoveAll(task=>task.IsCompleted);
                sessions.Add(ServeAsync(pipe,service,activeMcpSessions,maxMcpSessions,cancellation));
            }
        }
        catch(Exception error) { ConnectionLog.Event("controller_failed",error:error); throw; }
        finally
        {
            ConnectionLog.Event("controller_draining",new { sessions=Volatile.Read(ref activeMcpSessions[0]),active_operations=service.HasActiveOperations });
            await Task.WhenAll(sessions);
            ConnectionLog.Event("controller_stopped");
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe,LabService service,int[] activeMcpSessions,int maxMcpSessions,CancellationToken cancellation)
    {
        string session=Guid.NewGuid().ToString("N"),stage="handshake";
        bool countedMcpSession=false;
        ConnectionLog.Event("session_accepted",new { session_id=session,connector_process_id=ConnectionLog.Peer(pipe.SafePipeHandle,false) });
        using(pipe)
        {
            try
            {
                using var hello=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                hello.CancelAfter(TimeSpan.FromSeconds(5));
                byte[] mode=new byte[1]; await pipe.ReadExactlyAsync(mode,hello.Token);
                if(mode[0]==2)
                {
                    stage="cli_forward";
                    var cliRequest=await Frames.ReadAsync<CliForwardRequest>(pipe,cancellation);
                    if(cliRequest.SchemaVersion!=Wire.Version)
                        throw new LabException("schema_unsupported","Unsupported CLI forward schema.");
                    var cliReply=await CliCommands.ExecuteCapturedAsync(service,cliRequest.Args,cliRequest.StandardInput);
                    await Frames.WriteAsync(pipe,cliReply,cancellation);
                    return;
                }
                if(mode[0]>4)
                {
                    ConnectionLog.Event("session_rejected",new { session_id=session,reason="invalid_mode" }); return;
                }
                bool nativeExtension=mode[0] is 1 or 4;
                bool underscoreTools=mode[0] is 3 or 4;
                int active=Interlocked.Increment(ref activeMcpSessions[0]);
                countedMcpSession=true;
                if(active>maxMcpSessions)
                {
                    ConnectionLog.Event("session_rejected",new { session_id=session,reason="session_limit_exceeded",max_sessions=maxMcpSessions });
                    return;
                }
                ConnectionLog.Event("session_started",new { session_id=session,native_extension=nativeExtension,underscore_tools=underscoreTools });
                stage="mcp";
                var services=new ServiceCollection();
                services.AddLogging(logging=>logging.AddProvider(new ConnectionLog.Provider(session)));
                services.AddSingleton(service); services.AddSingleton<LabTools>();
                var release=await ReleaseUpdates.GetAsync();
                var builder=services.AddMcpServer(options=>ReleaseUpdates.Configure(options,release)).WithLabTools(nativeExtension,underscoreTools).WithResources<LabTools>();
                await using var provider=services.BuildServiceProvider();
                await using var server=McpServer.Create(new StreamServerTransport(pipe,pipe),
                    provider.GetRequiredService<IOptions<McpServerOptions>>().Value,serviceProvider:provider);
                await server.RunAsync(cancellation);
                ConnectionLog.Event("session_server_returned",new { session_id=session,cancellation_requested=cancellation.IsCancellationRequested });
            }
            catch(Exception error) when(error is IOException or OperationCanceledException or ObjectDisposedException
                or ModelContextProtocol.McpException or System.Text.Json.JsonException)
            { ConnectionLog.Event("session_disconnected",new { session_id=session,stage,cancellation_requested=cancellation.IsCancellationRequested },error); }
            catch(Exception error)
            { ConnectionLog.Event("session_failed",new { session_id=session,stage },error); throw; }
            finally
            {
                if(countedMcpSession) Interlocked.Decrement(ref activeMcpSessions[0]);
                ConnectionLog.Event("session_closed",new { session_id=session });
            }
        }
    }

    internal static async Task<CliForwardReply> ForwardCliAsync(string workspace,string[] args,string? standardInput,CancellationToken cancellation=default)
    {
        // Tool calls may accept background work. Its service must outlive this CLI process.
        using var pipe=await ConnectControllerAsync(workspace,cancellation);
        return await SendCliAsync(pipe,args,standardInput,cancellation);
    }

    internal static async Task<CliForwardReply?> TryForwardCliAsync(string workspace,string[] args,string? standardInput,CancellationToken cancellation=default)
    {
        string fullWorkspace=Path.GetFullPath(workspace);
        if(!Directory.Exists(fullWorkspace)||!IsControllerLockHeld(fullWorkspace))
            return null;
        using var pipe=Client(PipeName(fullWorkspace));
        try
        {
            await pipe.ConnectAsync(1000,cancellation);
        }
        catch(Exception e) when(e is TimeoutException or IOException or OperationCanceledException)
        {
            return null;
        }
        return await SendCliAsync(pipe,args,standardInput,cancellation);
    }

    private static async Task<CliForwardReply> SendCliAsync(NamedPipeClientStream pipe,string[] args,string? standardInput,CancellationToken cancellation)
    {
        await pipe.WriteAsync(new byte[]{2},cancellation);
        await Frames.WriteAsync(pipe,new CliForwardRequest(Wire.Version,args,standardInput),cancellation);
        return await Frames.ReadAsync<CliForwardReply>(pipe,cancellation);
    }
}

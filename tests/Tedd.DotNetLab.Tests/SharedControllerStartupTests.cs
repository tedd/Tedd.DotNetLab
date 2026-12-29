using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Host;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class SharedControllerStartupTests
{
    private static FileStream HoldControllerLock(string workspace)=>new(Path.Combine(workspace,"controller.lock"),
        FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read);

    [Fact,Case("IT-CTRL-START-001","FR-070","M7","Integration")]
    public async Task ConnectorWaitsForAnotherControllerThatIsStillValidatingItsCatalog()
    {
        using var workspace=new TestWorkspace(); using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var starting=await MachineMutex.AcquireAsync(SharedController.StartingName(workspace.Root),timeout.Token);
        using var held=HoldControllerLock(workspace.Root);
        var connecting=SharedController.ConnectControllerAsync(workspace.Root,timeout.Token);
        // Longer than the grace period that applies to a lock holder that is not starting.
        await Task.Delay(TimeSpan.FromSeconds(7),timeout.Token); Assert.False(connecting.IsCompleted);
        using var server=new NamedPipeServerStream(SharedController.PipeName(workspace.Root),PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var accepted=server.WaitForConnectionAsync(timeout.Token);
        using var pipe=await connecting; await accepted; Assert.True(pipe.IsConnected);
    }

    [Fact,Case("IT-CTRL-START-002","FR-070","M7","Integration")]
    public async Task LockHolderThatIsNotStartingFailsAfterTheShortGracePeriod()
    {
        using var workspace=new TestWorkspace(); using var held=HoldControllerLock(workspace.Root);
        var elapsed=Stopwatch.StartNew();
        var error=await Assert.ThrowsAsync<LabException>(()=>SharedController.ConnectControllerAsync(workspace.Root,CancellationToken.None));
        Assert.Equal("controller_unavailable",error.Code); Assert.Contains("lock is held",error.Message);
        Assert.True(elapsed.Elapsed<TimeSpan.FromSeconds(20),elapsed.Elapsed.ToString());
    }

    [Fact,Case("IT-CTRL-START-003","FR-070","M7","Integration")]
    public async Task ControllerSurvivesClientsThatLeaveBeforeTheyAreAccepted()
    {
        using var workspace=new TestWorkspace(); using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop=new CancellationTokenSource();
        var controller=Task.Run(()=>SharedController.RunCoreAsync(workspace.Root,SharedController.MaxConcurrentMcpSessions,stop.Token));
        try
        {
            var elapsed=Stopwatch.StartNew();
            for(int probe=0;probe<2000&&elapsed.Elapsed<TimeSpan.FromSeconds(15)&&!controller.IsCompleted;probe++)
            {
                using var client=new NamedPipeClientStream(".",SharedController.PipeName(workspace.Root),PipeDirection.InOut,
                    PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await Task.WhenAny(client.ConnectAsync(timeout.Token),controller);
            }
            Assert.False(controller.IsCompleted,controller.Exception?.ToString());
            string[] args=["call",workspace.Root,"lab.discover","--request","{\"action\":\"workspace\"}"];
            var reply=await SharedController.TryForwardCliAsync(workspace.Root,args,null,timeout.Token);
            Assert.NotNull(reply); Assert.Equal(0,reply.ExitCode);
        }
        finally
        {
            stop.Cancel();
            try { await controller.WaitAsync(TimeSpan.FromSeconds(20)); } catch(OperationCanceledException) { }
        }
    }

    [Fact,Case("IT-CTRL-START-004","FR-070","M7","Integration")]
    public async Task BootstrapReportsAnExitedControllerWithoutWaitingForTheStartLimit()
    {
        using var workspace=new TestWorkspace();
        await File.WriteAllTextAsync(Path.Combine(workspace.Root,"catalog.sqlite"),new string('x',8192));
        var start=RuntimeSupport.ControllerStartInfo();
        start.RedirectStandardInput=true; start.RedirectStandardOutput=true; start.RedirectStandardError=true;
        start.ArgumentList.Add(typeof(SharedController).Assembly.Location);
        start.ArgumentList.Add("--shared-bootstrap"); start.ArgumentList.Add(workspace.Root);
        var elapsed=Stopwatch.StartNew(); using var bootstrap=Process.Start(start)!;
        var output=bootstrap.StandardOutput.ReadToEndAsync(); var errors=bootstrap.StandardError.ReadToEndAsync();
        try
        {
            await bootstrap.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(1,bootstrap.ExitCode); Assert.Contains("catalog_",await errors); await output;
            Assert.True(elapsed.Elapsed<SharedController.ControllerStartLimit-TimeSpan.FromSeconds(10),elapsed.Elapsed.ToString());
        }
        finally { if(!bootstrap.HasExited) { bootstrap.Kill(true); await bootstrap.WaitForExitAsync(); } }
    }

    [Fact,Case("IT-CTRL-START-005","FR-070","M7","Integration")]
    public async Task ColdAndWarmCliCallsReuseSingleSharedControllerAndExitCleanlyWhenIdle()
    {
        using var workspace=new TestWorkspace();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string hostDll=Path.Combine(TestWorkspace.TaskRoot,"bin","Tedd.DotNetLab.Host","Release","net10.0","Tedd.DotNetLab.Host.dll");

        async Task<JsonDocument> RunCliAsync(string requestJson)
        {
            var start=RuntimeSupport.ControllerStartInfo();
            start.RedirectStandardOutput=true; start.RedirectStandardError=true;
            start.ArgumentList.Add(hostDll);
            start.ArgumentList.Add("call");
            start.ArgumentList.Add(workspace.Root);
            start.ArgumentList.Add("lab.discover");
            start.ArgumentList.Add("--request");
            start.ArgumentList.Add(requestJson);
            using var process=Process.Start(start)!;
            var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(25),timeout.Token);
                Assert.True(process.ExitCode==0,await stderr.WaitAsync(TimeSpan.FromSeconds(5),timeout.Token));
                return JsonDocument.Parse(await stdout.WaitAsync(TimeSpan.FromSeconds(5),timeout.Token));
            }
            finally { if(!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        }

        string logsDir=Path.Combine(workspace.Root,"logs");
        using(var cold=await RunCliAsync("{\"action\":\"workspace\"}"))
            Assert.Equal("ok",cold.RootElement.GetProperty("status").GetString());

        string[] logsAfterCold=Directory.GetFiles(logsDir,"shared-controller-*.jsonl");
        string controllerLog=Assert.Single(logsAfterCold);

        using(var warm=await RunCliAsync("{\"action\":\"lock_status\"}"))
        {
            Assert.Equal("ok",warm.RootElement.GetProperty("status").GetString());
            var data=warm.RootElement.GetProperty("data");
            Assert.Equal(MachineMutex.MeasurementName,data.GetProperty("mutex_name").GetString());
            Assert.True(data.TryGetProperty("available",out var available)&&available.ValueKind is JsonValueKind.True or JsonValueKind.False);
        }

        string[] logsAfterWarm=Directory.GetFiles(logsDir,"shared-controller-*.jsonl");
        Assert.Equal(controllerLog,Assert.Single(logsAfterWarm));

        // Wait for the shared controller's 5-second idle shutdown and lock release to complete cleanly.
        bool exitedCleanly=false;
        var wait=Stopwatch.StartNew();
        while(wait.Elapsed<TimeSpan.FromSeconds(20))
        {
            string text;
            using(var fs=new FileStream(controllerLog,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(fs))
                text=await reader.ReadToEndAsync(timeout.Token);
            if(text.Contains("\"event\":\"controller_idle_exit\"",StringComparison.Ordinal)&&
                text.Contains("\"event\":\"process_exit\"",StringComparison.Ordinal))
            {
                exitedCleanly=true;
                break;
            }
            await Task.Delay(200,timeout.Token);
        }
        Assert.True(exitedCleanly,"Expected shared controller to log clean idle shutdown.");
        while(File.Exists(Path.Combine(workspace.Root,"controller.lock"))&&wait.Elapsed<TimeSpan.FromSeconds(25))
        {
            try { using var unlocked=new FileStream(Path.Combine(workspace.Root,"controller.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None); break; }
            catch(IOException) { await Task.Delay(50,timeout.Token); }
        }
    }
}

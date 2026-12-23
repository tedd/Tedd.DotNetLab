using System.Diagnostics;
using System.IO.Pipes;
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
}

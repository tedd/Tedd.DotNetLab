using System.Diagnostics;
using Tedd.DotNetLab.Application;
using Tedd.DotNetLab.Collector.EventPipe;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class LaunchAndTriggeredCaptureTests
{
    private sealed class ShortStreamFactory(byte[] bytes) : ICaptureSessionFactory
    {
        public Task<ICaptureSession> OpenAsync(TargetIdentity target, CaptureProfile profile, CancellationToken cancellation) =>
            Task.FromResult<ICaptureSession>(new ShortSession(bytes));

        private sealed class ShortSession(byte[] data) : ICaptureSession
        {
            public Stream Stream { get; } = new MemoryStream(data, writable: false);
            public Task StopAsync(CancellationToken cancellation) => Task.CompletedTask;
            public void Dispose() => Stream.Dispose();
        }
    }

    [Fact, Case("UT-TRIGGER-POLICY-001", "FR-LAUNCH-CAPTURE", "M1", "Unit")]
    public void CaptureTriggerPolicy_ValidatesAllModesAndBounds()
    {
        new CaptureTriggerPolicy(CaptureTriggerMode.Immediate).Validate();
        new CaptureTriggerPolicy(CaptureTriggerMode.Delay, DelayMilliseconds: 250).Validate();
        new CaptureTriggerPolicy(CaptureTriggerMode.StdoutRegex, StdoutRegex: "READY").Validate();
        new CaptureTriggerPolicy(CaptureTriggerMode.EventSourceMarker, ProviderName: "MyApp.Events", EventName: "Frame").Validate();
        new CaptureTriggerPolicy(CaptureTriggerMode.Spike, GcPauseThresholdMilliseconds: 20.0).Validate();
        new CaptureTriggerPolicy(CaptureTriggerMode.Spike, AllocationBytesPerSecondThreshold: 10_000_000).Validate();

        Assert.Equal("invalid_request", Assert.Throws<LabException>(() => new CaptureTriggerPolicy(CaptureTriggerMode.StdoutRegex).Validate()).Code);
        Assert.Equal("invalid_request", Assert.Throws<LabException>(() => new CaptureTriggerPolicy(CaptureTriggerMode.EventSourceMarker).Validate()).Code);
        Assert.Equal("invalid_request", Assert.Throws<LabException>(() => new CaptureTriggerPolicy(CaptureTriggerMode.Spike).Validate()).Code);
    }

    [Fact, Case("UT-CAPTURE-PARTIAL-001", "FR-LAUNCH-CAPTURE", "M1", "Unit")]
    public async Task EventPipeCollector_AllowEarlyExit_LabelsShortStreamAsCompletedPartial()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        var target = new TargetIdentity("target-short", Environment.ProcessId, 1, "target-short", RuntimeSupport.Current, "X64");
        var collector = new EventPipeCollector(service.Catalog, service.Artifacts, new Targets(),
            new ShortStreamFactory([0x4E, 0x65, 0x74, 0x74, 0x72, 0x61, 0x63, 0x65]), service.Limits);

        var cap = await collector.CaptureAsync("op-early-1", target, "cpu-diagnostic", 30, CancellationToken.None,
            verifyTarget: false, allowEarlyExit: true);

        Assert.Equal(CaptureState.Incomplete, cap.State);
        Assert.Equal("stream_ended_before_requested_duration", cap.Reason);
        Assert.NotNull(cap.ArtifactId);
        Assert.Equal("completed_partial", cap.Quality?.Coverage);
    }

    private static string LocateBuiltDll(string project, string dllName)
    {
        string local = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", project, "Release", "net10.0", dllName));
        if (File.Exists(local)) return local;
        return Path.Combine(TestWorkspace.TaskRoot, "bin", project, "Release", "net10.0", dllName);
    }

    [Fact, Case("IT-LAUNCH-CAPTURE-001", "FR-LAUNCH-CAPTURE", "M7", "Integration")]
    public async Task LaunchCapture_LaunchesAndCapturesTargetWithImmediateTriggerAndQuality()
    {
        using var workspace = new TestWorkspace();
        await using var service = new LabService(workspace.Root);
        string workloadDll = LocateBuiltDll("LabWorkload", "LabWorkload.dll");

        var op = service.StartLaunchCapture(
            executablePath: workloadDll,
            profile: "cpu-diagnostic",
            durationSeconds: 2,
            idempotencyKey: "it-launch-cap-1",
            commandArgs: ["--harness", workspace.Root],
            trigger: new CaptureTriggerPolicy(CaptureTriggerMode.Immediate, PostTriggerSeconds: 2),
            allowEarlyExit: true,
            killProcessOnCaptureEnd: true,
            maximumProcessLifetimeSeconds: 30);

        var completed = await ServiceTests.Wait(service, op.Id);
        Assert.True(completed.State == OperationState.Completed, $"LaunchCapture failed: state={completed.State}, code={completed.ErrorCode}, detail={completed.ErrorDetail}");
        Assert.NotNull(completed.ResultId);

        var result = service.Catalog.Get<LaunchCaptureResult>(completed.ResultId!);
        Assert.True(result.TriggerFired);
        Assert.Equal("immediate", result.TriggerMode);
        Assert.NotNull(result.CaptureId);
        Assert.NotNull(result.ArtifactId);

        var capture = service.Catalog.Get<Capture>(result.CaptureId);
        Assert.NotNull(capture.BenchmarkQuality);
    }
}

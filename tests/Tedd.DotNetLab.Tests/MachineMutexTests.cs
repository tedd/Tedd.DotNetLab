using System.Diagnostics;
using Tedd.DotNetLab.Contracts;
using Xunit;

namespace Tedd.DotNetLab.Tests;

public sealed class MachineMutexTests
{
    [Fact, Case("UT-MACHINE-MUTEX-003", "FR-004,FR-015", "M1", "Unit")]
    public async Task PublicMutex_SerializesCallersProbesHeldCancelsCleanlyAndReleasesOnDispose()
    {
        string name = "dotnetlab-test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.False(MachineMutex.TryProbeHeld(name));

        var first = await MachineMutex.AcquireAsync(name, timeout.Token);
        try
        {
            Assert.True(MachineMutex.TryProbeHeld(name));

            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var blockedCancelled = MachineMutex.AcquireAsync(name, cancelled.Token);
            var waiter = MachineMutex.AcquireAsync(name, timeout.Token);

            await Task.Delay(80, timeout.Token);
            Assert.False(blockedCancelled.IsCompleted);
            Assert.False(waiter.IsCompleted);

            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockedCancelled);

            // Cancelling one waiter must not release the current owner's lock.
            Assert.True(MachineMutex.TryProbeHeld(name));
            Assert.False(waiter.IsCompleted);

            // Dispose is idempotent and releases ownership synchronously.
            first.Dispose();
            first.Dispose();

            using var second = await waiter.WaitAsync(timeout.Token);
            Assert.True(MachineMutex.TryProbeHeld(name));
            second.Dispose();
            Assert.False(MachineMutex.TryProbeHeld(name));
        }
        finally
        {
            first.Dispose();
        }
    }

    [Fact, Case("UT-MACHINE-MUTEX-004", "FR-004,FR-015", "M1", "Unit")]
    public async Task FileLockBackend_SerializesCallersProbesHeldCancelsCleanlyAndReleasesOnDispose()
    {
        using var workspace = new TestWorkspace();
        string lockDir = Path.Combine(workspace.Root, "locks");
        string name = "dotnetlab-controller-" + new string('a', 32) + "-starting";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.False(MachineMutex.TryProbeFileLockHeld(name, lockDir));
        Assert.False(Directory.Exists(lockDir));

        var first = await MachineMutex.AcquireFileLockAsync(name, lockDir, timeout.Token);
        try
        {
            Assert.True(MachineMutex.TryProbeFileLockHeld(name, lockDir));

            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var blockedCancelled = MachineMutex.AcquireFileLockAsync(name, lockDir, cancelled.Token);
            var waiter = MachineMutex.AcquireFileLockAsync(name, lockDir, timeout.Token);

            await Task.Delay(80, timeout.Token);
            Assert.False(blockedCancelled.IsCompleted);
            Assert.False(waiter.IsCompleted);

            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockedCancelled);

            Assert.True(MachineMutex.TryProbeFileLockHeld(name, lockDir));
            Assert.False(waiter.IsCompleted);

            first.Dispose();
            first.Dispose();

            using var second = await waiter.WaitAsync(timeout.Token);
            Assert.True(MachineMutex.TryProbeFileLockHeld(name, lockDir));
            second.Dispose();
            Assert.False(MachineMutex.TryProbeFileLockHeld(name, lockDir));
        }
        finally
        {
            first.Dispose();
        }
    }

    [Fact, Case("UT-MACHINE-MUTEX-005", "FR-004,FR-015", "M1", "Unit")]
    public async Task FileLockBackend_AllowsDistinctNamesConcurrentlyAndHonorsPreCanceledToken()
    {
        using var workspace = new TestWorkspace();
        string lockDir = Path.Combine(workspace.Root, "locks");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MachineMutex.AcquireFileLockAsync("pre-canceled", lockDir, preCanceled.Token));
        Assert.False(MachineMutex.TryProbeFileLockHeld("pre-canceled", lockDir));

        string startup = "dotnetlab-controller-" + new string('b', 120) + "/startup";
        string starting = "dotnetlab-controller-" + new string('b', 120) + "/starting";
        using var first = await MachineMutex.AcquireFileLockAsync(startup, lockDir, timeout.Token);
        using var second = await MachineMutex.AcquireFileLockAsync(starting, lockDir, timeout.Token);
        Assert.True(MachineMutex.TryProbeFileLockHeld(startup, lockDir));
        Assert.True(MachineMutex.TryProbeFileLockHeld(starting, lockDir));
    }

    [Fact, Case("IT-MACHINE-MUTEX-006", "FR-004,FR-015", "M1", "Integration")]
    public async Task AbruptOwnerTerminationReleasesLockAutomaticallyForOtherProcesses()
    {
        string mutexName = "dotnetlab-test-kill-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var start = RuntimeSupport.StartInfo(RuntimeSupport.Current);
        start.ArgumentList.Add(Path.Combine(TestWorkspace.TaskRoot, "bin", "Tedd.DotNetLab.ControllerFault", "Release", "net10.0", "Tedd.DotNetLab.ControllerFault.dll"));
        start.ArgumentList.Add("--measurement-mutex-worker");
        start.ArgumentList.Add(mutexName);
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;

        using var worker = Process.Start(start)!;
        try
        {
            Assert.Equal("acquired", await worker.StandardOutput.ReadLineAsync(timeout.Token));
            Assert.True(MachineMutex.TryProbeHeld(mutexName));

            var waiter = MachineMutex.AcquireAsync(mutexName, timeout.Token);
            await Task.Delay(80, timeout.Token);
            Assert.False(waiter.IsCompleted);

            // Forcefully kill the owning process (TerminateProcess / SIGKILL).
            worker.Kill(true);
            await worker.WaitForExitAsync(timeout.Token);

            using var acquired = await waiter.WaitAsync(timeout.Token);
            Assert.True(MachineMutex.TryProbeHeld(mutexName));
            acquired.Dispose();
            Assert.False(MachineMutex.TryProbeHeld(mutexName));
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(true);
                await worker.WaitForExitAsync();
            }
        }
    }
}

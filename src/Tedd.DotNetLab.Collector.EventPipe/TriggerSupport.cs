using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Collector.EventPipe;

public static class RawEventPipeSessions
{
    public static async Task<EventPipeSession> StartWatcherAsync(int processId, IReadOnlyList<ProviderSpec> providers, int bufferMiB, CancellationToken cancellation)
    {
        var list = providers.Select(p => new EventPipeProvider(p.Name, (EventLevel)p.Level,
            p.Keywords, new Dictionary<string, string>(p.Arguments))).ToArray();
        return await new DiagnosticsClient(processId).StartEventPipeSessionAsync(list, requestRundown: false, circularBufferMB: bufferMiB, cancellation);
    }

    public static async Task WaitForPublishedProcessAsync(Process process, TimeSpan timeout, CancellationToken cancellation)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            cancellation.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new LabException("process_exited", $"Launched process exited (code {process.ExitCode}) before diagnostics IPC port became available.");
            if (DiagnosticsClient.GetPublishedProcesses().Contains(process.Id))
                return;
            await Task.Delay(10, cancellation);
        }
        throw new LabException("target_gone", $"Timed out after {timeout.TotalSeconds:F1}s waiting for launched process {process.Id} diagnostics port.");
    }
}

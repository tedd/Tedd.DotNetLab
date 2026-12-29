using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Tedd.DotNetLab.Collector.EventPipe;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Domain;

namespace Tedd.DotNetLab.Application;

public sealed partial class LabService
{
    public Operation StartLaunchCapture(
        string executablePath,
        string profile,
        int durationSeconds,
        string idempotencyKey,
        IReadOnlyList<string>? commandArgs = null,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CaptureTriggerPolicy? trigger = null,
        bool allowEarlyExit = true,
        IReadOnlyList<ProviderSpec>? extraProviders = null,
        bool killProcessOnCaptureEnd = true,
        int maximumProcessLifetimeSeconds = 300)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
            throw new LabException("invalid_path", "Field 'executable_path' must be an existing fully qualified .NET executable or .dll.");
        if (workingDirectory is not null && (!Path.IsPathFullyQualified(workingDirectory) || !Directory.Exists(workingDirectory)))
            throw new LabException("invalid_path", "Field 'working_directory' must be an existing fully qualified directory.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new LabException("invalid_request", "Field 'idempotency_key' must be 1..128 characters.");
        var resolvedProfile = Profiles.Resolve(profile);
        if (resolvedProfile.Providers.Count == 0)
            throw new LabException("invalid_profile", $"Profile '{profile}' has no EventPipe providers; choose a diagnostic profile.");
        if (durationSeconds < 1 || durationSeconds > Limits.MaximumDurationSeconds)
            throw new LabException("invalid_plan", $"Field 'duration_seconds' must be in [1, {Limits.MaximumDurationSeconds}].");
        if (maximumProcessLifetimeSeconds < durationSeconds || maximumProcessLifetimeSeconds > Math.Max(600, Limits.MaximumDurationSeconds))
            throw new LabException("invalid_plan", "Field 'maximum_process_lifetime_seconds' must be >= duration_seconds and <= workspace policy.");
        if (commandArgs is { Count: > 64 })
            throw new LabException("invalid_request", "Field 'command_args' cannot exceed 64 arguments.");
        ValidateExtraProviders(extraProviders);

        var effectiveTrigger = trigger ?? new CaptureTriggerPolicy(Mode: CaptureTriggerMode.Immediate, PostTriggerSeconds: durationSeconds);
        effectiveTrigger.Validate();
        Regex? stdoutMatcher = null;
        if (effectiveTrigger.Mode == CaptureTriggerMode.StdoutRegex)
        {
            try { stdoutMatcher = new Regex(effectiveTrigger.StdoutRegex!, RegexOptions.Compiled, TimeSpan.FromMilliseconds(250)); }
            catch (ArgumentException e) { throw new LabException("invalid_request", $"Invalid trigger.stdout_regex: {e.Message}"); }
        }

        string fullExe = Path.GetFullPath(executablePath);
        string requestHash = Wire.Hash(new
        {
            fullExe, profile_hash = resolvedProfile.Hash, durationSeconds, commandArgs, workingDirectory,
            environment, effectiveTrigger, allowEarlyExit, extraProviders, killProcessOnCaptureEnd, maximumProcessLifetimeSeconds
        });
        string scopeId = "launch-cap-" + Wire.Hash(new { requestHash, idempotencyKey })[..24];
        var leaseTarget = new TargetIdentity(scopeId, 0, 0, scopeId, RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);

        return Start("launch_capture", leaseTarget, idempotencyKey, requestHash, async (op, cancellation) =>
        {
            using var permit = await activityScheduler.EnterMeasurementAsync(op.Id, "launch_capture", BenchmarkLoadMode.Quiet, cancellation);
            using var overallDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            overallDeadline.CancelAfter(TimeSpan.FromSeconds(maximumProcessLifetimeSeconds));

            // Merge trigger's custom EventSource provider into extraProviders so it is recorded in the trace too.
            var mergedExtra = MergeTriggerProvider(extraProviders, effectiveTrigger);

            bool isManagedDll = fullExe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            ProcessStartInfo start;
            if (isManagedDll)
            {
                string configPath = Path.ChangeExtension(fullExe, ".runtimeconfig.json");
                if (!File.Exists(configPath))
                    throw new LabException("invalid_build", "Managed .dll requires adjacent .runtimeconfig.json.");
                var (runtimeVersion, rollForward) = ReadRuntimeConfig(configPath);
                start = RuntimeSupport.StartInfo(runtimeVersion, rollForward, out _);
                start.ArgumentList.Add(fullExe);
            }
            else
            {
                start = new ProcessStartInfo(fullExe) { UseShellExecute = false };
            }
            start.WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(fullExe)!;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            if (commandArgs is not null)
                foreach (string arg in commandArgs) start.ArgumentList.Add(arg);
            if (environment is not null)
                foreach (var kv in environment) start.Environment[kv.Key] = kv.Value;

            // Ensure diagnostics are enabled for the launched target!
            start.Environment["DOTNET_EnableDiagnostics"] = "1";
            start.Environment["DOTNET_EnableEventPipe"] = "1";

            var stdoutBuf = new StringBuilder();
            var stderrBuf = new StringBuilder();
            var stdoutTriggerTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var outputCancel = new CancellationTokenSource();
            using var process = new Process { StartInfo = start };
            Task? stdoutPump = null, stderrPump = null;
            bool started = false;

            try
            {
                var sw = Stopwatch.StartNew();
                if (!process.Start())
                    throw new LabException("process_start_failed", "Target process could not be launched.");
                started = true;

                long startTicks = ProcessIdentity.StartTimeUtcTicks(process);
                string launchedTargetId = "target-" + Wire.Hash(new { pid = process.Id, start = startTicks })[..24];
                var targetIdentity = new TargetIdentity(launchedTargetId, process.Id, startTicks, launchedTargetId, RuntimeSupport.Current, RuntimeSupport.ProcessArchitectureName);

                stdoutPump = PumpBoundedLinesAsync(process.StandardOutput, stdoutBuf, stdoutMatcher, stdoutTriggerTcs, outputCancel.Token);
                stderrPump = PumpBoundedLinesAsync(process.StandardError, stderrBuf, stdoutMatcher, stdoutTriggerTcs, outputCancel.Token);

                bool triggerFired = false;
                string? triggerDetail = null;
                double? triggerTimeMs = null;
                Tedd.DotNetLab.Contracts.Capture capture;
                BenchmarkQualitySummary? qualitySummary = null;

                var noiseCapture = BeginHostNoiseCapture(process.Id);
                Func<string, BenchmarkQualitySummary?> finalizeQuality = capId =>
                {
                    qualitySummary = FinalizeBenchmarkQuality(op.Id, capId, "launch_capture", BenchmarkLoadMode.Quiet, permit, noiseCapture,
                        new TimingNoiseMetrics(0, null, null, null, null, 0, null, null, 0, 0, 0, 0, null, null));
                    return qualitySummary;
                };

                if (effectiveTrigger.Mode == CaptureTriggerMode.Immediate)
                {
                    await RawEventPipeSessions.WaitForPublishedProcessAsync(process, TimeSpan.FromSeconds(15), overallDeadline.Token);
                    triggerFired = true;
                    triggerTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                    triggerDetail = "immediate_launch_attach";

                    capture = await new EventPipeCollector(Catalog, Artifacts, targets, new EventPipeSessionFactory(), Limits)
                        .CaptureAsync(op.Id, targetIdentity, profile, durationSeconds, overallDeadline.Token,
                            verifyTarget: false, stopRequested: jobs[op.Id].Stop.Task,
                            allowEarlyExit: allowEarlyExit, extraProviders: mergedExtra, finalizeQuality: finalizeQuality);
                }
                else if (effectiveTrigger.Mode == CaptureTriggerMode.Delay)
                {
                    if (effectiveTrigger.DelayMilliseconds > 0)
                    {
                        var exitTask = process.WaitForExitAsync(overallDeadline.Token);
                        var delayTask = Task.Delay(effectiveTrigger.DelayMilliseconds, overallDeadline.Token);
                        var done = await Task.WhenAny(exitTask, delayTask);
                        if (done == exitTask)
                            throw new LabException("process_exited", $"Launched process exited (code {process.ExitCode}) before trigger delay of {effectiveTrigger.DelayMilliseconds} ms elapsed.");
                    }
                    triggerFired = true;
                    triggerTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                    triggerDetail = $"delay_{effectiveTrigger.DelayMilliseconds}ms";

                    capture = await new EventPipeCollector(Catalog, Artifacts, targets, new EventPipeSessionFactory(), Limits)
                        .CaptureAsync(op.Id, targetIdentity, profile, durationSeconds, overallDeadline.Token,
                            verifyTarget: false, stopRequested: jobs[op.Id].Stop.Task,
                            allowEarlyExit: allowEarlyExit, extraProviders: mergedExtra, finalizeQuality: finalizeQuality);
                }
                else if (effectiveTrigger.Mode == CaptureTriggerMode.StdoutRegex)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(overallDeadline.Token);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(effectiveTrigger.MaximumWaitSeconds));
                    var exitTask = process.WaitForExitAsync(waitCts.Token);
                    var first = await Task.WhenAny(stdoutTriggerTcs.Task, exitTask, Task.Delay(Timeout.Infinite, waitCts.Token));
                    if (first == stdoutTriggerTcs.Task)
                    {
                        triggerFired = true;
                        triggerTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                        triggerDetail = stdoutTriggerTcs.Task.Result;
                    }
                    else if (first == exitTask)
                    {
                        throw new LabException("trigger_not_fired", $"Process exited (code {process.ExitCode}) before stdout matched '{effectiveTrigger.StdoutRegex}'.");
                    }
                    else
                    {
                        throw new LabException("trigger_timeout", $"Timed out after {effectiveTrigger.MaximumWaitSeconds}s waiting for stdout regex '{effectiveTrigger.StdoutRegex}'.");
                    }

                    int capSeconds = effectiveTrigger.PostTriggerSeconds > 0 ? effectiveTrigger.PostTriggerSeconds : durationSeconds;
                    capture = await new EventPipeCollector(Catalog, Artifacts, targets, new EventPipeSessionFactory(), Limits)
                        .CaptureAsync(op.Id, targetIdentity, profile, capSeconds, overallDeadline.Token,
                            verifyTarget: false, stopRequested: jobs[op.Id].Stop.Task,
                            allowEarlyExit: allowEarlyExit, extraProviders: mergedExtra, finalizeQuality: finalizeQuality);
                }
                else
                {
                    // EventSourceMarker or Spike: start capture immediately (retaining pre-trigger context!) and stop PostTriggerSeconds after trigger fires!
                    await WaitForDiagnosticsPortReadyAsync(process, overallDeadline.Token);
                    var triggerStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(overallDeadline.Token);
                    var manualStop = jobs[op.Id].Stop.Task;
                    var combinedStop = Task.WhenAny(triggerStop.Task, manualStop);
                    int maxCapSeconds = Math.Min(Limits.MaximumDurationSeconds, effectiveTrigger.MaximumWaitSeconds + effectiveTrigger.PostTriggerSeconds);

                    var watcherTask = WatchEventPipeTriggerAsync(process.Id, effectiveTrigger, sw, triggerStop, watcherCts.Token);
                    try
                    {
                        capture = await new EventPipeCollector(Catalog, Artifacts, targets, new EventPipeSessionFactory(), Limits)
                            .CaptureAsync(op.Id, targetIdentity, profile, maxCapSeconds, overallDeadline.Token,
                                verifyTarget: false, stopRequested: combinedStop,
                                allowEarlyExit: allowEarlyExit, extraProviders: mergedExtra, finalizeQuality: finalizeQuality);
                    }
                    finally
                    {
                        watcherCts.Cancel();
                        try
                        {
                            var watchResult = await watcherTask.WaitAsync(TimeSpan.FromSeconds(3));
                            triggerFired = watchResult.Fired;
                            triggerDetail = watchResult.Detail;
                            triggerTimeMs = watchResult.TriggerTimeMs;
                        }
                        catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException) { }
                    }
                }

                qualitySummary ??= capture.BenchmarkQuality;

                bool exitedEarly = process.HasExited;
                int? exitCode = exitedEarly ? process.ExitCode : null;

                if (killProcessOnCaptureEnd && !process.HasExited)
                {
                    try { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                }
                else if (!process.HasExited)
                {
                    try { await process.WaitForExitAsync(overallDeadline.Token).WaitAsync(TimeSpan.FromSeconds(5), overallDeadline.Token); exitCode = process.ExitCode; }
                    catch (TimeoutException) { }
                }
                outputCancel.Cancel();
                foreach (var pump in new[] { stdoutPump, stderrPump })
                    if (pump is not null) { try { await pump.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException) { } }

                string? stdoutArtifactId = null;
                if (stdoutBuf.Length > 0 || stderrBuf.Length > 0)
                {
                    var outArt = await Artifacts.WriteJsonAsync(op.Id + "-stdio", new
                    {
                        stdout = stdoutBuf.ToString(),
                        stderr = stderrBuf.ToString()
                    }, "launch-capture-stdio/v1");
                    Upsert(outArt.Id, "artifact", outArt);
                    stdoutArtifactId = outArt.Id;
                }

                AnalysisIndex? analysis = null;
                if (capture.ArtifactId is not null)
                    analysis = await AnalyzeSafelyAsync(capture.Id, overallDeadline.Token);

                bool completedOk = capture.State == CaptureState.Sealed ||
                    (allowEarlyExit && capture.State == CaptureState.Incomplete && capture.ArtifactId is not null &&
                     capture.Reason == "stream_ended_before_requested_duration");

                var launchResult = new LaunchCaptureResult(
                    Wire.Id("launch-cap"), op.Id, capture.Id, capture.State,
                    capture.Quality?.Coverage ?? "partial",
                    triggerFired, effectiveTrigger.Mode.ToString().ToLowerInvariant(),
                    triggerDetail, triggerTimeMs, process.Id, exitCode, exitedEarly,
                    capture.ArtifactId, stdoutArtifactId, analysis?.Id, qualitySummary, DateTimeOffset.UtcNow);
                Catalog.Put(launchResult.Id, "launch_capture_result", launchResult);
                Catalog.Transition(op.Id, completedOk ? OperationState.Completed : OperationState.Failed,
                    launchResult.Id, completedOk ? null : capture.Reason);
                return true;
            }
            finally
            {
                try { if (started && !process.HasExited) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                outputCancel.Cancel();
                foreach (var pump in new[] { stdoutPump, stderrPump })
                    if (pump is not null) { try { await pump; } catch (Exception e) when (e is OperationCanceledException or IOException) { } }
            }
        });
    }

    internal static void ValidateExtraProviders(IReadOnlyList<ProviderSpec>? extraProviders)
    {
        if (extraProviders is null) return;
        if (extraProviders.Count > 8)
            throw new LabException("invalid_request", "At most 8 extra_providers may be supplied per capture.");
        foreach (var p in extraProviders)
        {
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 256 || p.Name.Any(char.IsControl))
                throw new LabException("invalid_request", "Each extra_providers[].name must be 1..256 printable characters.");
            if (p.Level is < 0 or > 5)
                throw new LabException("invalid_request", $"extra_providers['{p.Name}'].level must be in [0, 5].");
        }
    }

    internal static IReadOnlyList<ProviderSpec>? MergeTriggerProvider(IReadOnlyList<ProviderSpec>? extraProviders, CaptureTriggerPolicy? trigger)
    {
        if (trigger is not { Mode: CaptureTriggerMode.EventSourceMarker } || string.IsNullOrWhiteSpace(trigger.ProviderName))
            return extraProviders;
        var list = extraProviders is null ? new List<ProviderSpec>() : new List<ProviderSpec>(extraProviders);
        if (!list.Any(p => p.Name.Equals(trigger.ProviderName, StringComparison.OrdinalIgnoreCase)))
            list.Add(new ProviderSpec(trigger.ProviderName, -1L, 5, new Dictionary<string, string>()));
        return list;
    }

    private static async Task WaitForDiagnosticsPortReadyAsync(Process process, CancellationToken cancellation)
    {
        // Give newly launched .NET process up to 3s to initialize its diagnostics IPC pipe.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(3))
        {
            cancellation.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new LabException("process_exited", $"Launched process exited (code {process.ExitCode}) before diagnostics port became ready.");
            if (Microsoft.Diagnostics.NETCore.Client.DiagnosticsClient.GetPublishedProcesses().Contains(process.Id))
                return;
            await Task.Delay(50, cancellation);
        }
    }

    private static async Task PumpBoundedLinesAsync(StreamReader reader, StringBuilder buffer, Regex? matcher,
        TaskCompletionSource<string> matchTcs, CancellationToken cancellation)
    {
        const int maxChars = 1_048_576;
        while (!cancellation.IsCancellationRequested)
        {
            string? line;
            try { line = await reader.ReadLineAsync(cancellation); }
            catch (OperationCanceledException) { break; }
            if (line is null) break;
            if (buffer.Length + line.Length + 1 <= maxChars)
                buffer.AppendLine(line);
            if (matcher is not null && !matchTcs.Task.IsCompleted)
            {
                try
                {
                    if (matcher.IsMatch(line))
                        matchTcs.TrySetResult(line.Length <= 256 ? line : line[..256]);
                }
                catch (RegexMatchTimeoutException) { }
            }
        }
    }

    internal static async Task<(bool Fired, string? Detail, double? TriggerTimeMs)> WatchEventPipeTriggerAsync(
        int processId, CaptureTriggerPolicy trigger, Stopwatch elapsed, TaskCompletionSource stopCaptureTcs, CancellationToken cancellation)
    {
        var watcherProviders = new List<ProviderSpec>();
        if (trigger.Mode == CaptureTriggerMode.EventSourceMarker && !string.IsNullOrWhiteSpace(trigger.ProviderName))
            watcherProviders.Add(new ProviderSpec(trigger.ProviderName, -1L, 5, new Dictionary<string, string>()));
        else
            watcherProviders.Add(new ProviderSpec("Microsoft-Windows-DotNETRuntime", 0x1 | 0x80000, 5, new Dictionary<string, string>()));

        try
        {
            using var session = await RawEventPipeSessions.StartWatcherAsync(processId, watcherProviders, bufferMiB: 16, cancellation);
            bool fired = false;
            string? detail = null;
            double? triggerMs = null;

            using var reg = cancellation.Register(() => { try { session.Stop(); } catch { } });
            await Task.Run(() =>
            {
                using var source = new EventPipeEventSource(session.EventStream);
                double? gcStartMs = null;
                var allocWindow = new Queue<(double TimeMs, long Bytes)>();
                long allocWindowSum = 0;

                void Fire(string reason)
                {
                    if (fired) return;
                    fired = true;
                    detail = reason;
                    triggerMs = Math.Round(elapsed.Elapsed.TotalMilliseconds, 2);
                    _ = Task.Delay(TimeSpan.FromSeconds(trigger.PostTriggerSeconds), cancellation)
                        .ContinueWith(_ => stopCaptureTcs.TrySetResult(), TaskScheduler.Default);
                    try { session.Stop(); } catch { }
                }

                if (trigger.Mode == CaptureTriggerMode.EventSourceMarker)
                {
                    source.Dynamic.All += e =>
                    {
                        if (fired) return;
                        if (!e.ProviderName.Equals(trigger.ProviderName, StringComparison.OrdinalIgnoreCase)) return;
                        if (!string.IsNullOrEmpty(trigger.EventName) &&
                            !e.EventName.Contains(trigger.EventName, StringComparison.OrdinalIgnoreCase)) return;
                        Fire($"event:{e.ProviderName}/{e.EventName}");
                    };
                }
                else if (trigger.Mode == CaptureTriggerMode.Spike)
                {
                    var clr = new ClrTraceEventParser(source);
                    if (trigger.GcPauseThresholdMilliseconds is double gcThresh)
                    {
                        clr.GCStart += e => { gcStartMs = e.TimeStampRelativeMSec; };
                        clr.GCStop += e =>
                        {
                            if (gcStartMs is double s)
                            {
                                double pause = e.TimeStampRelativeMSec - s;
                                gcStartMs = null;
                                if (pause >= gcThresh)
                                    Fire($"gc_pause:{pause:F1}ms>={gcThresh:F1}ms");
                            }
                        };
                    }
                    if (trigger.AllocationBytesPerSecondThreshold is long allocThresh)
                    {
                        clr.GCAllocationTick += e =>
                        {
                            if (fired) return;
                            double now = e.TimeStampRelativeMSec;
                            allocWindow.Enqueue((now, e.AllocationAmount64));
                            allocWindowSum += e.AllocationAmount64;
                            while (allocWindow.Count > 0 && now - allocWindow.Peek().TimeMs > 1000.0)
                                allocWindowSum -= allocWindow.Dequeue().Bytes;
                            if (allocWindowSum >= allocThresh)
                                Fire($"alloc_rate:{allocWindowSum}B/s>={allocThresh}B/s");
                        };
                    }
                }
                source.Process();
            }, CancellationToken.None);

            return (fired, detail, triggerMs);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return (false, $"watcher_stopped:{e.GetType().Name}", null);
        }
    }
}

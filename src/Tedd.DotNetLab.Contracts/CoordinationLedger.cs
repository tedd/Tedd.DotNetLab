using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tedd.DotNetLab.Contracts;

/// <summary>
/// Lightweight, crash-safe, best-effort cross-process coordination ledger stored alongside the
/// OS-wide <see cref="MachineMutex"/>. Never blocks measurements and never throws on I/O errors;
/// the named OS mutex remains the authoritative synchronization primitive.
/// </summary>
public sealed class CoordinationLedger
{
    private const string ActiveHolderFile = "active-holder.json";
    private const string LastConcurrentTicksFile = "last-concurrent-utc-ticks.txt";
    private const string ConcurrentPrefix = "concurrent-";

    private readonly string? directory;
    private readonly long currentProcessStartTicks;

    public static CoordinationLedger Default { get; } = new(ResolveDefaultDirectory(MachineMutex.MeasurementName));

    public CoordinationLedger(string? directory)
    {
        this.directory = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
        currentProcessStartTicks = TryCurrentProcessStartTicks();
    }

    public static CoordinationLedger ForMutex(string mutexName) =>
        mutexName == MachineMutex.MeasurementName ? Default : new(ResolveDefaultDirectory(mutexName));

    public void WriteActiveHolder(CoordinationHolder holder)
    {
        if (directory is null) return;
        try
        {
            Directory.CreateDirectory(directory);
            WriteAtomically(Path.Combine(directory, ActiveHolderFile), Wire.Serialize(holder));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void ClearActiveHolder(int processId, long startUtcTicks, string? operationId)
    {
        if (directory is null) return;
        try
        {
            string path = Path.Combine(directory, ActiveHolderFile);
            if (!File.Exists(path)) return;
            var current = TryReadHolder(path);
            if (current is null ||
                (current.ProcessId == processId && current.ProcessStartUtcTicks == startUtcTicks &&
                 (operationId is null || current.OperationId == operationId)))
            {
                TryDelete(path);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public CoordinationHolder? ReadActiveHolder()
    {
        if (directory is null) return null;
        try
        {
            string path = Path.Combine(directory, ActiveHolderFile);
            if (!File.Exists(path)) return null;
            var holder = TryReadHolder(path);
            if (holder is null) return null;
            if (!IsProcessAlive(holder.ProcessId, holder.ProcessStartUtcTicks))
            {
                TryDelete(path);
                return null;
            }
            return holder;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public IDisposable RegisterConcurrent(string? operationId, string? operationKind)
    {
        if (directory is null) return NoopDisposable.Instance;
        string markerPath = Path.Combine(directory, $"{ConcurrentPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        try
        {
            Directory.CreateDirectory(directory);
            var holder = new CoordinationHolder(
                Environment.ProcessId,
                currentProcessStartTicks,
                operationId,
                operationKind,
                BenchmarkLoadMode.UnderLoad,
                "concurrent",
                DateTimeOffset.UtcNow);
            WriteAtomically(markerPath, Wire.Serialize(holder));
            TouchConcurrentWatermark();
            return new ConcurrentMarker(this, markerPath);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return NoopDisposable.Instance; }
    }

    public int CountActiveConcurrent(string? excludeOperationId = null)
    {
        if (directory is null || !Directory.Exists(directory)) return 0;
        int live = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, ConcurrentPrefix + "*.json"))
            {
                var holder = TryReadHolder(path);
                if (holder is null) continue;
                if (!IsProcessAlive(holder.ProcessId, holder.ProcessStartUtcTicks))
                {
                    TryDelete(path);
                    continue;
                }
                if (excludeOperationId is not null &&
                    holder.ProcessId == Environment.ProcessId &&
                    holder.OperationId == excludeOperationId)
                {
                    continue;
                }
                live++;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return live;
    }

    public bool DetectedConcurrentOverlapSince(long startUtcTicks, string? excludeOperationId = null)
    {
        if (CountActiveConcurrent(excludeOperationId) > 0) return true;
        return ReadLastConcurrentUtcTicks() >= startUtcTicks;
    }

    public long ReadLastConcurrentUtcTicks()
    {
        if (directory is null) return 0;
        try
        {
            string path = Path.Combine(directory, LastConcurrentTicksFile);
            if (!File.Exists(path)) return 0;
            string text = File.ReadAllText(path).Trim();
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ? ticks : 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return 0; }
    }

    private void TouchConcurrentWatermark()
    {
        if (directory is null) return;
        try
        {
            Directory.CreateDirectory(directory);
            WriteAtomically(
                Path.Combine(directory, LastConcurrentTicksFile),
                DateTimeOffset.UtcNow.UtcTicks.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    private sealed class ConcurrentMarker(CoordinationLedger ledger, string path) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            ledger.TouchConcurrentWatermark();
            TryDelete(path);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private static CoordinationHolder? TryReadHolder(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            return Wire.Deserialize<CoordinationHolder>(json);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    private static void WriteAtomically(string destination, string content)
    {
        string dir = Path.GetDirectoryName(destination)!;
        string temp = Path.Combine(dir, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    private static bool IsProcessAlive(int pid, long expectedStartTicks)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            if (expectedStartTicks <= 0) return true;
            long actual = ProcessIdentity.StartTimeUtcTicks(proc);
            return actual == expectedStartTicks;
        }
        catch (ArgumentException) { return false; }
        catch (LabException e) when (e.Code == "target_gone") { return false; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return true; }
    }

    public static long TryCurrentProcessStartTicks()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return ProcessIdentity.StartTimeUtcTicks(proc);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return 0; }
    }

    private static string? ResolveDefaultDirectory(string mutexName)
    {
        try
        {
            string slug = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mutexName)))[..16];
            string? overrideRoot = Environment.GetEnvironmentVariable("DOTNETLAB_COORDINATION_DIR");
            if (!string.IsNullOrWhiteSpace(overrideRoot) && Path.IsPathFullyQualified(overrideRoot))
                return Path.Combine(Path.GetFullPath(overrideRoot), slug);

            string baseDir;
            if (OperatingSystem.IsWindows())
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(localAppData)) return null;
                baseDir = Path.Combine(localAppData, "Tedd.DotNetLab", "coordination", slug);
            }
            else
            {
                string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                if (!string.IsNullOrEmpty(xdg) && Path.IsPathFullyQualified(xdg))
                    baseDir = Path.Combine(xdg, "dotnetlab", "coordination", slug);
                else
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrEmpty(home)) return null;
                    baseDir = Path.Combine(home, ".local", "share", "dotnetlab", "coordination", slug);
                }
            }
            return baseDir;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }
}

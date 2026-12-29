using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tedd.DotNetLab.Contracts;

// On Windows, a named Global\ Mutex is thread-affine: its dedicated owner thread spans
// async callers and releases ownership only after the lease signals completion.
// On non-Windows platforms, .NET named Mutexes reject multi-handle waits (WaitHandle.WaitAny)
// and rely on SharedMemoryManager state; exclusive flock-backed lock files provide
// kernel-reclaimed cross-process and intra-process mutual exclusion without thread affinity.
public sealed class MachineMutex : IDisposable
{
    public const string MeasurementName = "Tedd.DotNetLab.Measurement.v1";

    private const int LockEx = 2;
    private const int LockNb = 4;
    private const int UnixEintr = 4;
    private const int LinuxEagain = 11;
    private const int MacOsEagain = 35;

    private readonly ManualResetEventSlim? release;
    private readonly TaskCompletionSource? released;
    private readonly FileStream? fileLock;
    private int disposed;

    private MachineMutex(ManualResetEventSlim release, TaskCompletionSource released)
    {
        this.release = release;
        this.released = released;
    }

    private MachineMutex(FileStream fileLock)
    {
        this.fileLock = fileLock;
    }

    public static Task<MachineMutex> AcquireAsync(string name, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellation.ThrowIfCancellationRequested();
        return OperatingSystem.IsWindows()
            ? AcquireWindowsMutexAsync(name, cancellation)
            : AcquireFileLockAsync(name, DefaultLockDirectory(), cancellation);
    }

    public static bool TryProbeHeld(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return OperatingSystem.IsWindows()
            ? TryProbeWindowsMutexHeld(name)
            : TryProbeFileLockHeld(name, DefaultLockDirectory());
    }

    private static Task<MachineMutex> AcquireWindowsMutexAsync(string name, CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource<MachineMutex>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            var releaseSignal = new ManualResetEventSlim(false);
            var releasedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lease = new MachineMutex(releaseSignal, releasedSignal);
            bool owned = false;
            bool delivered = false;
            try
            {
                using var mutex = new Mutex(false, "Global\\" + name);
                try { owned = WaitHandle.WaitAny([cancellation.WaitHandle, mutex]) == 1; }
                catch (AbandonedMutexException) { owned = true; }
                try
                {
                    if (!owned || cancellation.IsCancellationRequested)
                    {
                        completion.TrySetCanceled(cancellation);
                        return;
                    }
                    delivered = true;
                    completion.SetResult(lease);
                    releaseSignal.Wait();
                }
                finally { if (owned) mutex.ReleaseMutex(); }
            }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                if (delivered) releasedSignal.TrySetResult();
                else releaseSignal.Dispose();
            }
        }) { IsBackground = true, Name = "DotNetLab mutex owner" }.Start();
        return completion.Task;
    }

    private static bool TryProbeWindowsMutexHeld(string name)
    {
        try
        {
            using var mutex = new Mutex(false, "Global\\" + name);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                return !acquired;
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    internal static async Task<MachineMutex> AcquireFileLockAsync(string name, string directory, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellation.ThrowIfCancellationRequested();
        string path = EnsureLockFilePath(name, directory);
        int delayMs = 5;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            FileStream? stream = OpenExclusiveLock(path, FileMode.OpenOrCreate);
            if (stream is not null)
            {
                if (cancellation.IsCancellationRequested)
                {
                    stream.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
                return new MachineMutex(stream);
            }
            await Task.Delay(delayMs, cancellation).ConfigureAwait(false);
            if (delayMs < 50) delayMs = Math.Min(50, delayMs * 2);
        }
    }

    internal static bool TryProbeFileLockHeld(string name, string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string path = ComputeLockFilePath(name, directory);
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = OpenExclusiveLock(path, FileMode.Open);
            return stream is null;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException error) when (IsLockContention(error)) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static string DefaultLockDirectory()
    {
        string tempRoot = Path.GetTempPath();
        if (OperatingSystem.IsWindows())
            return Path.Combine(tempRoot, "dotnetlab-locks");
        string ownerTag = TryGetEffectiveUserId(out uint uid)
            ? uid.ToString(CultureInfo.InvariantCulture)
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName ?? "user")))[..16];
        return Path.Combine(tempRoot, "dotnetlab-locks-" + ownerTag);
    }

    private static string ComputeLockFilePath(string name, string directory)
    {
        string fullDirectory = Path.GetFullPath(directory);
        string fileName = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ".lock";
        return Path.Combine(fullDirectory, fileName);
    }

    private static string EnsureLockFilePath(string name, string directory)
    {
        string fullDirectory = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(fullDirectory);
        else
            Directory.CreateDirectory(fullDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(fullDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Lock directory '{fullDirectory}' cannot be a symbolic link.");
        return ComputeLockFilePath(name, fullDirectory);
    }

    private static FileStream? OpenExclusiveLock(string path, FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 0
        };
        if (!OperatingSystem.IsWindows() && mode == FileMode.OpenOrCreate)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        FileStream stream;
        try
        {
            stream = new FileStream(path, options);
        }
        catch (IOException error) when (IsLockContention(error))
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            int rc;
            int errno = 0;
            do
            {
                rc = Flock(stream.SafeFileHandle, LockEx | LockNb);
                if (rc == 0) break;
                errno = Marshal.GetLastPInvokeError();
            }
            while (errno == UnixEintr);

            if (rc != 0)
            {
                stream.Dispose();
                if (IsUnixContentionErrno(errno))
                    return null;
                throw new IOException($"Failed to acquire advisory lock on '{path}' (errno={errno}).", errno);
            }
        }

        return stream;
    }

    private static bool IsLockContention(IOException error)
    {
        if (error.GetType() != typeof(IOException))
            return false;
        if (OperatingSystem.IsWindows())
            return (error.HResult & 0xFFFF) is (32 or 33);
        if (OperatingSystem.IsLinux())
            return error.HResult == LinuxEagain || (error.HResult & 0xFFFF) is (32 or 33);
        return error.HResult == MacOsEagain || error.HResult == LinuxEagain || (error.HResult & 0xFFFF) is (32 or 33);
    }

    private static bool IsUnixContentionErrno(int errno) =>
        OperatingSystem.IsLinux() ? errno == LinuxEagain : errno is MacOsEagain or LinuxEagain;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle fd, int operation);

    private static bool TryGetEffectiveUserId(out uint uid)
    {
        uid = 0;
        if (OperatingSystem.IsWindows()) return false;
        try { uid = GetEffectiveUserId(); return true; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (release is not null)
        {
            release.Set();
            released!.Task.GetAwaiter().GetResult();
            release.Dispose();
        }
        fileLock?.Dispose();
    }
}

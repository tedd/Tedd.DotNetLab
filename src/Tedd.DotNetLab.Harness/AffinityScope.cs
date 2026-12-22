using System.Runtime.InteropServices;

namespace Tedd.DotNetLab.Harness;

internal readonly struct AffinityScope : IDisposable
{
    private const nint WindowsCurrentThreadPseudoHandle = -2;

    private readonly nuint previousWindowsMask;
    private readonly ulong[]? previousLinuxSet;
    private readonly bool applied;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nuint SetThreadAffinityMask(nint hThread, nuint dwThreadAffinityMask);

    [DllImport("libc", EntryPoint = "sched_getaffinity", SetLastError = true)]
    private static extern int SchedGetAffinity(int pid, nuint cpuSetSize, ulong[] mask);

    [DllImport("libc", EntryPoint = "sched_setaffinity", SetLastError = true)]
    private static extern int SchedSetAffinity(int pid, nuint cpuSetSize, ulong[] mask);

    private AffinityScope(nuint previousWindowsMask, ulong[]? previousLinuxSet, bool applied)
    {
        this.previousWindowsMask = previousWindowsMask;
        this.previousLinuxSet = previousLinuxSet;
        this.applied = applied;
    }

    public static AffinityScope Enter(ulong? processorAffinityMask)
    {
        if (processorAffinityMask is null or 0) return default;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                nuint mask = unchecked((nuint)processorAffinityMask.Value);
                if (mask == 0) return default;
                nuint previous = SetThreadAffinityMask(WindowsCurrentThreadPseudoHandle, mask);
                return previous != 0 ? new AffinityScope(previous, null, true) : default;
            }
            if (OperatingSystem.IsLinux())
            {
                var prev = new ulong[16];
                if (SchedGetAffinity(0, (nuint)(prev.Length * sizeof(ulong)), prev) != 0)
                    return default;
                var next = new ulong[16];
                next[0] = processorAffinityMask.Value;
                if (SchedSetAffinity(0, (nuint)(next.Length * sizeof(ulong)), next) != 0)
                    return default;
                return new AffinityScope(0, prev, true);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
        }
        return default;
    }

    public void Dispose()
    {
        if (!applied) return;
        try
        {
            if (OperatingSystem.IsWindows() && previousWindowsMask != 0)
            {
                _ = SetThreadAffinityMask(WindowsCurrentThreadPseudoHandle, previousWindowsMask);
            }
            else if (OperatingSystem.IsLinux() && previousLinuxSet is not null)
            {
                _ = SchedSetAffinity(0, (nuint)(previousLinuxSet.Length * sizeof(ulong)), previousLinuxSet);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
        }
    }
}

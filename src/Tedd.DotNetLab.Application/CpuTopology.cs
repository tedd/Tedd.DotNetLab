using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public sealed record LogicalCpuLayout(
    int LogicalProcessorCount,
    IReadOnlyList<ulong> PhysicalCoreMasks,
    IReadOnlyList<ulong> LlcDomainMasks,
    ulong ProcessAffinityMask);

public sealed record CpuTopologyInfo(
    CpuTopologySummary Summary,
    ulong PhysicalMask,
    ulong SingleCcdPhysicalMask,
    ulong SingleCoreMask,
    ulong ProcessAffinityMask,
    IReadOnlyList<ulong> LlcDomainMasks)
{
    public ulong? ResolveMask(CpuAffinityMode mode, string? explicitMask = null)
    {
        switch (mode)
        {
            case CpuAffinityMode.None:
                return null;
            case CpuAffinityMode.PhysicalCores:
                return PhysicalMask != 0 ? PhysicalMask : ProcessAffinityMask;
            case CpuAffinityMode.SingleCcdPhysical:
                return SingleCcdPhysicalMask != 0 ? SingleCcdPhysicalMask : (PhysicalMask != 0 ? PhysicalMask : ProcessAffinityMask);
            case CpuAffinityMode.SingleCore:
                return SingleCoreMask != 0 ? SingleCoreMask : 1UL;
            case CpuAffinityMode.ExplicitMask:
                if (!QuietGatePolicy.TryParseAffinityMask(explicitMask, out ulong requested) || requested == 0)
                    throw new LabException("invalid_plan", "Explicit affinity_mask must be a non-zero hex or decimal UInt64 mask.");
                ulong allowed = ProcessAffinityMask != 0 ? requested & ProcessAffinityMask : requested;
                if (allowed == 0)
                    throw new LabException("invalid_plan", $"Explicit affinity_mask '{explicitMask}' has no overlap with this process's allowed affinity mask '{CpuTopology.FormatMask(ProcessAffinityMask)}'.");
                return allowed;
            default:
                throw new LabException("invalid_plan", $"Unsupported affinity_mode '{mode}'.");
        }
    }
}

public static class CpuTopology
{
    private static readonly Lazy<CpuTopologyInfo> Cached = new(DetectUncached, LazyThreadSafetyMode.ExecutionAndPublication);

    public static CpuTopologyInfo Current => Cached.Value;

    public static string FormatMask(ulong mask) => "0x" + mask.ToString("X", CultureInfo.InvariantCulture);

    public static CpuTopologyInfo FromLayout(LogicalCpuLayout layout)
    {
        int logicalCount = Math.Clamp(layout.LogicalProcessorCount, 1, 64);
        ulong fullMask = logicalCount == 64 ? ulong.MaxValue : ((1UL << logicalCount) - 1UL);
        ulong processMask = layout.ProcessAffinityMask != 0 ? (layout.ProcessAffinityMask & fullMask) : fullMask;
        if (processMask == 0) processMask = fullMask;

        // Pick one canonical logical CPU (lowest set bit) per physical core within processMask.
        var physicalCores = new List<ulong>(logicalCount);
        ulong physicalMask = 0;
        bool smtDetected = false;
        foreach (ulong rawCore in layout.PhysicalCoreMasks)
        {
            ulong core = rawCore & processMask;
            if (core == 0) continue;
            if (BitOperations.PopCount(rawCore) > 1) smtDetected = true;
            int firstCpu = BitOperations.TrailingZeroCount(core);
            ulong singleBit = 1UL << firstCpu;
            if ((physicalMask & singleBit) == 0)
            {
                physicalMask |= singleBit;
                physicalCores.Add(core);
            }
        }

        if (physicalMask == 0)
        {
            physicalMask = processMask;
            for (int bit = 0; bit < logicalCount; bit++)
            {
                ulong single = 1UL << bit;
                if ((processMask & single) != 0) physicalCores.Add(single);
            }
        }

        // Deduplicate non-empty LLC/CCD domains intersected with processMask.
        var llcDomains = new List<ulong>();
        foreach (ulong rawDomain in layout.LlcDomainMasks)
        {
            ulong domain = rawDomain & processMask;
            if (domain != 0 && !llcDomains.Contains(domain))
                llcDomains.Add(domain);
        }
        llcDomains.Sort();
        if (llcDomains.Count == 0) llcDomains.Add(processMask);

        // Prefer the highest-indexed LLC/CCD domain with physical cores (keeps clear of core 0 OS IRQ/DPC traffic).
        ulong singleCcdPhysical = 0;
        if (llcDomains.Count > 1)
        {
            for (int i = llcDomains.Count - 1; i >= 0; i--)
            {
                ulong candidate = llcDomains[i] & physicalMask;
                if (candidate != 0)
                {
                    singleCcdPhysical = candidate;
                    break;
                }
            }
        }
        if (singleCcdPhysical == 0)
            singleCcdPhysical = physicalMask;

        // Single physical core: prefer highest physical core on the preferred CCD (avoids core 0).
        int singleCoreBit = 63 - BitOperations.LeadingZeroCount(singleCcdPhysical);
        ulong singleCoreMask = 1UL << singleCoreBit;

        var summary = new CpuTopologySummary(
            LogicalProcessors: logicalCount,
            PhysicalCores: Math.Max(1, BitOperations.PopCount(physicalMask)),
            SmtEnabled: smtDetected,
            LlcDomains: llcDomains.Count,
            RecommendedPhysicalMask: FormatMask(physicalMask),
            RecommendedSingleCcdMask: FormatMask(singleCcdPhysical),
            RecommendedSingleCoreMask: FormatMask(singleCoreMask),
            ProcessAffinityMask: FormatMask(processMask));

        return new CpuTopologyInfo(summary, physicalMask, singleCcdPhysical, singleCoreMask, processMask, llcDomains);
    }

    public static bool TryApplyProcessAffinity(Process process, ulong? affinityMask)
    {
        if (affinityMask is null or 0) return false;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return false;
        try
        {
            ulong clamped = affinityMask.Value;
            if (IntPtr.Size == 4) clamped &= uint.MaxValue;
            if (clamped == 0) return false;
            process.ProcessorAffinity = unchecked((nint)clamped);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
    }

    private static CpuTopologyInfo DetectUncached()
    {
        int logicalCount = Math.Clamp(Environment.ProcessorCount, 1, 64);
        ulong processMask = ReadCurrentProcessAffinityMask(logicalCount);

        if (OperatingSystem.IsWindows())
        {
            var layout = TryDetectWindows(logicalCount, processMask);
            if (layout is not null) return FromLayout(layout);
        }
        else if (OperatingSystem.IsLinux())
        {
            var layout = TryDetectLinux(logicalCount, processMask);
            if (layout is not null) return FromLayout(layout);
        }

        return FromLayout(new LogicalCpuLayout(logicalCount, [], [], processMask));
    }

    private static ulong ReadCurrentProcessAffinityMask(int logicalCount)
    {
        ulong fallback = logicalCount == 64 ? ulong.MaxValue : ((1UL << logicalCount) - 1UL);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return fallback;
        try
        {
            using var current = Process.GetCurrentProcess();
            ulong mask = unchecked((ulong)current.ProcessorAffinity.ToInt64());
            return mask != 0 ? mask : fallback;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, nint buffer, ref uint returnedLength);

    [SupportedOSPlatform("windows")]
    private static LogicalCpuLayout? TryDetectWindows(int logicalCount, ulong processMask)
    {
        try
        {
            const int RelationProcessorCore = 0;
            const int RelationCache = 2;

            var cores = new List<ulong>();
            if (TryQueryWindowsRelation(RelationProcessorCore, out byte[]? coreBuf, out int coreLen) && coreBuf is not null)
            {
                int offset = 0;
                while (offset + 42 <= coreLen)
                {
                    int rel = MemoryMarshal.Read<int>(coreBuf.AsSpan(offset, 4));
                    int size = MemoryMarshal.Read<int>(coreBuf.AsSpan(offset + 4, 4));
                    if (size <= 0 || offset + size > coreLen) break;
                    if (rel == RelationProcessorCore && size >= 32 + IntPtr.Size + 2)
                    {
                        ushort groupCount = MemoryMarshal.Read<ushort>(coreBuf.AsSpan(offset + 30, 2));
                        if (groupCount >= 1)
                        {
                            ulong mask = IntPtr.Size == 8
                                ? MemoryMarshal.Read<ulong>(coreBuf.AsSpan(offset + 32, 8))
                                : MemoryMarshal.Read<uint>(coreBuf.AsSpan(offset + 32, 4));
                            ushort group = MemoryMarshal.Read<ushort>(coreBuf.AsSpan(offset + 32 + IntPtr.Size, 2));
                            if (group == 0 && mask != 0) cores.Add(mask);
                        }
                    }
                    offset += size;
                }
            }

            var llcDomains = new List<ulong>();
            if (TryQueryWindowsRelation(RelationCache, out byte[]? cacheBuf, out int cacheLen) && cacheBuf is not null)
            {
                int offset = 0;
                while (offset + 48 <= cacheLen)
                {
                    int rel = MemoryMarshal.Read<int>(cacheBuf.AsSpan(offset, 4));
                    int size = MemoryMarshal.Read<int>(cacheBuf.AsSpan(offset + 4, 4));
                    if (size <= 0 || offset + size > cacheLen) break;
                    if (rel == RelationCache && size >= 40 + IntPtr.Size + 2)
                    {
                        byte level = cacheBuf[offset + 8];
                        if (level == 3)
                        {
                            ulong mask = IntPtr.Size == 8
                                ? MemoryMarshal.Read<ulong>(cacheBuf.AsSpan(offset + 40, 8))
                                : MemoryMarshal.Read<uint>(cacheBuf.AsSpan(offset + 40, 4));
                            ushort group = MemoryMarshal.Read<ushort>(cacheBuf.AsSpan(offset + 40 + IntPtr.Size, 2));
                            if (group == 0 && mask != 0) llcDomains.Add(mask);
                        }
                    }
                    offset += size;
                }
            }

            return new LogicalCpuLayout(logicalCount, cores, llcDomains, processMask);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryQueryWindowsRelation(int relation, out byte[]? buffer, out int length)
    {
        buffer = null;
        length = 0;
        uint needed = 0;
        _ = GetLogicalProcessorInformationEx(relation, 0, ref needed);
        if (needed == 0 || needed > 4 * 1024 * 1024) return false;
        byte[] data = new byte[needed];
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            if (!GetLogicalProcessorInformationEx(relation, pin.AddrOfPinnedObject(), ref needed))
                return false;
            buffer = data;
            length = (int)Math.Min(needed, (uint)data.Length);
            return true;
        }
        finally { pin.Free(); }
    }

    [SupportedOSPlatform("linux")]
    private static LogicalCpuLayout? TryDetectLinux(int logicalCount, ulong processMask)
    {
        try
        {
            const string sysCpu = "/sys/devices/system/cpu";
            if (!Directory.Exists(sysCpu)) return null;
            var coreGroups = new Dictionary<(int Pkg, int Core), ulong>();
            var llcDomains = new List<ulong>();
            for (int cpu = 0; cpu < logicalCount; cpu++)
            {
                string topoDir = Path.Combine(sysCpu, $"cpu{cpu}", "topology");
                int pkg = TryReadSysfsInt(Path.Combine(topoDir, "physical_package_id")) ?? 0;
                int core = TryReadSysfsInt(Path.Combine(topoDir, "core_id")) ?? cpu;
                var key = (pkg, core);
                coreGroups[key] = coreGroups.GetValueOrDefault(key) | (1UL << cpu);

                string sharedPath = Path.Combine(sysCpu, $"cpu{cpu}", "cache", "index3", "shared_cpu_list");
                if (File.Exists(sharedPath))
                {
                    ulong dom = ParseCpuListMask(File.ReadAllText(sharedPath));
                    if (dom != 0 && !llcDomains.Contains(dom)) llcDomains.Add(dom);
                }
            }
            return new LogicalCpuLayout(logicalCount, coreGroups.Values.ToArray(), llcDomains, processMask);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static int? TryReadSysfsInt(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    internal static ulong ParseCpuListMask(string text)
    {
        ulong mask = 0;
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0)
            {
                if (int.TryParse(part.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out int start) &&
                    int.TryParse(part.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int end))
                {
                    for (int i = Math.Max(0, start); i <= Math.Min(63, end); i++)
                        mask |= 1UL << i;
                }
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int cpu) && cpu is >= 0 and < 64)
            {
                mask |= 1UL << cpu;
            }
        }
        return mask;
    }
}

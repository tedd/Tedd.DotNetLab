using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Tedd.DotNetLab.Analysis.Runtime;

public sealed class NativeSymbolResolver
{
    private readonly record struct ExportEntry(uint Rva, string Name);
    private sealed record ModuleExportTable(ExportEntry[] Entries);

    private const uint MaxExportFunctionDistanceBytes = 65536;
    private readonly ConcurrentDictionary<string, ModuleExportTable?> cache = new(StringComparer.OrdinalIgnoreCase);

    public (string? Name, string Resolution) Resolve(string? modulePath, string? moduleName, ulong imageBase, ulong address)
    {
        string shortModule = !string.IsNullOrWhiteSpace(moduleName)
            ? Path.GetFileNameWithoutExtension(moduleName)
            : !string.IsNullOrWhiteSpace(modulePath)
                ? Path.GetFileNameWithoutExtension(modulePath)
                : "";

        if (imageBase == 0 || address < imageBase || address - imageBase > uint.MaxValue)
        {
            if (!string.IsNullOrEmpty(shortModule))
                return ($"{shortModule}!0x{address:x}", "native_module_rva");
            return (null, "unresolved");
        }

        uint rva = (uint)(address - imageBase);
        if (!string.IsNullOrWhiteSpace(modulePath) && File.Exists(modulePath))
        {
            var table = cache.GetOrAdd(modulePath, LoadPeExports);
            if (table is { Entries.Length: > 0 })
            {
                if (TryFindExport(table.Entries, rva, out var entry))
                {
                    uint delta = rva - entry.Rva;
                    string sym = delta == 0
                        ? $"{shortModule}!{entry.Name}"
                        : $"{shortModule}!{entry.Name}+0x{delta:x}";
                    return (sym, "native_export");
                }
            }
        }

        if (!string.IsNullOrEmpty(shortModule))
            return ($"{shortModule}!+0x{rva:x}", "native_module_rva");
        return (null, "unresolved");
    }

    private static bool TryFindExport(ExportEntry[] entries, uint rva, out ExportEntry matched)
    {
        int lo = 0, hi = entries.Length - 1, best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (entries[mid].Rva <= rva)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (best >= 0 && rva - entries[best].Rva <= MaxExportFunctionDistanceBytes)
        {
            matched = entries[best];
            return true;
        }
        matched = default;
        return false;
    }

    private static ModuleExportTable? LoadPeExports(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 64 or > 256 * 1024 * 1024) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs, PEStreamOptions.Default);
            var peHeaders = pe.PEHeaders;
            if (peHeaders.PEHeader is null) return null;
            var exportDir = peHeaders.PEHeader.ExportTableDirectory;
            if (exportDir.RelativeVirtualAddress <= 0 || exportDir.Size < 40) return null;

            // IMAGE_EXPORT_DIRECTORY layout (40 bytes):
            // +20 NumberOfFunctions (uint32)
            // +24 NumberOfNames (uint32)
            // +28 AddressOfFunctions (uint32 RVA)
            // +32 AddressOfNames (uint32 RVA)
            // +36 AddressOfNameOrdinals (uint32 RVA)
            var dirData = pe.GetSectionData(exportDir.RelativeVirtualAddress);
            var dirReader = dirData.GetReader(0, 40);
            dirReader.Offset = 20;
            uint numFunctions = dirReader.ReadUInt32();
            uint numNames = dirReader.ReadUInt32();
            uint addrFuncsRva = dirReader.ReadUInt32();
            uint addrNamesRva = dirReader.ReadUInt32();
            uint addrOrdinalsRva = dirReader.ReadUInt32();
            if (numFunctions == 0 || numNames == 0 || numNames > 100_000 || numFunctions > 200_000)
                return null;

            uint exportStart = (uint)exportDir.RelativeVirtualAddress;
            uint exportEnd = exportStart + (uint)exportDir.Size;

            var funcsReader = pe.GetSectionData((int)addrFuncsRva).GetReader(0, (int)(numFunctions * 4));
            var funcRvas = new uint[numFunctions];
            for (int i = 0; i < funcRvas.Length; i++) funcRvas[i] = funcsReader.ReadUInt32();

            var namesReader = pe.GetSectionData((int)addrNamesRva).GetReader(0, (int)(numNames * 4));
            var ordReader = pe.GetSectionData((int)addrOrdinalsRva).GetReader(0, (int)(numNames * 2));

            var map = new Dictionary<uint, string>();
            for (uint i = 0; i < numNames; i++)
            {
                uint nameRva = namesReader.ReadUInt32();
                ushort ordinal = ordReader.ReadUInt16();
                if (ordinal >= funcRvas.Length) continue;
                uint fnRva = funcRvas[ordinal];
                // Skip forwarded exports (whose RVA points inside the export directory itself).
                if (fnRva == 0 || (fnRva >= exportStart && fnRva < exportEnd)) continue;

                string? exportName = ReadAsciiZ(pe, (int)nameRva);
                if (!string.IsNullOrEmpty(exportName) && !map.ContainsKey(fnRva))
                    map[fnRva] = exportName;
            }
            if (map.Count == 0) return null;
            var sorted = map.Select(kv => new ExportEntry(kv.Key, kv.Value))
                .OrderBy(e => e.Rva)
                .ToArray();
            return new ModuleExportTable(sorted);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? ReadAsciiZ(PEReader pe, int rva)
    {
        try
        {
            var data = pe.GetSectionData(rva);
            var reader = data.GetReader();
            int max = Math.Min(reader.RemainingBytes, 256);
            Span<byte> buf = stackalloc byte[max];
            int len = 0;
            for (; len < max; len++)
            {
                byte b = reader.ReadByte();
                if (b == 0) break;
                buf[len] = b;
            }
            return len > 0 ? Encoding.ASCII.GetString(buf[..len]) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }
}

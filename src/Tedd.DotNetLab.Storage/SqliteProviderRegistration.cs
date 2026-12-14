using System.Runtime.CompilerServices;

namespace Tedd.DotNetLab.Storage;

public static class SqliteProviderRegistration
{
    private static int initialized;

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref initialized, 1) == 0)
            SQLitePCL.raw.SetProvider(new Tedd.SQLite3.PCLRaw.SQLite3Provider());
    }
}

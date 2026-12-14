using System.Runtime.CompilerServices;
using Tedd.DotNetLab.Storage;

namespace Tedd.DotNetLab.Tests;

internal static class SqliteTestInitializer
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize() => SqliteProviderRegistration.EnsureInitialized();
}

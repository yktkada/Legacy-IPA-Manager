using System.Runtime.CompilerServices;
using IdeviceGui.Services;
using IdeviceIndex;

namespace IdeviceGui.Tests;

internal static class TestDataOverrideInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        AppPaths.AllowDataDirectoryOverride = true;
        IndexerSettings.AllowDataDirectoryOverride = true;
    }
}

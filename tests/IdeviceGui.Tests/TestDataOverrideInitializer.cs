using System.Globalization;
using System.Runtime.CompilerServices;
using IdeviceGui.Services;
using IdeviceIndex;

namespace IdeviceGui.Tests;

internal static class TestDataOverrideInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        var zhCn = CultureInfo.GetCultureInfo("zh-CN");
        CultureInfo.DefaultThreadCurrentUICulture = zhCn;
        CultureInfo.CurrentUICulture = zhCn;

        AppPaths.AllowDataDirectoryOverride = true;
        IndexerSettings.AllowDataDirectoryOverride = true;
        CyDownloadRefresh.Infrastructure.AppPaths.AllowDataDirectoryOverride = true;
    }
}

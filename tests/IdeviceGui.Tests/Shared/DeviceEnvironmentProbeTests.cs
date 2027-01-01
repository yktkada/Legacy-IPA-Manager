using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests.Shared;

[Trait("Category", "Unit")]
public sealed class DeviceEnvironmentProbeTests
{
    [Fact]
    public void HasAppSyncInDynamicLibraries_MatchesDylibAndPlistCaseInsensitively()
    {
        Assert.True(DeviceEnvironmentProbe.HasAppSyncInDynamicLibraries(["MobileSafety.dylib", "AppSyncUnified.dylib"]));
        Assert.True(DeviceEnvironmentProbe.HasAppSyncInDynamicLibraries(["appsync.plist"]));
        Assert.True(DeviceEnvironmentProbe.HasAppSyncInDynamicLibraries(["com.hackulo.AppSyncInstalld.dylib"]));
        Assert.False(DeviceEnvironmentProbe.HasAppSyncInDynamicLibraries(["AppSyncUnified.txt", "SubstrateLoader.dylib", ""]));
        Assert.False(DeviceEnvironmentProbe.HasAppSyncInDynamicLibraries([]));
    }

    [Theory]
    [InlineData("net.angelxwind.appsyncunified", true)]
    [InlineData("ai.akemi.appsyncunified", true)]
    [InlineData("com.hackulo.appsync50+", true)]
    [InlineData("appsync", true)]
    [InlineData("openssh", false)]
    [InlineData("com.saurik.afc2d", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAppSyncPackageId_IdentifiesKnownAndGenericNames(string? packageId, bool expected)
    {
        Assert.Equal(expected, DeviceEnvironmentProbe.IsAppSyncPackageId(packageId));
    }

    [Fact]
    public void IsAppSyncInstalledInDpkgStatus_RequiresInstalledStateOnMatchingPackage()
    {
        const string installedStatus = """
            Package: com.saurik.afc2d
            Status: install ok installed
            Version: 1.2

            Package: net.angelxwind.appsyncunified
            Status: install ok installed
            Description: Allows unsigned IPA installation
            Version: 112.0

            """;
        Assert.True(DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(installedStatus));

        const string removedStatus = """
            Package: net.angelxwind.appsyncunified
            Status: deinstall ok config-files
            Version: 112.0

            Package: com.example.other
            Status: install ok installed
            Description: Mentioning appsync in description must not match
            """;
        Assert.False(DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(removedStatus));

        // 末尾无空行也要识别。
        const string noTrailingBlankLine = """
            Package: com.hackulo.appsync50+
            Status: install ok installed
            """;
        Assert.True(DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(noTrailingBlankLine));
        Assert.False(DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(""));
        Assert.False(DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(null));
    }
}

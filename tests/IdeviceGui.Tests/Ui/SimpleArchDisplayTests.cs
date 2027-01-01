using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class SimpleArchDisplayTests : IDisposable
{
    public void Dispose() => LibraryRow.SimpleArchDisplay = false;

    [Theory]
    [InlineData("", "")]
    [InlineData("armv6", "v6")]
    [InlineData("armv7", "v7")]
    [InlineData("armv7f", "v7")]
    [InlineData("armv7s", "v7")]
    [InlineData("armv7, armv7f, armv7s", "v7")]
    [InlineData("armv6, armv7s", "v6, v7")]
    [InlineData("armv7f, armv7s, arm64", "v7, arm64")]
    [InlineData("armv6, armv7, armv7f, armv7s, arm64", "v6, v7, arm64")]
    [InlineData("arm64", "arm64")]
    public void SimplifyArch_MergesOnlyV7Family(string raw, string expected)
    {
        Assert.Equal(expected, ArchTextFormatter.SimplifyArch(raw));
    }

    [Fact]
    public void LibraryRow_SimpleArchDisplay_DoesNotAlterArchFilterKeyOrFilterMatching()
    {
        var row = new LibraryRow { Arch = "armv6, armv7f, armv7s, arm64" };

        LibraryRow.SimpleArchDisplay = false;
        Assert.Equal("v6, v7f, v7s, arm64", row.ArchText);
        Assert.Equal("v6, v7f, v7s, arm64", row.ArchFilterKey);

        LibraryRow.SimpleArchDisplay = true;
        row.RefreshArchDisplay();
        Assert.Equal("v6, v7, arm64", row.ArchText);
        Assert.Equal("v6, v7f, v7s, arm64", row.ArchFilterKey);

        var filter = new AdvancedFilterState { Enabled = true };
        Assert.True(filter.ToggleQuickSelected(AdvancedFilterColumn.Arch, "v7s", true));
        Assert.True(filter.Matches(row, null, null, null));
    }
}

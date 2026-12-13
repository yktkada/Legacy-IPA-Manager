using System.Collections;
using System.Collections.Specialized;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class VirtualListAndProbesTests
{
    [Fact]
    public void VirtualLibraryList_ReplaceAll_UsesIndexMapForO1LookupAndEmitsSingleReset()
    {
        var list = new VirtualLibraryList();
        var resets = 0;
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        // 空到空不发多余 Reset
        Assert.False(list.ReplaceAll(Array.Empty<LibraryRow>()));
        Assert.Equal(0, resets);

        var rows = new List<LibraryRow>
        {
            new() { Id = 1, FilePath = @"C:\a.ipa", FileName = "a.ipa", Name = "A" },
            new() { Id = 2, FilePath = @"C:\b.ipa", FileName = "b.ipa", Name = "B" },
            new() { Id = 3, FilePath = @"C:\c.ipa", FileName = "c.ipa", Name = "C" },
        };
        var map = new Dictionary<LibraryRow, int>
        {
            [rows[0]] = 0,
            [rows[1]] = 1,
            [rows[2]] = 2,
        };

        Assert.True(list.ReplaceAll(rows, map));
        Assert.Equal(1, resets);
        Assert.Equal(3, list.Count);
        Assert.Same(rows[1], list[1]);
        Assert.Equal(2, list.IndexOf(rows[2]));
        Assert.Equal(-1, list.IndexOf(new LibraryRow { Id = 99, FilePath = @"C:\z.ipa", FileName = "z.ipa", Name = "Z" }));

        IList raw = list;
        Assert.True(raw.Contains(rows[0]));
        Assert.Equal(1, raw.IndexOf(rows[1]));
        Assert.Same(rows[2], raw[2]);

        // 无 indexMap 时回退线性 IndexOf 仍准确
        var rows2 = new List<LibraryRow> { rows[2], rows[0] };
        Assert.True(list.ReplaceAll(rows2));
        Assert.Equal(2, resets);
        Assert.Equal(0, list.IndexOf(rows[2]));
        Assert.Equal(1, list.IndexOf(rows[0]));
        Assert.Equal(-1, list.IndexOf(rows[1]));
    }

    [Fact]
    public async Task MainViewModel_NotifyUsbTopologyChanged_AndRefreshDevices_UpdatesDevicesCleanly()
    {
        using var ws = new TestWorkspace("b5-usb-apply");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var cli = new FakeCliRunner
            {
                Udids = new[] { "udid-001" },
            };
            var afc = new FakeAfcHelper();
            var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, pipeNameOverride: "");
            vm.NotifyUsbTopologyChanged();
            await vm.InitializeAsync();

            Assert.Single(vm.Devices);
            Assert.True(vm.Devices[0].Device.Online);

            // 模拟拔线并刷新
            cli.Udids = Array.Empty<string>();
            vm.NotifyUsbTopologyChanged();
            var refreshMethod = typeof(MainViewModel).GetMethod(
                "RefreshDevicesAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)refreshMethod.Invoke(vm, new object[] { false })!;
            Assert.Single(vm.Devices);
            Assert.False(vm.Devices[0].Device.Online);

            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }
}

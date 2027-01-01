using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using System.Runtime.CompilerServices;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using SHSHCheckerWin.Core;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class UsabilityPhase2Tests
{
    private static string FindRepoRoot([CallerFilePath] string thisFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root (AGENTS.md).");
    }

    [Fact]
    public void AdvancedFilter_Arch_UsesTokenContains_AndDropsMultipleOption()
    {
        var options = AdvancedFilterWindow.GetArchOptions();
        Assert.DoesNotContain(options, o => o.Value == "多种");

        var cond = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.Arch,
            Enabled = true,
            Selected = ["v7"],
        };
        Assert.True(cond.MatchArchCached("v7"));
        Assert.True(cond.MatchArchCached("v6, v7"));
        Assert.True(cond.MatchArchCached("v7,arm64"));
        Assert.False(cond.MatchArchCached("v7s"));
        Assert.False(cond.MatchArchCached("v7f"));
        Assert.False(cond.MatchArchCached("arm64"));

        Assert.True(AdvancedFilterState.MatchArch("v7, arm64", ["v7"]));
        Assert.False(AdvancedFilterState.MatchArch("v7s, arm64", ["v7"]));
        Assert.False(AdvancedFilterState.MatchArch("v6, v7", ["多种"]));
    }

    [Theory]
    [InlineData("iPhone1,1")]
    [InlineData("iPhone1,2")]
    [InlineData("iPod1,1")]
    [InlineData("iPod2,1")]
    public void ShshStatusService_ExcludesUnsupportedModels_MatchingDeviceCatalog(string productType)
    {
        Assert.True(DeviceCatalog.IsExcludedProductType(productType));
        Assert.True(ShshStatusService.IsUnsupportedProductType(productType));

        var device = new DeviceInfo
        {
            Udid = "0000000000000000000000000000000000000001",
            Name = "Legacy",
            Product = productType,
            Version = "3.1.3",
            Ecid = "12345678",
            Online = true,
        };

        Assert.Null(ShshStatusService.TryResolveEcidArgument(device));
        var args = ShshStatusService.BuildGuiArguments(device, "zh-CN", ecidViaStdin: true);
        Assert.Equal(["--lang", "zh-CN"], args);
    }

    [Fact]
    public void ShshStatusService_AllowsSupportedModels()
    {
        Assert.False(DeviceCatalog.IsExcludedProductType("iPhone2,1"));
        Assert.False(ShshStatusService.IsUnsupportedProductType("iPhone2,1"));

        var device = new DeviceInfo
        {
            Udid = "0000000000000000000000000000000000000002",
            Name = "3GS",
            Product = "iPhone2,1",
            Version = "6.1.6",
            Ecid = "12345678",
            CpuArch = "armv7",
            Online = true,
        };

        Assert.Equal("0x0000000000BC614E", ShshStatusService.TryResolveEcidArgument(device));
        var args = ShshStatusService.BuildGuiArguments(device, "en", ecidViaStdin: true);
        Assert.Contains("--ecid-stdin", args);
        Assert.Contains("--product", args);
        Assert.Contains("--auto-query", args);
    }

    [Fact]
    public void JobViewModel_ExternalJob_SupportsProgressCancelAndComplete()
    {
        var cancelled = false;
        var job = JobViewModel.CreateExternal("0000000000000000000000000000000000000001", "iPhone 4", "com.example.app", "Extract IPA: Demo", () => cancelled = true);

        Assert.True(job.IsExternalJob);
        Assert.True(job.CanCancel);
        Assert.True(job.HasQueueProgress);
        Assert.True(job.IsQueueProgressIndeterminate);

        job.UpdateExternalProgress("12 files / 3.4 MB");
        Assert.Contains("12 files / 3.4 MB", job.Display);

        job.InvokeExternalCancel();
        Assert.True(cancelled);

        job.CompleteExternal(ok: true, cancelled: false, statusText: "Done");
        Assert.Equal(QueueStatus.Done, job.Status);
        Assert.False(job.CanCancel);
        Assert.False(job.HasQueueProgress);
        Assert.Contains("Done", job.Display);
    }

    [Fact]
    public void DataGridStyleContract_KeyBusinessGridsDeclareRowAndCellStyles()
    {
        var repoRoot = FindRepoRoot();

        var cyMain = File.ReadAllText(Path.Combine(repoRoot, "IdeviceGui", "prototype", "CyDownloadRefresh", "Views", "MainWindow.xaml"));
        var deviceDebStart = cyMain.IndexOf("x:Name=\"DeviceDebGrid\"", StringComparison.Ordinal);
        Assert.True(deviceDebStart >= 0);
        var deviceDebTag = cyMain.Substring(deviceDebStart, cyMain.IndexOf('>', deviceDebStart) - deviceDebStart);
        Assert.Contains("RowHeaderStyle=", deviceDebTag);
        Assert.Contains("RowHeaderWidth=", deviceDebTag);
        Assert.Contains("RowStyle=", deviceDebTag);
        Assert.Contains("CellStyle=", deviceDebTag);

        var closure = File.ReadAllText(Path.Combine(repoRoot, "IdeviceGui", "prototype", "CyDownloadRefresh", "Views", "ClosureWindow.xaml"));
        foreach (var gridName in new[] { "DownloadGrid", "SatisfiedGrid", "UnresolvedGrid" })
        {
            var start = closure.IndexOf($"x:Name=\"{gridName}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing {gridName}");
            var tag = closure.Substring(start, closure.IndexOf('>', start) - start);
            Assert.Contains("RowStyle=", tag);
            Assert.Contains("CellStyle=", tag);
        }

        var backups = File.ReadAllText(Path.Combine(repoRoot, "IdeviceGui", "prototype", "IdeviceGui", "Views", "Backups", "AppBackupView.xaml"));
        var backupsStart = backups.IndexOf("x:Name=\"BackupsGrid\"", StringComparison.Ordinal);
        Assert.True(backupsStart >= 0);
        var backupsTag = backups.Substring(backupsStart, backups.IndexOf('>', backupsStart) - backupsStart);
        Assert.Contains("RowStyle=", backupsTag);
        Assert.Contains("CellStyle=", backupsTag);
    }

    [Fact]
    public void DeleteMissingByIds_OnlyDeletesRequestedIds()
    {
        using var ws = new TestWorkspace("usability-p2");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var dirA = Directory.CreateDirectory(ws.Full("rootA")).FullName;
        var dirB = Directory.CreateDirectory(ws.Full("rootB")).FullName;
        var (rootA, _) = ScanRootStore.Add(db, dirA);
        var (rootB, _) = ScanRootStore.Add(db, dirB);
        var pathA = Path.Combine(dirA, "missing-a.ipa");
        var pathB = Path.Combine(dirB, "missing-b.ipa");

        var now = UtcText.Now();
        PackageStore.Save(db,
        [
            new PackageRow
            {
                ScanRootId = rootA!.Id,
                FilePath = pathA,
                FileName = "missing-a.ipa",
                NormalizedPath = ScanPaths.Normalize(pathA),
                IdentityKind = IdentityKind.FileId,
                VolumeSerial = 1,
                FileIdLow = 1001,
                FileSize = 100,
                FileMtimeUtc = now,
                ContentHash = "aaa",
                ParseVersion = 1,
                ParseState = ParseStates.Ok,
                ExistsFlag = false,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            },
            new PackageRow
            {
                ScanRootId = rootB!.Id,
                FilePath = pathB,
                FileName = "missing-b.ipa",
                NormalizedPath = ScanPaths.Normalize(pathB),
                IdentityKind = IdentityKind.FileId,
                VolumeSerial = 1,
                FileIdLow = 1002,
                FileSize = 100,
                FileMtimeUtc = now,
                ContentHash = "bbb",
                ParseVersion = 1,
                ParseState = ParseStates.Ok,
                ExistsFlag = false,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            },
        ]);

        var all = PackageStore.LoadAllForMissingCleanup(db);
        Assert.Equal(2, all.Count);
        var idA = all.Single(r => r.ScanRootId == rootA.Id).Id;

        var removed = PackageStore.DeleteMissingByIds(db, [idA]);
        Assert.Equal(1, removed);

        var remaining = PackageStore.LoadAllForMissingCleanup(db);
        Assert.Single(remaining);
        Assert.Equal(rootB.Id, remaining[0].ScanRootId);
    }

    [Fact]
    public async Task CollectionView_CrossThreadMutationThrows_WhileDispatcherMarshaledSucceeds()
    {
        Exception? directCrossThreadError = null;
        string? marshaledValue = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sta = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var items = new ObservableCollection<string>();
            var view = CollectionViewSource.GetDefaultView(items);
            Assert.NotNull(view);

            // Schedule work once the Dispatcher loop is active.
            dispatcher.BeginInvoke(() =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        try
                        {
                            items.Add("bad");
                        }
                        catch (Exception ex)
                        {
                            directCrossThreadError = ex;
                        }

                        await dispatcher.InvokeAsync(() =>
                        {
                            items.Clear();
                            items.Add("good");
                        });
                        marshaledValue = await dispatcher.InvokeAsync(() => items.Single());
                    }
                    catch (Exception ex)
                    {
                        done.TrySetException(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                        done.TrySetResult();
                    }
                });
            });

            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        sta.Join(TimeSpan.FromSeconds(5));

        Assert.IsType<NotSupportedException>(directCrossThreadError);
        Assert.Equal("good", marshaledValue);
    }
}

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IdeviceGui.Resources;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// M5b Views 纯单元测试（无 STA / 无 WpfUiSmoke）。
/// 覆盖 P1-13 常量/选项映射、SettingsWindow _editVersion 快照判定、
/// SatelliteLauncher.LaunchAsync 异步缺件路径、BuildIdeviceWebArguments 自定义索引路径与 AltGr 快捷键修饰键判定。
/// </summary>
[Trait("Category", "Unit")]
public sealed class M5bViewsKillerTests
{
    [Fact]
    public void AdvancedFilterWindow_DeviceFamilySides_IncludeWildcardWithLocalizedLabel()
    {
        Assert.Contains(AdvancedFilterCondition.DeviceFamilyAny, AdvancedFilterWindow.PhoneSides);
        Assert.Contains(AdvancedFilterCondition.DeviceFamilyAny, AdvancedFilterWindow.PadSides);

        using (Strings.UseCultureScope(CultureInfo.GetCultureInfo("en")))
        {
            var phoneWildcard = Assert.Single(
                AdvancedFilterWindow.GetPhoneSideOptions(),
                o => o.Value == AdvancedFilterCondition.DeviceFamilyAny);
            var padWildcard = Assert.Single(
                AdvancedFilterWindow.GetPadSideOptions(),
                o => o.Value == AdvancedFilterCondition.DeviceFamilyAny);

            Assert.Equal("Any", phoneWildcard.Label);
            Assert.Equal("Any", padWildcard.Label);
        }

        using (Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN")))
        {
            var phoneWildcard = Assert.Single(
                AdvancedFilterWindow.GetPhoneSideOptions(),
                o => o.Value == AdvancedFilterCondition.DeviceFamilyAny);
            Assert.Equal("任意", phoneWildcard.Label);
        }
    }

    [Fact]
    public void SettingsWindow_ShouldClearDirtyAfterSave_OnlyWhenEditVersionUnchanged()
    {
        Assert.True(SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 0, savedEditVersion: 0));
        Assert.True(SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 5, savedEditVersion: 5));
        Assert.False(SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 6, savedEditVersion: 5));
        Assert.False(SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 1, savedEditVersion: 0));
    }

    [Fact]
    public async Task SatelliteLauncher_LaunchAsync_MissingExecutable_ReturnsMissingExecutable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("m5b-satellite-missing");

        var result = await SatelliteLauncher
            .LaunchAsync(ws.Root, "DefinitelyMissingTool.exe", ["--lang", "en"], ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(SatelliteLaunchStatus.MissingExecutable, result.Status);
        Assert.EndsWith("DefinitelyMissingTool.exe", result.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MainWindow_BuildIdeviceWebArguments_OffThread_ReadsCustomIndexDbPath()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("m5b-web-args");
        var customIndexDb = Path.Combine(ws.Root, "custom-index", "index.db");
        var indexerJsonPath = Path.Combine(ws.Root, "indexer.json");
        await File.WriteAllTextAsync(
            indexerJsonPath,
            $$"""{"Index.DbPath":"{{customIndexDb.Replace("\\", "\\\\")}}"}""",
            ct);

        var args = await Task.Run(
            () => MainWindow.BuildIdeviceWebArguments("en", allowDataDirOverride: true, ws.Root, ws.Root),
            ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        var indexDbIdx = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--index-db")
            {
                indexDbIdx = i;
                break;
            }
        }
        Assert.True(indexDbIdx >= 0 && indexDbIdx + 1 < args.Count);
        Assert.Equal(Path.GetFullPath(customIndexDb), Path.GetFullPath(args[indexDbIdx + 1]));
    }

    [Fact]
    public void MainWindow_ShouldInterceptGlobalActionShortcut_RequiresExactCtrlAlt()
    {
        Assert.True(MainWindow.ShouldInterceptGlobalActionShortcut(ModifierKeys.Control | ModifierKeys.Alt, focusedElement: null));
        Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ModifierKeys.Control, focusedElement: null));
        Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ModifierKeys.Alt, focusedElement: null));
        Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift, focusedElement: null));
        Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ModifierKeys.None, focusedElement: null));
    }
}

/// <summary>
/// M5b Views STA UI 回归测试（需 Category=Ui 分层执行）。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class M5bViewsUiKillerTests
{
    private static async Task RunOnStaAsync(Func<Task> action, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    frame.Continue = false;
                }
            });
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    private static Task RunOnStaAsync(Action action, CancellationToken ct)
        => RunOnStaAsync(() =>
        {
            action();
            return Task.CompletedTask;
        }, ct);

    [Theory]
    [InlineData("*", "")]
    [InlineData("", "*")]
    [InlineData("*", "*")]
    [InlineData("4\"", "iPad Retina")]
    [InlineData("", "")]
    public async Task AdvancedFilterWindow_DeviceFamilyWildcard_RoundTripsWithoutDroppingStar(
        string phoneSide,
        string padSide)
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaAsync(() =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("en"));
            var initial = new AdvancedFilterState
            {
                Enabled = true,
                Groups =
                [
                    new AdvancedFilterGroup
                    {
                        Join = FilterJoin.And,
                        Conditions =
                        [
                            new AdvancedFilterCondition
                            {
                                Column = AdvancedFilterColumn.DeviceFamily,
                                Enabled = true,
                                PhoneSide = phoneSide,
                                PadSide = padSide,
                                FamilyMatchMode = DeviceFamilyMatchMode.Exact,
                            },
                        ],
                    },
                ],
            };

            var window = new AdvancedFilterWindow(initial, _ => { }, owner: null!);
            var group = Assert.Single(window.GroupsForTest);
            var row = Assert.Single(group.Rows);

            Assert.Equal(phoneSide, row.PhoneBoxForTest?.SelectedValue as string);
            Assert.Equal(padSide, row.PadBoxForTest?.SelectedValue as string);
            if (phoneSide == "*" || padSide == "*")
                Assert.Contains("Any", row.FamilyPreviewForTest?.Text);

            var collected = window.CollectState();
            if (string.IsNullOrEmpty(phoneSide) && string.IsNullOrEmpty(padSide))
            {
                Assert.Empty(collected.Groups);
            }
            else
            {
                var collectedGroup = Assert.Single(collected.Groups);
                var collectedCond = Assert.Single(collectedGroup.Conditions);
                Assert.Equal(phoneSide, collectedCond.PhoneSide);
                Assert.Equal(padSide, collectedCond.PadSide);
                Assert.Equal(DeviceFamilyMatchMode.Exact, collectedCond.FamilyMatchMode);
            }
        }, ct);
    }

    [Fact]
    public async Task MainWindow_ShouldInterceptGlobalActionShortcut_SkipsTextInputsForAltGrSafety()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaAsync(() =>
        {
            const ModifierKeys ctrlAlt = ModifierKeys.Control | ModifierKeys.Alt;

            Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new TextBox()));
            Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new RichTextBox()));
            Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new PasswordBox()));
            Assert.False(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new ComboBox { IsEditable = true }));

            Assert.True(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new ComboBox { IsEditable = false }));
            Assert.True(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new Button()));
            Assert.True(MainWindow.ShouldInterceptGlobalActionShortcut(ctrlAlt, new DataGrid()));
        }, ct);
    }

    [Fact]
    public async Task MainWindow_RequestFatalExit_SetsExitCodeAndSkipsSaveOnClose()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("m5b-fatal-exit");
        var previousData = Environment.GetEnvironmentVariable("IDEVICEGUI_DATA");
        Environment.SetEnvironmentVariable("IDEVICEGUI_DATA", ws.Root);
        try
        {
            await RunOnStaAsync(async () =>
            {
                var window = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
                var vm = Assert.IsType<MainViewModel>(window.DataContext);
                try
                {
                    Assert.Equal(0, window.PendingExitCodeForTest);
                    Assert.False(window.SkipSaveOnCloseForTest);
                    Assert.True(window.ShouldSaveLayoutOnClose);

                    window.RequestFatalExit(exitCode: 1, skipSaveOnClose: true);

                    Assert.Equal(1, window.PendingExitCodeForTest);
                    Assert.True(window.SkipSaveOnCloseForTest);
                    Assert.False(window.ShouldSaveLayoutOnClose);
                }
                finally
                {
                    await vm.ShutdownAsync(_ => { }, TimeSpan.FromSeconds(2));
                    window.Close();
                }
            }, ct);
        }
        finally
        {
            Environment.SetEnvironmentVariable("IDEVICEGUI_DATA", previousData);
        }
    }
}

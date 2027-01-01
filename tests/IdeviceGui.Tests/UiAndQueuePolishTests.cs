using System.IO;
using System.Windows;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class UiAndQueuePolishTests
{
    [Fact]
    public void QueueService_ComputeInstallIdleTimeoutSeconds_ScalesBySizeAndFallsBackToFileLength()
    {
        const long mib = 1024L * 1024;
        Assert.Equal(180, QueueService.ComputeInstallIdleTimeoutSeconds(null));
        Assert.Equal(180, QueueService.ComputeInstallIdleTimeoutSeconds(499 * mib));
        Assert.Equal(300, QueueService.ComputeInstallIdleTimeoutSeconds(500 * mib));
        Assert.Equal(300, QueueService.ComputeInstallIdleTimeoutSeconds(1536 * mib));
        Assert.Equal(600, QueueService.ComputeInstallIdleTimeoutSeconds(1537 * mib));
        Assert.Equal(600, QueueService.ComputeInstallIdleTimeoutSeconds(2048 * mib));
    }

    [Fact]
    public async Task QueueService_InstallTimeout_ConfirmsFreshInstallViaReadback_AndFailsWhenMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        var udid = "TEST-UDID-TIMEOUT";

        var installedAfterTimeout = new List<InstalledApp>();
        var cli = new TimeoutInstallCli(
            onInstall: () => installedAfterTimeout.Add(new InstalledApp("com.example.biggame", "2.0.1", true, "BigGame")));
        var afc = new StubAfcHelper();
        var readback = new ReadbackService(new FakeReadbackCli(() => installedAfterTimeout));
        var doneTcs = new TaskCompletionSource<JobStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new SyncProgress<QueueEvent>(ev =>
        {
            if (ev is JobStatusEvent st && st.Status.IsFinished())
                doneTcs.TrySetResult(st);
        });
        var logs = new SyncProgress<LogLine>(_ => { });
        var queue = new QueueService(cli, afc, readback, events, logs);
        queue.SetDeviceIdentity(udid, "iPad3,1", "6.1.3", "TestPad");

        using var ws = new TestWorkspace("ui-polish-timeout");
        var fakeIpa = ws.Full("timeout.ipa");
        File.WriteAllBytes(fakeIpa, [1, 2, 3, 4]);
        QueueService? queue2 = null;
        try
        {
            // Case 1: Fresh install timed out (>1.5 GiB -> 600s), readback finds app -> Done.
            queue.Enqueue(
                udid,
                JobKind.Install,
                "com.example.biggame",
                fakeIpa,
                packageKey: fakeIpa,
                packageVersion: "2.0.1",
                expectedUncompressedBytes: 1600L * 1024 * 1024,
                hadInstalledBefore: false,
                forceInstall: true);
            queue.StartPump(udid);

            var finished = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(QueueStatus.Done, finished.Status);
            Assert.Equal(TimeSpan.FromSeconds(600), cli.LastIdleTimeout);

            // Stop Case 1 pump before clearing shared installedAfterTimeout list.
            await queue.ShutdownAsync(TimeSpan.FromSeconds(10));

            // Case 2: Fresh install timed out (700 MiB -> 300s), readback does NOT find app -> Failed with 300s note.
            installedAfterTimeout.Clear();
            var doneTcs2 = new TaskCompletionSource<JobStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var events2 = new SyncProgress<QueueEvent>(ev =>
            {
                if (ev is JobStatusEvent st && st.Status.IsFinished())
                    doneTcs2.TrySetResult(st);
            });
            queue2 = new QueueService(cli, afc, readback, events2, logs);
            queue2.SetDeviceIdentity(udid, "iPad3,1", "6.1.3", "TestPad");
            queue2.Enqueue(
                udid,
                JobKind.Install,
                "com.example.missing",
                fakeIpa,
                packageKey: fakeIpa + ".2",
                packageVersion: "1.0.0",
                expectedUncompressedBytes: 700L * 1024 * 1024,
                hadInstalledBefore: false,
                forceInstall: true);
            queue2.StartPump(udid);

            var finished2 = await doneTcs2.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(QueueStatus.Failed, finished2.Status);
            Assert.Contains("300", finished2.Note);
            Assert.Equal(TimeSpan.FromSeconds(300), cli.LastIdleTimeout);
        }
        finally
        {
            await queue.ShutdownAsync(TimeSpan.FromSeconds(10));
            if (queue2 is not null)
                await queue2.ShutdownAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void AdvancedFilterState_QuickFilters_MultiSelectSizeFamilyAndClearPreserveOtherGroups()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            [
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.Or,
                    Conditions =
                    [
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, Text = "Game", TextMode = TextFilterMode.Contains },
                    ],
                },
            ],
        };

        state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已解密", true);
        state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已重签名", true);
        Assert.True(state.Enabled);
        Assert.Equal(2, state.Groups.Count);
        Assert.Equal(FilterJoin.And, state.Groups[0].Join);
        Assert.Equal(FilterJoin.Or, state.Groups[1].Join);
        Assert.Equal(new[] { "已解密", "已重签名" }, state.GetQuickSelected(AdvancedFilterColumn.Origin).OrderBy(x => x));

        state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已重签名", false);
        Assert.Single(state.GetQuickSelected(AdvancedFilterColumn.Origin));

        state.SetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "50", "500");
        Assert.Equal(("50", "500"), state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb));
        state.SetQuickDeviceFamily("4\"", "iPad Retina");
        Assert.Equal(("4\"", "iPad Retina", DeviceFamilyMatchMode.Contains), state.GetQuickDeviceFamily());
        Assert.True(state.HasActiveQuickFilters());

        state.ClearQuickFilters();
        Assert.False(state.HasActiveQuickFilters());
        Assert.Single(state.Groups);
        Assert.Equal(FilterJoin.Or, state.Groups[0].Join);
        Assert.True(state.Enabled);
    }

    [Fact]
    public void ThemeEffects_ComputeContextMenuOffsets_AlignsCursorOnAllFourQuadrants()
    {
        var pad = new Thickness(12, 10, 12, 14);
        Assert.Equal((-12, -10), ThemeEffects.ComputeContextMenuOffsets(100, 100, 100, 100, 200, 180, pad));
        Assert.Equal((-12, 14), ThemeEffects.ComputeContextMenuOffsets(100, 300, 100, 120, 200, 180, pad));
        Assert.Equal((12, 14), ThemeEffects.ComputeContextMenuOffsets(300, 300, 100, 120, 200, 180, pad));
        Assert.Equal((12, -10), ThemeEffects.ComputeContextMenuOffsets(300, 100, 100, 100, 200, 180, pad));
    }

    [Fact]
    public void ThemeEffects_ComputeContextMenuOffsetsForTarget_HandlesBottomTopLeftRightAndFlip()
    {
        var pad = new Thickness(12, 10, 12, 14);
        var target = new Rect(100, 100, 20, 24);

        // Bottom normal (left-aligned below target)
        Assert.Equal((-12, -10), ThemeEffects.ComputeContextMenuOffsetsForTarget(
            System.Windows.Controls.Primitives.PlacementMode.Bottom,
            target,
            new Rect(100, 124, 160, 180),
            pad));

        // Bottom flipped up & right-aligned
        Assert.Equal((12, 14), ThemeEffects.ComputeContextMenuOffsetsForTarget(
            System.Windows.Controls.Primitives.PlacementMode.Bottom,
            new Rect(900, 600, 20, 24),
            new Rect(760, 420, 160, 180),
            pad));

        // Right normal & flipped left
        Assert.Equal((-12, -10), ThemeEffects.ComputeContextMenuOffsetsForTarget(
            System.Windows.Controls.Primitives.PlacementMode.Right,
            target,
            new Rect(120, 100, 140, 120),
            pad));
        Assert.Equal((12, -10), ThemeEffects.ComputeContextMenuOffsetsForTarget(
            System.Windows.Controls.Primitives.PlacementMode.Right,
            new Rect(900, 100, 20, 24),
            new Rect(760, 100, 140, 120),
            pad));
    }

    [Fact]
    public async Task QueueService_InstallTimeout_UnknownBeforeWithOldVersion_FailsConservatively()
    {
        var ct = TestContext.Current.CancellationToken;
        var udid = "TEST-UDID-TIMEOUT-UNKNOWN";
        var apps = new List<InstalledApp> { new("com.example.upgrade", "1.0.0", true, "UpgradeApp") };
        var cli = new TimeoutInstallCli(() => { });
        var afc = new StubAfcHelper();
        var readback = new ReadbackService(new FakeReadbackCli(() => apps));
        var logs = new SyncProgress<LogLine>(_ => { });
        using var ws = new TestWorkspace("ui-polish-timeout-unk");
        var fakeIpa = ws.Full("timeout-unk.ipa");
        File.WriteAllBytes(fakeIpa, [1, 2, 3, 4]);
        QueueService? q1 = null;
        QueueService? q2 = null;
        try
        {
            // Case 1: hadInstalledBefore = null, device has old 1.0.0, package is 2.0.1 -> Failed!
            var tcs1 = new TaskCompletionSource<JobStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            q1 = new QueueService(cli, afc, readback, new SyncProgress<QueueEvent>(ev =>
            {
                if (ev is JobStatusEvent st && st.Status.IsFinished()) tcs1.TrySetResult(st);
            }), logs);
            q1.SetDeviceIdentity(udid, "iPad3,1", "6.1.3", "TestPad");
            q1.Enqueue(udid, JobKind.Install, "com.example.upgrade", fakeIpa, packageKey: fakeIpa + ".1",
                packageVersion: "2.0.1", expectedUncompressedBytes: 600L * 1024 * 1024, hadInstalledBefore: null, forceInstall: true);
            q1.StartPump(udid);
            var r1 = await tcs1.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(QueueStatus.Failed, r1.Status);

            // Stop Case 1 pump before modifying shared apps list and launching q2.
            await q1.ShutdownAsync(TimeSpan.FromSeconds(10));

            // Case 2: hadInstalledBefore = null, device has matching 2.0.1 -> Done and log contains version note!
            apps[0] = new InstalledApp("com.example.upgrade", "2.0.1", true, "UpgradeApp");
            var loggedLines = new List<string>();
            var tcs2 = new TaskCompletionSource<JobStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            q2 = new QueueService(cli, afc, readback, new SyncProgress<QueueEvent>(ev =>
            {
                if (ev is JobStatusEvent st && st.Status.IsFinished()) tcs2.TrySetResult(st);
            }), new SyncProgress<LogLine>(line => { lock (loggedLines) loggedLines.Add(line.Text); }));
            q2.SetDeviceIdentity(udid, "iPad3,1", "6.1.3", "TestPad");
            q2.Enqueue(udid, JobKind.Install, "com.example.upgrade", fakeIpa, packageKey: fakeIpa + ".2",
                packageVersion: "2.0.1", expectedUncompressedBytes: 600L * 1024 * 1024, hadInstalledBefore: null, forceInstall: true);
            q2.StartPump(udid);
            var r2 = await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(QueueStatus.Done, r2.Status);
            Assert.Contains(loggedLines, l => l.Contains("2.0.1", StringComparison.Ordinal));
        }
        finally
        {
            if (q1 is not null)
                await q1.ShutdownAsync(TimeSpan.FromSeconds(10));
            if (q2 is not null)
                await q2.ShutdownAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void AdvancedFilterState_QuickFilters_MasterSwitchDisabled_DoesNotReEnableOnSubtractiveOps()
    {
        // 主开关 Enabled 仅决定筛选是否生效，不影响查看/编辑快捷条件，也不应被快捷编辑自动翻转。
        var state = new AdvancedFilterState
        {
            Enabled = false,
            Groups =
            [
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    [
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, Text = "Test", Enabled = true },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Origin, Selected = ["已解密"], Enabled = true },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.AppSizeMb, Min = "10", Max = "50", Enabled = true },
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.DeviceFamily,
                            PhoneSide = "4\"",
                            FamilyMatchMode = DeviceFamilyMatchMode.Contains,
                            Enabled = true,
                        },
                    ],
                },
            ],
        };

        // 主开关关闭时仍能查看已有快捷条件；HasActiveQuickFilters 受主开关门控返回 false。
        Assert.False(state.HasActiveQuickFilters());
        Assert.Equal(new[] { "已解密" }, state.GetQuickSelected(AdvancedFilterColumn.Origin));
        Assert.Equal(("10", "50"), state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb));
        Assert.Equal(("4\"", "", DeviceFamilyMatchMode.Contains), state.GetQuickDeviceFamily());

        // 正向编辑：主开关保持 false。
        Assert.True(state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已重签名", true));
        Assert.False(state.Enabled);
        var originAfterAdd = state.GetQuickSelected(AdvancedFilterColumn.Origin);
        Assert.Equal(2, originAfterAdd.Count);
        Assert.Contains("已解密", originAfterAdd);
        Assert.Contains("已重签名", originAfterAdd);

        Assert.True(state.SetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "5", "20"));
        Assert.False(state.Enabled);
        Assert.Equal(("5", "20"), state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb));
        Assert.False(state.HasActiveQuickFilters());

        // 减向编辑：主开关仍保持 false。
        Assert.True(state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已解密", false));
        Assert.False(state.Enabled);
        var originAfterRemove = state.GetQuickSelected(AdvancedFilterColumn.Origin);
        Assert.Single(originAfterRemove);
        Assert.Contains("已重签名", originAfterRemove);

        Assert.True(state.SetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "", ""));
        Assert.False(state.Enabled);
        Assert.Equal(("", ""), state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb));

        Assert.True(state.SetQuickDeviceFamily("", ""));
        Assert.False(state.Enabled);
        Assert.Equal(("", "", DeviceFamilyMatchMode.Contains), state.GetQuickDeviceFamily());

        state.ClearQuickFilters();
        Assert.False(state.Enabled);
        Assert.False(state.HasActiveQuickFilters());
        Assert.Empty(state.GetQuickSelected(AdvancedFilterColumn.Origin));
        Assert.Single(state.Groups[0].Conditions);
        Assert.Equal(AdvancedFilterColumn.Name, state.Groups[0].Conditions[0].Column);
    }

    [Fact]
    public void AdvancedFilterState_QuickFilters_DisabledConditionAndCrossGroupColumnGuards()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            [
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    [
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Origin, Enabled = false, Selected = ["已解密"] },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.AppSizeMb, Enabled = false, Min = "20", Max = "80" },
                    ],
                },
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.Or,
                    Conditions =
                    [
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Enabled = true, Selected = ["arm64"] },
                    ],
                },
            ],
        };

        // Disabled Origin must not resurrect old "已解密" when user checks "已重签名".
        Assert.True(state.ToggleQuickSelected(AdvancedFilterColumn.Origin, "已重签名", true));
        Assert.Equal(new[] { "已重签名" }, state.GetQuickSelected(AdvancedFilterColumn.Origin));

        // Disabled size condition must not be deleted by "Any size" or ClearQuickFilters.
        Assert.True(state.SetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "", ""));
        Assert.Contains(state.Groups[0].Conditions, c => c.Column == AdvancedFilterColumn.AppSizeMb && !c.Enabled && c.Min == "20");
        state.ClearQuickFilters();
        Assert.Contains(state.Groups[0].Conditions, c => c.Column == AdvancedFilterColumn.AppSizeMb && !c.Enabled && c.Min == "20");

        // Column already in OR group must be rejected to avoid duplicate columns across groups.
        Assert.True(state.IsQuickColumnInOtherGroup(AdvancedFilterColumn.Arch));
        Assert.False(state.ToggleQuickSelected(AdvancedFilterColumn.Arch, "v7", true));
        Assert.Single(state.Groups.SelectMany(g => g.Conditions), c => c.Column == AdvancedFilterColumn.Arch);
    }

    [Fact]
    public void AdvancedFilterState_QuickFilters_SizeValidationSwapUnknownAndHalfOpenPresets()
    {
        var state = new AdvancedFilterState { Enabled = true };

        Assert.False(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "50MB", "100", out _));
        Assert.False(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "NaN", "", out _));
        Assert.False(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "", "Infinity", out _));
        Assert.False(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "-5", "10", out _));

        // min > max auto-swaps
        Assert.True(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "500", "50", out _));
        Assert.Equal(("50", "500"), state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb));

        // Unknown size (0) must not match < 50 MB
        const long mib = 1024L * 1024;
        var unknownRow = new LibraryRow { AppSize = 0, FileSize = 0 };
        var row50 = new LibraryRow { AppSize = 50 * mib };
        var row200 = new LibraryRow { AppSize = 200 * mib };
        var row1024 = new LibraryRow { AppSize = 1024 * mib };

        Assert.True(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "", "50", out _, maxExclusive: true));
        Assert.False(state.Matches(unknownRow, null, null, null));
        Assert.False(state.Matches(row50, null, null, null));

        Assert.True(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "50", "200", out _, maxExclusive: true));
        Assert.True(state.Matches(row50, null, null, null));
        Assert.False(state.Matches(row200, null, null, null));

        Assert.True(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "200", "1024", out _, maxExclusive: true));
        Assert.True(state.Matches(row200, null, null, null));
        Assert.False(state.Matches(row1024, null, null, null));

        Assert.True(state.TrySetQuickSizeRange(AdvancedFilterColumn.AppSizeMb, "1024", "", out _, maxExclusive: false));
        Assert.True(state.Matches(row1024, null, null, null));
    }

    [Fact]
    public void AdvancedFilterWindow_PreserveHiddenSemantics_RoundTrip()
    {
        var row200 = new LibraryRow { AppSize = 200L * 1024 * 1024 };
        var row199 = new LibraryRow { AppSize = 199L * 1024 * 1024 };

        // Size condition: unchanged Max preserves MaxExclusive=true.
        var sizeSource = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.AppSizeMb,
            Enabled = true,
            Min = "50",
            Max = "200",
            MaxExclusive = true,
        };
        var sizeCollectedSame = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.AppSizeMb,
            Enabled = true,
            Min = "50",
            Max = "200",
        };
        IdeviceGui.Views.AdvancedFilterWindow.PreserveHiddenSemantics(sizeCollectedSame, sizeSource);
        Assert.True(sizeCollectedSame.MaxExclusive);
        var state = new AdvancedFilterState { Enabled = true };
        state.Groups.Add(new AdvancedFilterGroup { Conditions = { sizeCollectedSame } });
        Assert.True(state.Matches(row199, null, null, null));
        Assert.False(state.Matches(row200, null, null, null));

        // Changing Max resets MaxExclusive to inclusive false.
        var sizeCollectedChanged = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.AppSizeMb,
            Enabled = true,
            Min = "50",
            Max = "250",
        };
        IdeviceGui.Views.AdvancedFilterWindow.PreserveHiddenSemantics(sizeCollectedChanged, sizeSource);
        Assert.False(sizeCollectedChanged.MaxExclusive);

        // Switching column resets hidden semantics.
        var switchedToFile = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.FileSizeMb,
            Enabled = true,
            Max = "200",
        };
        IdeviceGui.Views.AdvancedFilterWindow.PreserveHiddenSemantics(switchedToFile, sizeSource);
        Assert.False(switchedToFile.MaxExclusive);

        // DeviceFamily condition: preserves Contains / Exact when column unchanged.
        var famSource = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.DeviceFamily,
            Enabled = true,
            PhoneSide = "4\"",
            FamilyMatchMode = DeviceFamilyMatchMode.Contains,
        };
        var famCollected = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.DeviceFamily,
            Enabled = true,
            PhoneSide = "4\"",
            FamilyMatchMode = DeviceFamilyMatchMode.Exact,
        };
        IdeviceGui.Views.AdvancedFilterWindow.PreserveHiddenSemantics(famCollected, famSource);
        Assert.Equal(DeviceFamilyMatchMode.Contains, famCollected.FamilyMatchMode);

        var switchedAway = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.Origin,
            Enabled = true,
        };
        IdeviceGui.Views.AdvancedFilterWindow.PreserveHiddenSemantics(switchedAway, famSource);
        Assert.Equal(DeviceFamilyMatchMode.Exact, switchedAway.FamilyMatchMode);
    }

    [Fact]
    public void ThemeEffects_ComputeSubmenuOffsets_SymmetricLeftRightGap()
    {
        var shadow = new Thickness(12, 10, 12, 14);
        var target = new Rect(200, 300, 180, 28);

        // Opening to the right: card edge should sit 0.5 dip right of parent card (4 + 0.5 - 12 = -7.5)
        var rightMenu = new Rect(380, 300, 160, 140);
        var (rh, rv) = IdeviceShared.ThemeEffects.ComputeSubmenuOffsets(target, rightMenu, shadow);
        Assert.Equal(-7.5, rh);
        Assert.Equal(-14.0, rv);

        // Opening to the left (flipped): card edge should sit 0.5 dip left of parent card (12 - 4 - 0.5 = +7.5)
        var leftMenu = new Rect(40, 300, 160, 140);
        var (lh, lv) = IdeviceShared.ThemeEffects.ComputeSubmenuOffsets(target, leftMenu, shadow);
        Assert.Equal(7.5, lh);
        Assert.Equal(-14.0, lv);

        // Bottom-aligned flip uses bottom shadow padding
        var bottomMenu = new Rect(380, 188, 160, 140);
        var (_, bv) = IdeviceShared.ThemeEffects.ComputeSubmenuOffsets(target, bottomMenu, shadow);
        Assert.Equal(18.0, bv);
    }

    [Fact]
    public void AdvancedFilterState_DeviceFamily_ContainsExactAndPresets()
    {
        var phoneOnly4 = new LibraryRow { DeviceFamily = "1", DeviceFamilyText = "4\"" };
        var universal4 = new LibraryRow { DeviceFamily = "1,2", DeviceFamilyText = "4\" + iPad Retina" };
        var padOnlyRetina = new LibraryRow { DeviceFamily = "2", DeviceFamilyText = "iPad Retina" };

        var state = new AdvancedFilterState { Enabled = true };

        // Contains mode (default for quick filters): selecting 4" with PadSide empty includes universal apps.
        Assert.True(state.SetQuickDeviceFamily("4\"", "", DeviceFamilyMatchMode.Contains));
        Assert.True(state.Matches(phoneOnly4, null, null, null));
        Assert.True(state.Matches(universal4, null, null, null));
        Assert.False(state.Matches(padOnlyRetina, null, null, null));

        // Exact mode: selecting 4" with PadSide empty excludes universal apps.
        Assert.True(state.SetQuickDeviceFamily("4\"", "", DeviceFamilyMatchMode.Exact));
        Assert.True(state.Matches(phoneOnly4, null, null, null));
        Assert.False(state.Matches(universal4, null, null, null));

        // Presets: iPhone only / iPad only / Universal
        Assert.True(state.SetQuickDeviceFamily(AdvancedFilterCondition.DeviceFamilyAny, "", DeviceFamilyMatchMode.Exact));
        Assert.True(state.Matches(phoneOnly4, null, null, null));
        Assert.False(state.Matches(universal4, null, null, null));
        Assert.False(state.Matches(padOnlyRetina, null, null, null));

        Assert.True(state.SetQuickDeviceFamily("", AdvancedFilterCondition.DeviceFamilyAny, DeviceFamilyMatchMode.Exact));
        Assert.False(state.Matches(phoneOnly4, null, null, null));
        Assert.False(state.Matches(universal4, null, null, null));
        Assert.True(state.Matches(padOnlyRetina, null, null, null));

        Assert.True(state.SetQuickDeviceFamily(AdvancedFilterCondition.DeviceFamilyAny, AdvancedFilterCondition.DeviceFamilyAny, DeviceFamilyMatchMode.Exact));
        Assert.False(state.Matches(phoneOnly4, null, null, null));
        Assert.True(state.Matches(universal4, null, null, null));
        Assert.False(state.Matches(padOnlyRetina, null, null, null));
    }

    [Fact]
    public void DeviceCompat_Ios11Plus_RequiresArm64_AndDetects32BitBoardIdSpoof()
    {
        var arm64Row = new LibraryRow { DeviceFamily = "1,2", MinOs = "8.0", Arch = "armv7,arm64" };
        var arm64eRow = new LibraryRow { DeviceFamily = "1,2", MinOs = "10.0", Arch = "arm64e" };
        var v7OnlyRow = new LibraryRow { DeviceFamily = "1", MinOs = "6.0", Arch = "armv7" };
        var unknownArchRow = new LibraryRow { DeviceFamily = "1", MinOs = "6.0", Arch = "" };

        // True 64-bit iOS 11+ device (e.g., iPhone8,1 / N71AP): only arm64/arm64e pass (2A).
        Assert.True(DeviceCompat.Pass(arm64Row, CompatFilterMode.Installable, "iPhone8,1", "11.0", "N71AP"));
        Assert.True(DeviceCompat.Pass(arm64eRow, CompatFilterMode.Installable, "iPhone8,1", "11.0", "N71AP"));
        Assert.False(DeviceCompat.Pass(v7OnlyRow, CompatFilterMode.Installable, "iPhone8,1", "11.0", "N71AP"));
        Assert.False(DeviceCompat.Pass(unknownArchRow, CompatFilterMode.Installable, "iPhone8,1", "11.0", "N71AP"));

        // True 64-bit iOS 10.3.3 device: 32-bit and unknown arch still pass.
        Assert.True(DeviceCompat.Pass(v7OnlyRow, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
        Assert.True(DeviceCompat.Pass(unknownArchRow, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));

        // Known 32-bit BoardId spoofing iOS 11+ (1A): skip arm64 gate and mark as suspected spoof.
        Assert.True(DeviceCompat.IsSuspectedSpoofedIos11OrLater("N41AP", "11.4.1"));
        Assert.False(DeviceCompat.IsSuspectedSpoofedIos11OrLater("n41ap", "11.4.1")); // strict case-sensitive
        Assert.True(DeviceCompat.Pass(v7OnlyRow, CompatFilterMode.Installable, "iPhone5,1", "11.4.1", "N41AP"));
        Assert.True(DeviceCompat.Pass(unknownArchRow, CompatFilterMode.Installable, "iPhone5,1", "11.4.1", "N41AP"));

        // 32-bit device filters out arm64-only packages while allowing universal fat / 32-bit / unknown arch.
        var arm64OnlyRow = new LibraryRow { DeviceFamily = "1,2", DeviceFamilyText = "4\" + iPad Retina", MinOs = "8.0", Arch = "arm64" };
        Assert.False(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Installable, "iPhone5,1", "9.3.5", "N41AP"));
        Assert.False(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Adapted, "iPhone5,1", "9.3.5", "N41AP"));
        Assert.False(DeviceCompat.Pass(arm64eRow, CompatFilterMode.Installable, "iPhone5,1", "10.3.3", "N41AP"));
        Assert.False(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Installable, "iPhone5,1", "11.4.1", "N41AP")); // spoofed iOS 11+ still 32-bit HW
        Assert.False(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Installable, "iPad3,4", "10.3.3", null)); // ProductType fallback when BoardId missing
        Assert.False(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Installable, "iPod5,1", "9.3.5", ""));
        Assert.True(DeviceCompat.Pass(arm64Row, CompatFilterMode.Installable, "iPhone5,1", "9.3.5", "N41AP")); // armv7,arm64 fat passes
        Assert.True(DeviceCompat.Pass(v7OnlyRow, CompatFilterMode.Installable, "iPhone5,1", "9.3.5", "N41AP"));
        Assert.True(DeviceCompat.Pass(unknownArchRow, CompatFilterMode.Installable, "iPhone5,1", "9.3.5", "N41AP"));
        // Unknown-family legacy row with arm64-only arch is also filtered on 32-bit device.
        var unknownFamArm64Only = new LibraryRow { DeviceFamily = "", DeviceFamilyText = "unknown", MinOs = "6.0", Arch = "arm64" };
        Assert.False(DeviceCompat.Pass(unknownFamArm64Only, CompatFilterMode.Installable, "iPhone5,1", "9.3.5", "N41AP"));
        // 64-bit iOS 10 device still allows arm64-only.
        Assert.True(DeviceCompat.Pass(arm64OnlyRow, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
    }

    private sealed class StubCompatRow : ICompatRow
    {
        public string DeviceFamily { get; init; } = "1";
        public string DeviceFamilyText { get; init; } = "";
        public string MinOs { get; init; } = "3.0";
        public string Arch { get; init; } = "";
        public string ArchText { get; init; } = "";
    }

    [Fact]
    public void DeviceCompat_Armv6_Armv7_Armv7s_ArchMatrix()
    {
        var v6Only = new LibraryRow { DeviceFamily = "1", MinOs = "3.0", Arch = "armv6" };
        var v6TextOnly = new StubCompatRow { Arch = "", ArchText = "v6" };
        var v6V7Fat = new LibraryRow { DeviceFamily = "1", MinOs = "3.0", Arch = "armv6,armv7" };
        var v7Only = new LibraryRow { DeviceFamily = "1", MinOs = "4.0", Arch = "armv7" };
        var v7sOnly = new LibraryRow { DeviceFamily = "1", MinOs = "6.0", Arch = "armv7s" };
        var v7sArm64Fat = new LibraryRow { DeviceFamily = "1", MinOs = "7.0", Arch = "armv7s,arm64" };
        var arm64Only = new LibraryRow { DeviceFamily = "1", MinOs = "7.0", Arch = "arm64" };
        var unknownArch = new StubCompatRow { Arch = "", ArchText = "—" };

        // armv6 device (iPhone 3G / N82AP, and ProductType fallback iPod2,1): only v6 or unknown pass.
        Assert.True(DeviceCompat.Pass(v6Only, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.True(DeviceCompat.Pass(v6TextOnly, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.True(DeviceCompat.Pass(v6V7Fat, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.True(DeviceCompat.Pass(unknownArch, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.False(DeviceCompat.Pass(v7Only, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.False(DeviceCompat.Pass(v7sOnly, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.False(DeviceCompat.Pass(arm64Only, CompatFilterMode.Installable, "iPhone1,2", "4.2.1", "N82AP"));
        Assert.False(DeviceCompat.Pass(v7Only, CompatFilterMode.Installable, "iPod2,1", "4.2.1", null));
        // Spoofed iOS 11+ on armv6 hardware still enforces armv6 rule instead of arm64 gate.
        Assert.True(DeviceCompat.Pass(v6Only, CompatFilterMode.Installable, "iPhone1,2", "11.0", "N82AP"));
        Assert.False(DeviceCompat.Pass(arm64Only, CompatFilterMode.Installable, "iPhone1,2", "11.0", "N82AP"));

        // armv7 / armv7f device (iPhone 4 / N90AP, iPhone 4S / N94AP): allow v6/v7/unknown, block pure v7s/arm64.
        Assert.True(DeviceCompat.Pass(v6Only, CompatFilterMode.Installable, "iPhone3,1", "6.1.3", "N90AP"));
        Assert.True(DeviceCompat.Pass(v7Only, CompatFilterMode.Installable, "iPhone3,1", "6.1.3", "N90AP"));
        Assert.True(DeviceCompat.Pass(unknownArch, CompatFilterMode.Installable, "iPhone4,1", "8.4.1", "N94AP"));
        Assert.False(DeviceCompat.Pass(v7sOnly, CompatFilterMode.Installable, "iPhone3,1", "6.1.3", "N90AP"));
        Assert.False(DeviceCompat.Pass(v7sArm64Fat, CompatFilterMode.Installable, "iPhone4,1", "8.4.1", "N94AP"));
        Assert.False(DeviceCompat.Pass(arm64Only, CompatFilterMode.Installable, "iPhone4,1", "8.4.1", "N94AP"));
        Assert.False(DeviceCompat.Pass(v7sOnly, CompatFilterMode.Installable, "iPad2,1", "6.1.3", null));

        // armv7s device (iPhone 5 / N41AP): allow v6/v7/v7s/unknown, block pure arm64.
        Assert.True(DeviceCompat.Pass(v6Only, CompatFilterMode.Installable, "iPhone5,1", "8.4.1", "N41AP"));
        Assert.True(DeviceCompat.Pass(v7Only, CompatFilterMode.Installable, "iPhone5,1", "8.4.1", "N41AP"));
        Assert.True(DeviceCompat.Pass(v7sOnly, CompatFilterMode.Installable, "iPhone5,1", "8.4.1", "N41AP"));
        Assert.True(DeviceCompat.Pass(v7sArm64Fat, CompatFilterMode.Installable, "iPhone5,1", "8.4.1", "N41AP"));
        Assert.False(DeviceCompat.Pass(arm64Only, CompatFilterMode.Installable, "iPhone5,1", "8.4.1", "N41AP"));

        // 64-bit iOS 10.3.3 device: allow all (v6 remains unknown/pass).
        Assert.True(DeviceCompat.Pass(v6Only, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
        Assert.True(DeviceCompat.Pass(v7Only, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
        Assert.True(DeviceCompat.Pass(v7sOnly, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
        Assert.True(DeviceCompat.Pass(arm64Only, CompatFilterMode.Installable, "iPhone8,1", "10.3.3", "N71AP"));
    }

    [Fact]
    public void DeviceAdaptation_Landscape47And55_AndRelaxIphone6To4Inch()
    {
        // Landscape 4.7" PNG (1334x750) and landscape 5.5" pt (736x414) must resolve to 4.7"/5.5".
        var evLandscape47 = """{"v":1,"l":[[1334,750]],"s":false,"i":[]}""";
        var evLandscape55Pt = """{"v":1,"l":[[736,414]],"s":false,"i":[]}""";
        Assert.Equal("4.7\"/5.5\"", DeviceAdaptation.Describe("iPhone", evLandscape47));
        Assert.Equal("4.7\"/5.5\"", DeviceAdaptation.Describe("iPhone", evLandscape55Pt));

        // Relax iPhone 6/6+ adapted filter to 4" when enabled; 3.5" remains unadapted.
        var row4 = new LibraryRow { DeviceFamily = "1", DeviceFamilyText = "4\"", MinOs = "6.0", Arch = "armv7" };
        var row35 = new LibraryRow { DeviceFamily = "1", DeviceFamilyText = "3.5\"", MinOs = "6.0", Arch = "armv7" };
        Assert.False(DeviceCompat.Pass(row4, CompatFilterMode.Adapted, "iPhone7,2", "9.3.5", "N61AP", relaxIphone6To4Inch: false));
        Assert.True(DeviceCompat.Pass(row4, CompatFilterMode.Adapted, "iPhone7,2", "9.3.5", "N61AP", relaxIphone6To4Inch: true));
        Assert.False(DeviceCompat.Pass(row35, CompatFilterMode.Adapted, "iPhone7,2", "9.3.5", "N61AP", relaxIphone6To4Inch: true));
    }

    [Fact]
    public void GroupStore_MatchInstalledAppsExact_EnforcesSameVersionExistsAndDedup()
    {
        var lib = new[]
        {
            new LibraryRow { Id = 1, BundleId = "com.game.a", Version = "1.0", FilePath = @"D:\a-1.0.ipa", ExistsFlag = true },
            new LibraryRow { Id = 2, BundleId = "com.game.a", Version = "1.0", FilePath = @"D:\a-1.0-dup.ipa", ExistsFlag = true },
            new LibraryRow { Id = 3, BundleId = "com.game.b", Version = "2.0", FilePath = @"D:\b-2.0.ipa", ExistsFlag = true },
            new LibraryRow { Id = 4, BundleId = "com.game.c", Version = "3.0", FilePath = @"D:\c-3.0.ipa", ExistsFlag = false },
        };
        var installed = new[]
        {
            ("com.game.a", "Game A", "1.0"),
            ("com.game.b", "Game B", "1.9"), // different version -> unmatched under 1B
            ("com.game.c", "Game C", "3.0"), // missing file -> unmatched
            ("com.game.d", "Game D", "1.0"), // not in library
        };

        var (matched, missing) = IdeviceGui.Services.Groups.GroupStore.MatchInstalledAppsExact(installed, lib);
        Assert.Single(matched);
        Assert.Equal(1, matched[0].Id);
        Assert.Equal(3, missing.Count);
        Assert.Contains("Game B (1.9)", missing);
        Assert.Contains("Game C (3.0)", missing);
        Assert.Contains("Game D (1.0)", missing);
    }

    [Fact]
    public void ScrollAndLowIntegritySettings_DefaultOnAndRoundTripInIndexAndGuiDrafts()
    {
        var guiDraft = new IdeviceGui.ViewModels.SettingsDraft();
        Assert.True(guiDraft.HighPerformanceScrolling);
        Assert.False(guiDraft.SuppressLowIntegrityWarning);
        guiDraft.HighPerformanceScrolling = false;
        guiDraft.SuppressLowIntegrityWarning = true;
        var cloned = guiDraft.Clone();
        Assert.False(cloned.HighPerformanceScrolling);
        Assert.True(cloned.SuppressLowIntegrityWarning);
        cloned.ResetGroup(IdeviceGui.ViewModels.SettingsGroup.Icons);
        Assert.True(cloned.HighPerformanceScrolling);

        using var ws = new TestWorkspace("ui-polish-idx-pref");
        var tempDir = ws.Root;
        var settingsPath = Path.Combine(tempDir, "indexer.json");
        Assert.True(IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, tempDir).HighPerformanceScrolling);
        Assert.False(IdeviceIndex.IndexerSettings.LoadSuppressLowIntegrityWarning(settingsPath));

        var idxDraft = IdeviceIndex.IndexerSettings.LoadDraft(settingsPath, tempDir);
        idxDraft.HighPerformanceScrolling = false;
        idxDraft.SuppressLowIntegrityWarning = true;
        idxDraft.Save(settingsPath, tempDir);
        Assert.False(IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, tempDir).HighPerformanceScrolling);
        Assert.True(IdeviceIndex.IndexerSettings.LoadSuppressLowIntegrityWarning(settingsPath));
    }

    [Fact]
    public void MainViewModel_ResolveLibraryIconKeys_PrefersExactVersionThenBundleFallback()
    {
        var candidates = new (string BundleId, string Version, string IconKey)[]
        {
            ("com.example.game", "1.0", "key-v1"),
            ("com.example.game", "2.0", "key-v2"),
            ("com.example.fallback", "3.0", "key-fb-3"),
            ("com.example.empty", "1.0", ""),
        };

        var targets = new (string BundleId, string Version)[]
        {
            ("com.example.game", "2.0"),
            ("COM.EXAMPLE.FALLBACK", "9.9"),
            ("com.example.empty", "1.0"),
            ("com.example.missing", "1.0"),
        };

        var resolved = IdeviceGui.ViewModels.MainViewModel.ResolveLibraryIconKeys(targets, candidates);

        Assert.Equal(2, resolved.Count);
        Assert.Equal("key-v2", resolved["com.example.game"]);
        Assert.Equal("key-fb-3", resolved["COM.EXAMPLE.FALLBACK"]);
        Assert.False(resolved.ContainsKey("com.example.empty"));
        Assert.False(resolved.ContainsKey("com.example.missing"));
    }

    [Fact]
    public void DeviceAppRow_SizeFormatting_And_SortKeepsUnknownAtBottom()
    {
        var unknown = new IdeviceGui.ViewModels.DeviceAppRow { BundleId = "com.a.unknown", Name = "Unknown", VersionText = "1.0" };
        var small = new IdeviceGui.ViewModels.DeviceAppRow { BundleId = "com.b.small", Name = "Small", VersionText = "1.0", AppSizeBytes = 1024 * 1024, DataSizeBytes = 0 };
        var large = new IdeviceGui.ViewModels.DeviceAppRow { BundleId = "com.c.large", Name = "Large", VersionText = "1.0", AppSizeBytes = 10 * 1024 * 1024, DataSizeBytes = 5 * 1024 * 1024 };

        Assert.Equal("—", unknown.TotalSizeText);
        Assert.Equal("0 B", small.DataSizeText);
        Assert.Equal(15L * 1024 * 1024, large.TotalSizeBytes);

        var desc = IdeviceGui.ViewModels.MainViewModel.ApplyDeviceAppsSort([unknown, small, large], nameof(IdeviceGui.ViewModels.DeviceAppRow.TotalSizeBytes), descending: true);
        Assert.Equal(["com.c.large", "com.b.small", "com.a.unknown"], desc.Select(r => r.BundleId));

        var asc = IdeviceGui.ViewModels.MainViewModel.ApplyDeviceAppsSort([unknown, small, large], nameof(IdeviceGui.ViewModels.DeviceAppRow.TotalSizeBytes), descending: false);
        Assert.Equal(["com.b.small", "com.c.large", "com.a.unknown"], asc.Select(r => r.BundleId));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class TimeoutInstallCli(Action onInstall) : ICliRunner
    {
        public TimeSpan? LastIdleTimeout { get; private set; }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["TEST-UDID-TIMEOUT"]);

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
            => Task.FromResult(new DeviceProbe(true, "TestPad", "iPad3,1", "6.1.3", "armv7"));

        public Task<InstallOutcome> InstallAsync(
            string udid,
            string ipaPath,
            IProgress<string>? log,
            IProgress<double>? percent,
            CancellationToken ct,
            TimeSpan? idleTimeout = null)
        {
            LastIdleTimeout = idleTimeout;
            onInstall();
            return Task.FromResult(new InstallOutcome(-1, false, null, TimedOut: true));
        }

        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(DiskUsage.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatteryUsage.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatteryHealth.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatterySpec.Unknown);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
            => Task.FromResult<string?>(null);
    }

    private sealed class FakeReadbackCli(Func<IReadOnlyList<InstalledApp>> getApps) : ICliRunner
    {
        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
            => Task.FromResult(DeviceProbe.Missing);

        public Task<InstallOutcome> InstallAsync(
            string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));

        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(DiskUsage.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatteryUsage.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatteryHealth.Unknown);

        public Task<IdeviceGui.Services.Diagnostics.BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct)
            => Task.FromResult(IdeviceGui.Services.Diagnostics.BatterySpec.Unknown);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
        {
            var items = string.Concat(getApps().Select(a =>
                $"<dict><key>CFBundleIdentifier</key><string>{a.BundleId}</string>" +
                $"<key>CFBundleShortVersionString</key><string>{a.Version}</string>" +
                $"<key>CFBundleDisplayName</key><string>{a.DisplayName}</string></dict>"));
            return Task.FromResult<string?>($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><array>{items}</array></plist>");
        }
    }

    private sealed class StubAfcHelper : IAfcHelper
    {
        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 0, 0, null));
    }
}

using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Xml.Linq;
using IdeviceGui.Services;
using IdeviceGui.Views;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// M4 共享层与辅助进程审查修复回归测试（K-15 / P2）。
/// </summary>
public sealed class M4SharedHelperKillerTests
{
    private static string FindRepoFile(params string[] relativeSegments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var segments = new string[relativeSegments.Length + 1];
            segments[0] = dir.FullName;
            Array.Copy(relativeSegments, 0, segments, 1, relativeSegments.Length);
            var candidate = Path.Combine(segments);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Unable to locate repo file: {Path.Combine(relativeSegments)}");
    }

    // ── P2: UpdaterClient 内部 I/O 超时 OCE 返回结构化超时响应，不泄露原始异常 ──

    [Fact]
    public async Task UpdaterClient_InternalIoTimeout_ReturnsStructuredTimeoutResponse()
    {
        var pipeName = "IdeviceGui.Updater.M4Timeout." + Guid.NewGuid().ToString("N");
        var prevTimeout = UpdaterClient.OverrideRequestIoTimeoutForTests.Value;
        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        serverCts.CancelAfter(TimeSpan.FromSeconds(15));

        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(serverCts.Token).ConfigureAwait(false);
                _ = await UpdaterClient.ReadFrameAsync(server, serverCts.Token).ConfigureAwait(false);
                // 读取请求后刻意不回包，逼迫客户端触发内部 RequestIoTimeout
                await Task.Delay(Timeout.Infinite, serverCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected on teardown
            }
            catch (IOException)
            {
                // client closed pipe after internal timeout
            }
        }, serverCts.Token);

        try
        {
            UpdaterClient.OverrideRequestIoTimeoutForTests.Value = TimeSpan.FromMilliseconds(150);
            var response = await UpdaterClient.SendRequestAsync(
                    "get_state",
                    pipeName: pipeName,
                    autoStartDaemon: false,
                    ct: TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.False(response.Ok);
            Assert.NotNull(response.Error);
            Assert.Contains("Timed out", response.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            UpdaterClient.OverrideRequestIoTimeoutForTests.Value = prevTimeout;
            serverCts.Cancel();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // expected
            }
        }
    }

    [Fact]
    public async Task UpdaterClient_CallerCancellation_StillPropagatesOperationCanceledException()
    {
        var pipeName = "IdeviceGui.Updater.M4Cancel." + Guid.NewGuid().ToString("N");
        var prevTimeout = UpdaterClient.OverrideRequestIoTimeoutForTests.Value;
        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        serverCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(serverCts.Token).ConfigureAwait(false);
                _ = await UpdaterClient.ReadFrameAsync(server, serverCts.Token).ConfigureAwait(false);
                callerCts.Cancel();
                await Task.Delay(Timeout.Infinite, serverCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected on teardown
            }
            catch (IOException)
            {
                // client disconnected after cancellation
            }
        }, serverCts.Token);

        try
        {
            UpdaterClient.OverrideRequestIoTimeoutForTests.Value = TimeSpan.FromSeconds(10);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                UpdaterClient.SendRequestAsync(
                        "get_state",
                        pipeName: pipeName,
                        autoStartDaemon: false,
                        ct: callerCts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
        }
        finally
        {
            UpdaterClient.OverrideRequestIoTimeoutForTests.Value = prevTimeout;
            serverCts.Cancel();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // expected
            }
        }
    }

    // ── P2: IdeviceIconHelper rc==0 但空指针或 0 字节必须报告失败 ────────────────

    [Fact]
    public void IdeviceIconHelper_ValidateIconBufferFailure_RejectsNullOrEmptyOnSuccessRc()
    {
        var siblingPath = Path.Combine(AppContext.BaseDirectory, "IdeviceIconHelper.dll");
        var helperAsmPath = File.Exists(siblingPath)
            ? siblingPath
            : FindRepoFile(
                "IdeviceGui",
                "prototype",
                "IdeviceIconHelper",
                "bin",
#if DEBUG
                "Debug",
#else
                "Release",
#endif
                "net10.0",
                "IdeviceIconHelper.dll");
        var helperAsm = Assembly.LoadFrom(helperAsmPath);
        var progType = helperAsm.GetType("IdeviceIconHelper.Program", throwOnError: true)!;
        var method = progType.GetMethod(
            "ValidateIconBufferFailure",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(method);

        object? Invoke(int rc, IntPtr ptr, ulong size) =>
            method!.Invoke(null, ["com.test.icon", rc, ptr, size, 12L, 34L, 1]);

        var nullPtr = Invoke(0, IntPtr.Zero, 1024UL);
        Assert.NotNull(nullPtr);
        Assert.Equal(-1, (int)nullPtr!.GetType().GetProperty("Rc")!.GetValue(nullPtr)!);
        Assert.Contains("empty", (string?)nullPtr.GetType().GetProperty("Error")!.GetValue(nullPtr), StringComparison.OrdinalIgnoreCase);

        var zeroSize = Invoke(0, new IntPtr(1), 0UL);
        Assert.NotNull(zeroSize);
        Assert.Equal(-1, (int)zeroSize!.GetType().GetProperty("Rc")!.GetValue(zeroSize)!);
        Assert.Contains("empty", (string?)zeroSize.GetType().GetProperty("Error")!.GetValue(zeroSize), StringComparison.OrdinalIgnoreCase);

        var oversized = Invoke(0, new IntPtr(1), 9UL * 1024UL * 1024UL);
        Assert.NotNull(oversized);
        Assert.Equal(-1, (int)oversized!.GetType().GetProperty("Rc")!.GetValue(oversized)!);
        Assert.Contains("too large", (string?)oversized.GetType().GetProperty("Error")!.GetValue(oversized), StringComparison.OrdinalIgnoreCase);

        Assert.Null(Invoke(0, new IntPtr(1), 1024UL));
        Assert.Null(Invoke(-256, IntPtr.Zero, 0UL));
    }

    // ── P2: AppDialog 关闭按钮（X）默认返回值 ──────────────────────────────────

    [Theory]
    [InlineData(MessageBoxButton.OK, MessageBoxResult.OK)]
    [InlineData(MessageBoxButton.OKCancel, MessageBoxResult.Cancel)]
    [InlineData(MessageBoxButton.YesNo, MessageBoxResult.No)]
    [InlineData(MessageBoxButton.YesNoCancel, MessageBoxResult.Cancel)]
    public void AppDialog_GetDefaultCloseResult_MatchesExpectedCancelSemantics(
        MessageBoxButton buttons,
        MessageBoxResult expected)
    {
        Assert.Equal(expected, AppDialog.GetDefaultCloseResult(buttons));
    }

    // ── P2: Theme_SegmentedInnerComboBoxStyle DropShadowEffect 位于独立兄弟 Border ─

    [Fact]
    public void ThemeFluent_SegmentedInnerComboBoxStyle_UsesSiblingBorderForDropShadowEffect()
    {
        var xamlPath = FindRepoFile("IdeviceGui", "prototype", "IdeviceShared.Wpf", "Themes", "Theme.Fluent.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var style = doc
            .Descendants(p + "Style")
            .FirstOrDefault(e => (string?)e.Attribute(x + "Key") == "Theme_SegmentedInnerComboBoxStyle");
        Assert.NotNull(style);

        var popup = style!
            .Descendants(p + "Popup")
            .FirstOrDefault(e => (string?)e.Attribute(x + "Name") == "PART_Popup");
        Assert.NotNull(popup);

        var grid = popup!.Element(p + "Grid");
        Assert.NotNull(grid);

        var directBorders = grid!.Elements(p + "Border").ToList();
        Assert.True(directBorders.Count >= 2, $"Expected shadow and content sibling Borders, got {directBorders.Count}");

        var shadowBorder = Assert.Single(directBorders, b => b.Descendants(p + "DropShadowEffect").Any());
        Assert.Empty(shadowBorder.Descendants(p + "ScrollViewer"));
        Assert.Empty(shadowBorder.Descendants(p + "StackPanel"));

        var contentBorder = Assert.Single(directBorders, b => b.Descendants(p + "ScrollViewer").Any());
        Assert.Empty(contentBorder.Descendants(p + "DropShadowEffect"));
    }
}

/// <summary>
/// M4 WPF 控件 STA 回归测试（需 Category=Ui 分层执行）。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class M4SharedHelperUiKillerTests
{
    [Fact]
    public async Task FluentScrollTrack_ArrangeOverride_RestoresHiddenButPreservesCollapsed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var track = new FluentScrollTrack
                {
                    Orientation = Orientation.Vertical,
                    Minimum = 0,
                    Maximum = 100_000,
                    ViewportSize = 24,
                    Value = 0,
                    MinThumbLength = 36,
                    Thumb = new Thumb(),
                    DecreaseRepeatButton = new RepeatButton(),
                    IncreaseRepeatButton = new RepeatButton(),
                };

                // 1) Hidden 状态进入自定义 minThumb 分支后必须恢复为 Visible
                track.Visibility = Visibility.Hidden;
                track.Thumb.Visibility = Visibility.Hidden;
                track.DecreaseRepeatButton.Visibility = Visibility.Hidden;
                track.IncreaseRepeatButton.Visibility = Visibility.Hidden;

                track.Measure(new Size(10, 400));
                track.Arrange(new Rect(0, 0, 10, 400));

                Assert.Equal(Visibility.Visible, track.Visibility);
                Assert.Equal(Visibility.Visible, track.Thumb.Visibility);
                Assert.Equal(Visibility.Visible, track.DecreaseRepeatButton.Visibility);
                Assert.Equal(Visibility.Visible, track.IncreaseRepeatButton.Visibility);

                // 2) Collapsed 状态必须原样保留：既验证真实 Arrange 路径下子控件保持 Collapsed，
                //    也直接调用 ArrangeOverride 验证 track 自身处于 Collapsed 时同样不会被覆盖为 Visible
                track.Thumb.Visibility = Visibility.Collapsed;
                track.DecreaseRepeatButton.Visibility = Visibility.Collapsed;
                track.IncreaseRepeatButton.Visibility = Visibility.Collapsed;

                track.InvalidateArrange();
                track.Measure(new Size(10, 400));
                track.Arrange(new Rect(0, 0, 10, 400));

                Assert.Equal(Visibility.Visible, track.Visibility);
                Assert.Equal(Visibility.Collapsed, track.Thumb.Visibility);
                Assert.Equal(Visibility.Collapsed, track.DecreaseRepeatButton.Visibility);
                Assert.Equal(Visibility.Collapsed, track.IncreaseRepeatButton.Visibility);

                track.Visibility = Visibility.Collapsed;
                var arrangeOverride = typeof(FluentScrollTrack).GetMethod(
                    "ArrangeOverride",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(arrangeOverride);
                arrangeOverride!.Invoke(track, [new Size(10, 400)]);

                Assert.Equal(Visibility.Collapsed, track.Visibility);
                Assert.Equal(Visibility.Collapsed, track.Thumb.Visibility);
                Assert.Equal(Visibility.Collapsed, track.DecreaseRepeatButton.Visibility);
                Assert.Equal(Visibility.Collapsed, track.IncreaseRepeatButton.Visibility);

                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}

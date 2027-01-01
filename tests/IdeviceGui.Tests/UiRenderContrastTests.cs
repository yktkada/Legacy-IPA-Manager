using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Microsoft.Data.Sqlite;
using Xunit;
using GuiAppTheme = IdeviceGui.Views.AppTheme;
using GuiThemeConfig = IdeviceGui.Views.ThemeConfig;
using IndexAppTheme = IdeviceIndex.AppTheme;
using IndexThemeConfig = IdeviceIndex.ThemeConfig;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class UiRenderContrastTests
{
    public static IEnumerable<object[]> AllThemeModes()
    {
        yield return [GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorLight];
        yield return [GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorDark];
    }

    [Theory]
    [MemberData(nameof(AllThemeModes))]
    public void SemanticPalette_PureColors_MeetWcagContrastThresholds(string themeStyle, string colorMode)
    {
        var cfg = new GuiThemeConfig(themeStyle, colorMode, false, false).Normalize();
        var isDark = GuiAppTheme.ResolveDarkMode(cfg);
        var dict = new ResourceDictionary();
        GuiAppTheme.ApplySemanticBrushes(dict, isDark, cfg.IsFluent);

        Color GetColor(string key) => ((SolidColorBrush)dict[key]).Color;

        var surface = GetColor(GuiAppTheme.SurfaceCardBrushKey);
        var canvas = GetColor(GuiAppTheme.WindowCanvasBrushKey);
        var textPrimary = GetColor(GuiAppTheme.TextPrimaryBrushKey);
        var textSecondary = GetColor(GuiAppTheme.TextSecondaryBrushKey);
        var accent = GetColor(GuiAppTheme.AccentBrushKey);
        var accentFg = GetColor(GuiAppTheme.AccentFgBrushKey);
        var selectedBg = GetColor(GuiAppTheme.SelectedRowBrushKey);
        var installedBg = GetColor(GuiAppTheme.InstalledRowBrushKey);

        Assert.True(ContrastRatio(textPrimary, surface) >= 4.5, $"{themeStyle}/{colorMode} primary vs surface");
        Assert.True(ContrastRatio(textPrimary, canvas) >= 4.5, $"{themeStyle}/{colorMode} primary vs canvas");
        Assert.True(ContrastRatio(textSecondary, surface) >= 4.0, $"{themeStyle}/{colorMode} secondary vs surface");
        Assert.True(ContrastRatio(accentFg, accent) >= 3.3, $"{themeStyle}/{colorMode} accentFg vs accent");
        Assert.True(ContrastRatio(textPrimary, selectedBg) >= 4.5, $"{themeStyle}/{colorMode} primary vs selected");
        Assert.True(ContrastRatio(textPrimary, installedBg) >= 4.5, $"{themeStyle}/{colorMode} primary vs installed");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(AllThemeModes))]
    public void IdeviceGui_LibraryRows_And_QueueProgress_RenderWithLegibleContrast(string themeStyle, string colorMode)
    {
        using var ws = new TestWorkspace($"render-gui-{themeStyle}-{colorMode}");
        RunOnSta(() =>
        {
            var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("data"));
            try
            {
                using var zhScope = IdeviceGui.Resources.Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var prevTheme = GuiAppTheme.SetActiveConfigForTesting(new GuiThemeConfig(themeStyle, colorMode, false, false));
                try
                {
                    var cli = new FakeCliRunner();
                    var afc = new FakeAfcHelper();
                    var win = new MainWindow(cli, afc, scanRootOverride: ws.Root)
                    {
                        Width = 1280,
                        Height = 760,
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var vm = Assert.IsType<MainViewModel>(win.DataContext);
                    try
                    {
                        GuiAppTheme.EnsureForWindow(win, new GuiThemeConfig(themeStyle, colorMode, false, false));
                        win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(150));

                        var normalRow = new LibraryRow { Id = 1, BundleId = "com.contrast.normal", Name = "MMMMNormalApp", ExistsFlag = true };
                        var installedYesRow = new LibraryRow { Id = 2, BundleId = "com.contrast.yes", Name = "MMMMInstalledYes", ExistsFlag = true, InstalledState = LibraryInstalledState.Yes };
                        var installedOtherRow = new LibraryRow { Id = 3, BundleId = "com.contrast.other", Name = "MMMMInstalledOther", ExistsFlag = true, InstalledState = LibraryInstalledState.OtherVersion };
                        var multiRow = new LibraryRow { Id = 4, BundleId = "com.contrast.multi", Name = "MMMMMultiSelected", ExistsFlag = true, IsMultiSelected = true };
                        var missingRow = new LibraryRow { Id = 5, BundleId = "com.contrast.missing", Name = "MMMMMissingApp", ExistsFlag = false };
                        var rows = new[] { normalRow, installedYesRow, installedOtherRow, multiRow, missingRow };
                        foreach (var r in rows)
                            r.RefreshThemeAppearance();

                        BindingOperations.ClearBinding(win.LibraryGrid, ItemsControl.ItemsSourceProperty);
                        BindingOperations.ClearBinding(win.LibraryGrid, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                        win.ApplyLibraryColumns(LibraryColumns.DefaultStates);
                        win.LibraryGrid.ItemsSource = rows;
                        win.LibraryGrid.SelectedIndex = -1;
                        PumpDispatcher(TimeSpan.FromMilliseconds(140));
                        win.LibraryGrid.UpdateLayout();

                        // 1. Sample unselected rows across all states (Name cell + ✓ cell)
                        var normalNameBounds = GetCellBoundsInAncestor(win.LibraryGrid, normalRow, "MMMMNormalApp", insetX: 4, insetY: 3);
                        var yesNameBounds = GetCellBoundsInAncestor(win.LibraryGrid, installedYesRow, "MMMMInstalledYes", insetX: 4, insetY: 3);
                        var yesTickBounds = GetCellBoundsInAncestor(win.LibraryGrid, installedYesRow, "✓", insetX: 2, insetY: 3);
                        var otherNameBounds = GetCellBoundsInAncestor(win.LibraryGrid, installedOtherRow, "MMMMInstalledOther", insetX: 4, insetY: 3);
                        var multiNameBounds = GetCellBoundsInAncestor(win.LibraryGrid, multiRow, "MMMMMultiSelected", insetX: 4, insetY: 3);
                        var missingNameBounds = GetCellBoundsInAncestor(win.LibraryGrid, missingRow, "MMMMMissingApp", insetX: 4, insetY: 3);

                        var gridBmpBeforeSelect = CaptureBitmap(win.LibraryGrid);
                        var normalMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, normalNameBounds);
                        var yesMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, yesNameBounds);
                        var yesTickMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, yesTickBounds);
                        var otherMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, otherNameBounds);
                        var multiMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, multiNameBounds);
                        var missingMetrics = AnalyzeTextContrast(gridBmpBeforeSelect, missingNameBounds);

                        AssertContrast($"{themeStyle}/{colorMode} Gui NormalRow", normalMetrics, minRatio: 4.5);
                        AssertContrast($"{themeStyle}/{colorMode} Gui InstalledYes", yesMetrics, minRatio: 4.5);
                        AssertContrast($"{themeStyle}/{colorMode} Gui InstalledYesTick", yesTickMetrics, minRatio: 4.0);
                        AssertContrast($"{themeStyle}/{colorMode} Gui InstalledOther", otherMetrics, minRatio: 4.5);
                        AssertContrast($"{themeStyle}/{colorMode} Gui MultiSelected", multiMetrics, minRatio: 4.0);
                        AssertContrast($"{themeStyle}/{colorMode} Gui MissingRow", missingMetrics, minRatio: 1.6);

                        // 2. Select normalRow and verify background shifts and text contrast stays >= 4.5
                        win.LibraryGrid.SelectedItem = normalRow;
                        PumpDispatcher(TimeSpan.FromMilliseconds(120));
                        win.LibraryGrid.UpdateLayout();

                        var gridBmpAfterSelect = CaptureBitmap(win.LibraryGrid);
                        var selectedMetrics = AnalyzeTextContrast(gridBmpAfterSelect, normalNameBounds);
                        AssertContrast($"{themeStyle}/{colorMode} Gui SelectedRow", selectedMetrics, minRatio: 4.5);
                        Assert.True(
                            ColorDelta(normalMetrics.Background, selectedMetrics.Background) >= 6,
                            $"{themeStyle}/{colorMode} Gui SelectedRow background did not visibly change on selection: {normalMetrics.Background} -> {selectedMetrics.Background}");

                        // 3. Toolbar button rendered contrast (e.g. SettingsButton)
                        var settingsBtn = Assert.IsType<Button>(win.FindName("SettingsButton"));
                        var settingsBtnBmp = CaptureBitmap(settingsBtn);
                        var settingsMetrics = AnalyzeTextContrast(
                            settingsBtnBmp,
                            new Int32Rect(3, 3, Math.Max(4, settingsBtnBmp.PixelWidth - 6), Math.Max(4, settingsBtnBmp.PixelHeight - 6)));
                        AssertContrast($"{themeStyle}/{colorMode} Gui SettingsButton", settingsMetrics, minRatio: 4.5);

                        // 4. QueueList transfer progress stages (Pulse -> 45% -> Paused -> Selected+Progress -> Done)
                        var queueItem = new QueueItem
                        {
                            Udid = "contrast-udid",
                            Kind = JobKind.Install,
                            BundleId = "com.contrast.queue",
                            FilePath = @"C:\fake\contrast.ipa",
                            ExpectedUncompressedBytes = 4096,
                        };
                        var job = new JobViewModel(queueItem, "iPhone 5")
                        {
                            Status = QueueStatus.Installing,
                        };

                        var queueBox = Assert.IsType<ListBox>(win.FindName("QueueList"));
                        BindingOperations.ClearBinding(queueBox, ItemsControl.ItemsSourceProperty);
                        BindingOperations.ClearBinding(queueBox, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                        queueBox.ItemsSource = new[] { job };
                        queueBox.SelectedIndex = -1;
                        PumpDispatcher(TimeSpan.FromMilliseconds(120));
                        queueBox.UpdateLayout();

                        VerifyQueueItemRenderedStates(
                            queueBox,
                            labelPrefix: $"{themeStyle}/{colorMode} GuiQueue",
                            setPercent: p => job.Percent = p,
                            setPaused: () => job.Status = QueueStatus.Paused,
                            setDone: () => job.Status = QueueStatus.Done);
                    }
                    finally
                    {
                        CloseWindowAndPump(win);
                        PumpUntilCompleted(vm.ShutdownAsync());
                        vm.DetachAppEvents();
                    }
                }
                finally
                {
                    GuiAppTheme.SetActiveConfigForTesting(prevTheme);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
            }
        });
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(AllThemeModes))]
    public void IdeviceIndex_ResultsRows_And_QueueProgress_RenderWithLegibleContrast(string themeStyle, string colorMode)
    {
        using var ws = new TestWorkspace($"render-idx-{themeStyle}-{colorMode}");
        var dbPath = CreateSampleIndexDb(ws);
        try
        {
            RunOnSta(() =>
            {
                using var zhScope = IdeviceIndex.Resources.Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var prevTheme = IndexAppTheme.SetActiveConfigForTesting(new IndexThemeConfig(themeStyle, colorMode, false, false));
                try
                {
                    var win = new IdeviceIndex.MainWindow(dbPath)
                    {
                        Width = 1280,
                        Height = 760,
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    try
                    {
                        IndexAppTheme.EnsureForWindow(win, new IndexThemeConfig(themeStyle, colorMode, false, false));
                        win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(160));

                        var normalRow = new IdeviceIndex.IndexRow
                        {
                            Id = "r-normal",
                            BundleId = "com.idx.normal",
                            Title = "MMMMIndexNormal",
                            Version = "1.0.0",
                            MinOs = "6.0",
                            Size = 1024 * 1024,
                            SizeExact = true,
                            DeviceMask = 2,
                        };
                        var multiRow = new IdeviceIndex.IndexRow
                        {
                            Id = "r-multi",
                            BundleId = "com.idx.multi",
                            Title = "MMMMIndexMulti",
                            Version = "2.0.0",
                            MinOs = "7.0",
                            Size = 2048 * 1024,
                            SizeExact = true,
                            DeviceMask = 4,
                            IsMultiSelected = true,
                        };
                        normalRow.RefreshThemeAppearance();
                        multiRow.RefreshThemeAppearance();

                        BindingOperations.ClearBinding(win.ResultsGrid, ItemsControl.ItemsSourceProperty);
                        BindingOperations.ClearBinding(win.ResultsGrid, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                        win.ResultsGrid.ItemsSource = new[] { normalRow, multiRow };
                        win.ResultsGrid.SelectedIndex = -1;
                        PumpDispatcher(TimeSpan.FromMilliseconds(140));
                        win.ResultsGrid.UpdateLayout();

                        var normalBounds = GetCellBoundsInAncestor(win.ResultsGrid, normalRow, "MMMMIndexNormal", insetX: 4, insetY: 3);
                        var multiBounds = GetCellBoundsInAncestor(win.ResultsGrid, multiRow, "MMMMIndexMulti", insetX: 4, insetY: 3);

                        var bmpBeforeSelect = CaptureBitmap(win.ResultsGrid);
                        var normalMetrics = AnalyzeTextContrast(bmpBeforeSelect, normalBounds);
                        var multiMetrics = AnalyzeTextContrast(bmpBeforeSelect, multiBounds);

                        AssertContrast($"{themeStyle}/{colorMode} Idx NormalRow", normalMetrics, minRatio: 4.5);
                        AssertContrast($"{themeStyle}/{colorMode} Idx MultiSelected", multiMetrics, minRatio: 4.0);

                        // Select normalRow -> background shifts and text contrast stays >= 4.5
                        win.ResultsGrid.SelectedItem = normalRow;
                        PumpDispatcher(TimeSpan.FromMilliseconds(120));
                        win.ResultsGrid.UpdateLayout();

                        var selRowContainer = Assert.IsType<DataGridRow>(win.ResultsGrid.ItemContainerGenerator.ContainerFromItem(normalRow));
                        var bmpAfterSelect = CaptureBitmap(win.ResultsGrid);
                        var selectedMetrics = AnalyzeTextContrast(bmpAfterSelect, normalBounds);
                        AssertContrast($"{themeStyle}/{colorMode} Idx SelectedRow", selectedMetrics, minRatio: 4.5);
                        Assert.True(
                            ColorDelta(normalMetrics.Background, selectedMetrics.Background) >= 6,
                            $"{themeStyle}/{colorMode} Idx SelectedRow bg unchanged: {normalMetrics.Background} -> {selectedMetrics.Background}, sel={selRowContainer.IsSelected}, rowBg={selRowContainer.Background}, selectedItem={(win.ResultsGrid.SelectedItem == normalRow)}");

                        // Download QueueList contrast + progress fill split + selection border
                        var dlJob = new IdeviceIndex.DownloadJobRow(
                            normalRow,
                            IdeviceIndex.DownloadQueueColumns.OrderedVisible(IdeviceIndex.DownloadQueueColumns.Default))
                        {
                            Status = IdeviceIndex.DownloadJobStatus.Downloading,
                        };

                        win.QueueList.ItemsSource = new[] { dlJob };
                        win.QueueList.SelectedIndex = -1;
                        PumpDispatcher(TimeSpan.FromMilliseconds(120));
                        win.QueueList.UpdateLayout();

                        VerifyQueueItemRenderedStates(
                            win.QueueList,
                            labelPrefix: $"{themeStyle}/{colorMode} IdxQueue",
                            setPercent: p => dlJob.Percent = p,
                            setPaused: () => dlJob.Status = IdeviceIndex.DownloadJobStatus.Paused,
                            setDone: () => dlJob.Status = IdeviceIndex.DownloadJobStatus.Succeeded);
                    }
                    finally
                    {
                        CloseWindowAndPump(win);
                    }
                }
                finally
                {
                    IndexAppTheme.SetActiveConfigForTesting(prevTheme);
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static void VerifyQueueItemRenderedStates(
        ListBox queueBox,
        string labelPrefix,
        Action<double> setPercent,
        Action setPaused,
        Action setDone)
    {
        var itemContainer = Assert.IsType<ListBoxItem>(queueBox.ItemContainerGenerator.ContainerFromIndex(0));
        var rowBounds = GetBoundsInAncestor(queueBox, itemContainer, insetX: 2, insetY: 2);

        // A. Pulse (0%)
        var bmpPulse = CaptureBitmap(queueBox);
        var pulseFullMetrics = AnalyzeTextContrast(bmpPulse, rowBounds);
        AssertContrast($"{labelPrefix} Pulse", pulseFullMetrics, minRatio: 4.0);

        // B. Active 45%: verify left filled region differs visually from right unfilled track, and text stays legible
        setPercent(45d);
        PumpDispatcher(TimeSpan.FromMilliseconds(100));
        queueBox.UpdateLayout();

        var bmpActive45 = CaptureBitmap(queueBox);
        SplitLeftRight(rowBounds, leftFraction: 0.35, rightStartFraction: 0.60, out var leftRect, out var rightRect);
        var activeLeft = AnalyzeTextContrast(bmpActive45, leftRect);
        var activeRight = AnalyzeTextContrast(bmpActive45, rightRect);
        AssertContrast($"{labelPrefix} Active45Left", activeLeft, minRatio: 4.0);
        Assert.True(
            ColorDelta(activeLeft.Background, activeRight.Background) >= 6,
            $"{labelPrefix} Active45 progress fill ({activeLeft.Background}) did not contrast with track ({activeRight.Background})");

        // C. Selected + Active 45%: selection must keep progress fill visible (left still != right) AND change outer border pixels
        queueBox.SelectedIndex = 0;
        PumpDispatcher(TimeSpan.FromMilliseconds(100));
        queueBox.UpdateLayout();
        var bmpSelected45 = CaptureBitmap(queueBox);
        var selectedLeft = AnalyzeTextContrast(bmpSelected45, leftRect);
        var selectedRight = AnalyzeTextContrast(bmpSelected45, rightRect);
        AssertContrast($"{labelPrefix} Selected45Left", selectedLeft, minRatio: 4.0);
        Assert.True(
            ColorDelta(selectedLeft.Background, selectedRight.Background) >= 6,
            $"{labelPrefix} Selected45 covered up progress bar: left={selectedLeft.Background}, right={selectedRight.Background}");
        Assert.NotEqual(
            PixelHash(bmpActive45, GetBoundsInAncestor(queueBox, itemContainer, insetX: 0, insetY: 0)),
            PixelHash(bmpSelected45, GetBoundsInAncestor(queueBox, itemContainer, insetX: 0, insetY: 0)));

        // D. Paused 45%: keeps progress ratio fill in Paused tint + legible text
        queueBox.SelectedIndex = -1;
        setPaused();
        PumpDispatcher(TimeSpan.FromMilliseconds(100));
        queueBox.UpdateLayout();
        var bmpPaused45 = CaptureBitmap(queueBox);
        var pausedLeft = AnalyzeTextContrast(bmpPaused45, leftRect);
        var pausedRight = AnalyzeTextContrast(bmpPaused45, rightRect);
        AssertContrast($"{labelPrefix} Paused45Left", pausedLeft, minRatio: 4.0);
        Assert.True(
            ColorDelta(pausedLeft.Background, pausedRight.Background) >= 5,
            $"{labelPrefix} Paused45 fill ({pausedLeft.Background}) did not contrast with track ({pausedRight.Background})");
        Assert.True(
            ColorDelta(activeLeft.Background, pausedLeft.Background) >= 5,
            $"{labelPrefix} Paused45 fill ({pausedLeft.Background}) matched Active45 ({activeLeft.Background})");

        // E. Done: track collapsed, text still >= 4.5, left and right track background uniform again
        setDone();
        PumpDispatcher(TimeSpan.FromMilliseconds(100));
        queueBox.UpdateLayout();
        var bmpDone = CaptureBitmap(queueBox);
        var doneMetrics = AnalyzeTextContrast(bmpDone, rowBounds);
        AssertContrast($"{labelPrefix} Done", doneMetrics, minRatio: 4.5);
    }

    private static Int32Rect GetCellBoundsInAncestor(DataGrid grid, object item, string expectedText, int insetX, int insetY)
    {
        var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(item));
        row.ApplyTemplate();

        DataGridCell? matchedCell = null;
        foreach (var cell in FindVisualDescendants<DataGridCell>(row))
        {
            if (FindVisualDescendants<TextBlock>(cell).Any(tb =>
                    tb.Visibility == Visibility.Visible &&
                    string.Equals(tb.Text?.Trim(), expectedText, StringComparison.Ordinal)))
            {
                matchedCell = cell;
                break;
            }
        }

        Assert.NotNull(matchedCell);
        return GetBoundsInAncestor(grid, matchedCell!, insetX, insetY);
    }

    private static Int32Rect GetBoundsInAncestor(Visual ancestor, FrameworkElement element, int insetX, int insetY)
    {
        var transform = element.TransformToAncestor(ancestor);
        var topLeft = transform.Transform(new Point(0, 0));
        var bottomRight = transform.Transform(new Point(element.ActualWidth, element.ActualHeight));

        var x = Math.Max(0, (int)Math.Floor(topLeft.X) + insetX);
        var y = Math.Max(0, (int)Math.Floor(topLeft.Y) + insetY);
        var right = (int)Math.Ceiling(bottomRight.X) - insetX;
        var bottom = (int)Math.Ceiling(bottomRight.Y) - insetY;
        var width = Math.Max(8, right - x);
        var height = Math.Max(6, bottom - y);
        return new Int32Rect(x, y, width, height);
    }

    private static void SplitLeftRight(
        Int32Rect full,
        double leftFraction,
        double rightStartFraction,
        out Int32Rect left,
        out Int32Rect right)
    {
        var lw = Math.Max(8, (int)(full.Width * leftFraction));
        var rx = full.X + Math.Max(lw + 4, (int)(full.Width * rightStartFraction));
        var rw = Math.Max(8, (full.X + full.Width) - rx);
        left = new Int32Rect(full.X, full.Y, lw, full.Height);
        right = new Int32Rect(rx, full.Y, rw, full.Height);
    }

    private static BitmapSource CaptureBitmap(FrameworkElement element)
    {
        Assert.True(element.ActualWidth > 1 && element.ActualHeight > 1,
            $"Element {element.GetType().Name} has zero render size ({element.ActualWidth}x{element.ActualHeight}).");

        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        // Render through VisualBrush at (0,0) so parent VisualOffset does not shift the captured element out of frame.
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(element)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, width, height));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private sealed record ContrastMetrics(Color Background, Color Foreground, double Ratio, int InkPixelCount);

    private static ContrastMetrics AnalyzeTextContrast(BitmapSource bmp, Int32Rect region)
    {
        var clampedX = Math.Clamp(region.X, 0, Math.Max(0, bmp.PixelWidth - 1));
        var clampedY = Math.Clamp(region.Y, 0, Math.Max(0, bmp.PixelHeight - 1));
        var clampedW = Math.Clamp(region.Width, 1, bmp.PixelWidth - clampedX);
        var clampedH = Math.Clamp(region.Height, 1, bmp.PixelHeight - clampedY);

        var stride = bmp.PixelWidth * 4;
        var pixels = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(pixels, stride, 0);

        var counts = new Dictionary<uint, int>();
        var sampled = new List<Color>(clampedW * clampedH);
        for (var y = clampedY; y < clampedY + clampedH; y++)
        {
            var rowOffset = y * stride;
            for (var x = clampedX; x < clampedX + clampedW; x++)
            {
                var i = rowOffset + x * 4;
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                var c = Color.FromRgb(r, g, b);
                sampled.Add(c);
                var key = ((uint)r << 16) | ((uint)g << 8) | b;
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        // Most frequent pixel inside padded cell bounds is the background fill.
        var bgKey = counts.MaxBy(kv => kv.Value).Key;
        var bg = Color.FromRgb((byte)(bgKey >> 16), (byte)(bgKey >> 8), (byte)bgKey);

        // Identify anti-aliased glyph pixels that differ visibly from the background fill,
        // and evaluate contrast from the top-10% strongest glyph stem pixels.
        var ink = sampled
            .Where(c => ColorDelta(c, bg) >= 12)
            .OrderByDescending(c => ContrastRatio(c, bg))
            .ToList();

        if (ink.Count == 0)
            return new ContrastMetrics(bg, bg, 1.0, 0);

        var takeCount = Math.Max(1, ink.Count / 10);
        var sumR = 0;
        var sumG = 0;
        var sumB = 0;
        for (var i = 0; i < takeCount; i++)
        {
            sumR += ink[i].R;
            sumG += ink[i].G;
            sumB += ink[i].B;
        }

        var fg = Color.FromRgb((byte)(sumR / takeCount), (byte)(sumG / takeCount), (byte)(sumB / takeCount));
        return new ContrastMetrics(bg, fg, ContrastRatio(fg, bg), ink.Count);
    }

    private static ulong PixelHash(BitmapSource bmp, Int32Rect region)
    {
        var clampedX = Math.Clamp(region.X, 0, Math.Max(0, bmp.PixelWidth - 1));
        var clampedY = Math.Clamp(region.Y, 0, Math.Max(0, bmp.PixelHeight - 1));
        var clampedW = Math.Clamp(region.Width, 1, bmp.PixelWidth - clampedX);
        var clampedH = Math.Clamp(region.Height, 1, bmp.PixelHeight - clampedY);
        var stride = bmp.PixelWidth * 4;
        var pixels = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(pixels, stride, 0);

        ulong hash = 14695981039346656037UL;
        for (var y = clampedY; y < clampedY + clampedH; y++)
        {
            var rowOffset = y * stride;
            for (var x = clampedX; x < clampedX + clampedW; x++)
            {
                var i = rowOffset + x * 4;
                hash ^= pixels[i];
                hash *= 1099511628211UL;
                hash ^= pixels[i + 1];
                hash *= 1099511628211UL;
                hash ^= pixels[i + 2];
                hash *= 1099511628211UL;
            }
        }
        return hash;
    }

    private static void AssertContrast(string context, ContrastMetrics metrics, double minRatio)
    {
        Assert.True(
            metrics.InkPixelCount >= 8,
            $"{context}: expected visible rendered glyph pixels (>=8), got {metrics.InkPixelCount} on bg={metrics.Background}.");
        Assert.True(
            metrics.Ratio >= minRatio,
            $"{context}: WCAG contrast {metrics.Ratio:F2} < {minRatio:F2} (fg={metrics.Foreground}, bg={metrics.Background}).");
    }

    private static int ColorDelta(Color a, Color b)
        => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var lighter = Math.Max(la, lb);
        var darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                yield return typed;
            foreach (var nested in FindVisualDescendants<T>(child))
                yield return nested;
        }
    }

    private static string CreateSampleIndexDb(TestWorkspace ws)
    {
        var dbPath = ws.Full("index.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT,
                version TEXT,
                min_os TEXT,
                min_os_num INTEGER,
                size INTEGER,
                size_exact INTEGER,
                device_mask INTEGER,
                icon TEXT,
                category TEXT,
                subgenre TEXT,
                developer TEXT
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_id TEXT,
                url TEXT NOT NULL,
                page TEXT,
                size INTEGER,
                sha256 TEXT
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL,
                lang TEXT NOT NULL,
                text TEXT NOT NULL
            );
            INSERT INTO meta VALUES ('schema_version', '1');
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
            VALUES ('pkg-contrast', 'com.test.contrast', 'com.test.contrast', 'ContrastApp', '1.0', '6.0', 60000, 1024, 1, 2, '', 'Games', '', 'Dev');
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256)
            VALUES ('pkg-contrast', 'src1', 'https://example.com/contrast.ipa', '', 1024, NULL);
            """;
        cmd.ExecuteNonQuery();
        return dbPath;
    }

    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try
                {
                    dispatcher.InvokeShutdown();
                }
                catch
                {
                    // Ignore dispatcher shutdown cleanup errors
                }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(
            done.Wait(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken),
            "UiRenderContrastTests STA thread timed out after 60s.");
        thread.Join(TimeSpan.FromSeconds(5));
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = duration,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void CloseWindowAndPump(Window window)
    {
        var isClosed = false;
        var frame = new DispatcherFrame();
        window.Closed += (_, _) =>
        {
            isClosed = true;
            frame.Continue = false;
        };
        window.Close();
        if (isClosed) return;

        var timeout = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            frame.Continue = false;
        };
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
    }

    private static void PumpUntilCompleted(Task task, int timeoutMs = 15_000)
    {
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(timeoutMs),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        _ = task.ContinueWith(
            _ => dispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        timer.Start();
        if (!task.IsCompleted)
            Dispatcher.PushFrame(frame);
        timer.Stop();
        if (!task.IsCompleted)
            throw new TimeoutException($"PumpUntilCompleted timed out after {timeoutMs}ms waiting for task completion.");
        task.GetAwaiter().GetResult();
    }
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Shapes;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.Library;

namespace IdeviceGui.Views;

/// <summary>
/// A3 控件模板预热 + B3 埋点（§3.2 A3 / §3.3 B3）：
/// 使用离屏虚拟 <see cref="DataGrid"/> 分帧执行 <c>Measure</c>/<c>Arrange</c>，
/// 提前覆盖行模板、单元格模板、列头、滚动条、矢量图标 <see cref="Path"/> 与设备页签模板，
/// 单帧工作在 <see cref="ControlWarmupSession.FrameBudgetMs"/> 左右，避免单个 Idle 回调长时间阻塞输入/渲染。
/// </summary>
internal static class ControlWarmup
{
    public const int DefaultWarmupRows = 20;

    /// <summary>分帧预热默认行数：420px 高 / 32px 行高约 13 行，14 行仍覆盖行/单元格模板与滚动条实现，同时减少 ~30% 行测量工作。</summary>
    public const int FrameWarmupRows = 14;

    private static bool _warmedUp;

    internal static bool HasWarmedUp => _warmedUp;

    /// <summary>同步执行一次完整离屏控件预热（仅首次调用生效；基准/测试用，主窗口走分帧 <see cref="BeginFrameWarmup"/>）。</summary>
    public static long WarmupLibraryControls(FrameworkElement host, int rowCount = DefaultWarmupRows)
    {
        var session = BeginFrameWarmup(host, rowCount);
        if (session is null) return 0L;
        while (!session.Step())
        {
        }

        return session.TotalElapsedUs;
    }

    /// <summary>开始分帧预热（仅首次调用返回会话；调用方逐帧调用 <see cref="ControlWarmupSession.Step"/> 直至完成）。</summary>
    internal static ControlWarmupSession? BeginFrameWarmup(FrameworkElement host, int rowCount = FrameWarmupRows)
    {
        if (_warmedUp) return null;
        _warmedUp = true;
        return new ControlWarmupSession(host, Math.Clamp(rowCount, 1, 64));
    }

    internal static void ResetForTesting() => _warmedUp = false;
}

/// <summary>分帧控件预热会话：每次 <see cref="Step"/> 只做一个有界的预热阶段（行模板按预算增量实例化）。</summary>
internal sealed class ControlWarmupSession
{
    internal const double FrameBudgetMs = 6.0;

    private const double GridWidth = 720;
    private const double GridFullHeight = 420;
    private const double PanelWidth = 740;
    private const double PanelHeight = 440;
    private const double RowHeight = 32;

    private readonly FrameworkElement _host;
    private readonly int _rowCount;
    private readonly List<LibraryRow> _allRows;
    private readonly ObservableCollection<LibraryRow> _visibleRows = new();

    private Grid? _panel;
    private DataGrid? _grid;
    private ScrollBar? _scrollBar;
    private Path? _iconPath;

    private int _nextRowToAdd;
    private int _stage;
    private bool _completed;
    private long _totalUs;
    private int _frameCount;
    private long _maxFrameUs;
    private int _maxFrameStage = -1;

    internal ControlWarmupSession(FrameworkElement host, int rowCount)
    {
        _host = host;
        _rowCount = rowCount;
        _allRows = new List<LibraryRow>(rowCount);
        for (var i = 0; i < rowCount; i++)
        {
            _allRows.Add(new LibraryRow
            {
                Id = -(i + 1),
                FilePath = $"warmup_{i}.ipa",
                FileName = $"warmup_{i}.ipa",
                Name = $"Warmup {i}",
                BundleId = $"com.warmup.app{i}",
                Version = "1.0",
                MinOs = "6.0",
                FileSize = 1024,
                AppSize = 2048,
            });
        }
    }

    internal bool Completed => _completed;
    internal long TotalElapsedUs => _totalUs;
    internal int FrameCount => _frameCount;
    internal long MaxFrameUs => _maxFrameUs;

    /// <summary>执行当前帧的预热阶段；返回 true 表示整个预热已完成（并已写 B3 总计时日志）。</summary>
    internal bool Step()
    {
        if (_completed) return true;
        var frameWatch = Stopwatch.StartNew();
        var prevStage = _stage;
        var failed = false;
        try
        {
            Advance(frameWatch);
        }
        catch
        {
            // 预热失败绝不影响主流程
            failed = true;
        }
        frameWatch.Stop();

        var stepUs = (long)Math.Round(frameWatch.Elapsed.TotalMicroseconds);
        if (stepUs < 0) stepUs = 0;
        _totalUs += stepUs;
        _frameCount++;
        if (stepUs > _maxFrameUs)
        {
            _maxFrameUs = stepUs;
            _maxFrameStage = prevStage;
        }

        if (failed || _stage >= 5)
        {
            _completed = true;
            Cleanup();
            WriteLog();
        }

        return _completed;
    }

    private void Advance(Stopwatch frameWatch)
    {
        switch (_stage)
        {
            case 0:
                BuildGridSkeleton();
                _stage = 1;
                break;
            case 1:
                WarmDeviceTabTemplate();
                _stage = 2;
                break;
            case 2:
                MeasureGridSkeleton();
                _stage = 3;
                break;
            case 3:
                AddRowsWithinBudget(frameWatch);
                break;
            case 4:
                FinishLayout();
                _stage = 5;
                break;
            default:
                _stage = 5;
                break;
        }
    }

    /// <summary>首行模板编译完成后，每次布局合并添加的行数（减少重复 Measure/Arrange/UpdateLayout）。</summary>
    private const int BatchRowsPerLayout = 5;

    private void BuildGridSkeleton()
    {
        var grid = new DataGrid
        {
            Width = GridWidth,
            Height = GridFullHeight,
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            HeadersVisibility = DataGridHeadersVisibility.All,
            RowHeight = RowHeight,
            RowStyle = _host.TryFindResource("LibraryRowStyle") as Style,
            CellStyle = _host.TryFindResource("LibraryCellStyle") as Style,
            RowHeaderStyle = _host.TryFindResource("Theme_GroupedRowHeaderStyle") as Style,
            ItemsSource = _visibleRows,
        };
        VirtualizingPanel.SetIsVirtualizing(grid, true);
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Item);

        grid.Columns.Add(new DataGridTemplateColumn
        {
            Width = 22,
            CellTemplate = _host.TryFindResource("InstalledCellTemplate") as DataTemplate,
            CellStyle = _host.TryFindResource("LibraryInstalledCellStyle") as Style,
        });
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Width = 32,
            CellTemplate = _host.TryFindResource("IconCellTemplate") as DataTemplate,
            CellStyle = _host.TryFindResource("LibraryIconCellStyle") as Style,
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Name",
            Width = 180,
            Binding = new Binding(nameof(LibraryRow.NameText)),
        });

        _scrollBar = new ScrollBar { Orientation = Orientation.Vertical, Width = 12, Height = 120 };
        _iconPath = new Path { Data = IdeviceShared.ThemeIcons.Library, Width = 14, Height = 14 };

        _panel = new Grid { Width = PanelWidth, Height = PanelHeight };
        _panel.Children.Add(grid);
        _panel.Children.Add(_scrollBar);
        _panel.Children.Add(_iconPath);
        _grid = grid;
    }

    private void WarmDeviceTabTemplate()
    {
        // B5 预热：离屏实例化一次设备 TabItem 模板，摊平首次挂接在线设备 Tab 的模板编译抖动。
        if (_host.TryFindResource("Theme_DeviceTabTemplate") is not ControlTemplate deviceTabTemplate) return;
        var deviceTabs = new TabControl { Height = 32, VerticalAlignment = VerticalAlignment.Top };
        deviceTabs.Items.Add(new TabItem { Header = "Warmup", Template = deviceTabTemplate });
        var tabHost = new Grid { Width = 200, Height = 40 };
        tabHost.Children.Add(deviceTabs);
        var box = new Size(200, 40);
        tabHost.Measure(box);
        tabHost.Arrange(new Rect(box));
        tabHost.UpdateLayout();
    }

    private void MeasureGridSkeleton()
    {
        // 先只测量无行骨架：列头/行头/DataGrid 模板与显式 ScrollBar/Path 各自编译一次。
        LayoutPanel();
    }

    private void AddRowsWithinBudget(Stopwatch frameWatch)
    {
        var grid = _grid;
        if (grid is null)
        {
            _stage = 5;
            return;
        }

        // 首行单独布局一次以编译 DataGridRow / 单元格模板，避免与后续行叠加单帧峰值。
        if (_nextRowToAdd == 0 && _rowCount > 0)
        {
            _visibleRows.Add(_allRows[_nextRowToAdd]);
            _nextRowToAdd++;
            LayoutPanel();
            if (_nextRowToAdd >= _rowCount) _stage = 4;
            return;
        }

        // 模板已编译且 Grid 高度固定为 GridFullHeight：按批加入并仅执行一次 LayoutPanel，避免逐行改高度触发 14 次全表重排。
        while (_nextRowToAdd < _rowCount)
        {
            var batchEnd = Math.Min(_rowCount, _nextRowToAdd + BatchRowsPerLayout);
            while (_nextRowToAdd < batchEnd)
            {
                _visibleRows.Add(_allRows[_nextRowToAdd]);
                _nextRowToAdd++;
            }
            LayoutPanel();
            if (frameWatch.Elapsed.TotalMilliseconds >= FrameBudgetMs) return;
        }

        _stage = 4;
    }

    private void FinishLayout()
    {
        var grid = _grid;
        if (grid is null) return;
        if (Math.Abs(grid.Height - GridFullHeight) > 0.5)
        {
            grid.Height = GridFullHeight;
            LayoutPanel();
        }
    }

    private void LayoutPanel()
    {
        var panel = _panel;
        if (panel is null) return;
        var box = new Size(PanelWidth, PanelHeight);
        panel.Measure(box);
        panel.Arrange(new Rect(box));
        panel.UpdateLayout();
    }

    private void Cleanup()
    {
        if (_panel is not null)
        {
            _panel.Children.Clear();
            _panel = null;
        }
        _grid = null;
        _scrollBar = null;
        _iconPath = null;
        _visibleRows.Clear();
        _allRows.Clear();
    }

    private void WriteLog()
    {
        if (!PerfProbeLog.IsEnabled) return;
        PerfProbeLog.WritePhase(
            "B3-ControlWarmup",
            $"rows={_rowCount} frames={_frameCount} max_frame_us={_maxFrameUs} max_stage={_maxFrameStage} elapsed_us={_totalUs}");
    }
}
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
/// 使用离屏 20 行虚拟 <see cref="DataGrid"/> 执行一次 <c>Measure</c>/<c>Arrange</c>，
/// 提前覆盖行模板、单元格模板、列头、滚动条与矢量图标 <see cref="Path"/>，降低首次交互抖动。
/// </summary>
internal static class ControlWarmup
{
    public const int DefaultWarmupRows = 20;

    private static bool _warmedUp;

    internal static bool HasWarmedUp => _warmedUp;

    /// <summary>执行一次离屏控件预热（仅首次调用生效，可安全重复调用）。</summary>
    public static long WarmupLibraryControls(FrameworkElement host, int rowCount = DefaultWarmupRows)
    {
        if (_warmedUp) return 0L;
        _warmedUp = true;

        var sw = Stopwatch.StartNew();
        try
        {
            var rows = new List<LibraryRow>(rowCount);
            for (var i = 0; i < rowCount; i++)
            {
                rows.Add(new LibraryRow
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

            var grid = new DataGrid
            {
                Width = 720,
                Height = 420,
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.All,
                RowHeight = 32,
                RowStyle = host.TryFindResource("LibraryRowStyle") as Style,
                CellStyle = host.TryFindResource("LibraryCellStyle") as Style,
                RowHeaderStyle = host.TryFindResource("LibraryRowHeaderStyle") as Style,
                ItemsSource = rows,
            };
            VirtualizingPanel.SetIsVirtualizing(grid, true);
            VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(grid, ScrollUnit.Item);

            grid.Columns.Add(new DataGridTemplateColumn
            {
                Width = 22,
                CellTemplate = host.TryFindResource("InstalledCellTemplate") as DataTemplate,
                CellStyle = host.TryFindResource("LibraryInstalledCellStyle") as Style,
            });
            grid.Columns.Add(new DataGridTemplateColumn
            {
                Width = 32,
                CellTemplate = host.TryFindResource("IconCellTemplate") as DataTemplate,
                CellStyle = host.TryFindResource("LibraryIconCellStyle") as Style,
            });
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = "Name",
                Width = 180,
                Binding = new Binding(nameof(LibraryRow.NameText)),
            });

            var scrollBar = new ScrollBar { Orientation = Orientation.Vertical, Width = 12, Height = 120 };
            var iconPath = new Path { Data = IdeviceShared.ThemeIcons.Library, Width = 14, Height = 14 };

            var panel = new Grid { Width = 740, Height = 440 };
            panel.Children.Add(grid);
            panel.Children.Add(scrollBar);
            panel.Children.Add(iconPath);

            var box = new Size(740, 440);
            panel.Measure(box);
            panel.Arrange(new Rect(box));
            panel.UpdateLayout();
        }
        catch
        {
            // 预热失败绝不影响主流程
        }

        sw.Stop();
        var elapsedUs = (long)Math.Round(sw.Elapsed.TotalMicroseconds);
        if (PerfProbeLog.IsEnabled)
        {
            PerfProbeLog.WritePhase("B3-ControlWarmup", $"rows={rowCount} elapsed_us={elapsedUs}");
        }
        return elapsedUs;
    }

    internal static void ResetForTesting() => _warmedUp = false;
}

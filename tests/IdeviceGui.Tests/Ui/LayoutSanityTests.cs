using System.Threading;
using System.Windows;
using System.Windows.Controls;
using IdeviceGui.Services;
using IdeviceGui.Views;
using IdeviceShared;
using Xunit;
using Xunit.Sdk;

namespace IdeviceGui.Tests.Ui;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class LayoutSanityTests
{
    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA layout test thread timed out after 30s.");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void LayoutAssertions_DetectsHeightMismatch_AndOverlap()
    {
        RunOnSta(() =>
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Width = 300, Height = 40 };
            var okA = new Border { Width = 80, Height = 28, VerticalAlignment = VerticalAlignment.Center };
            var badTall = new Border { Width = 24, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            var okB = new Border { Width = 80, Height = 28, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(okA);
            panel.Children.Add(okB);
            panel.Measure(new Size(300, 40));
            panel.Arrange(new Rect(0, 0, 300, 40));
            panel.UpdateLayout();
            LayoutAssertions.AssertSameRowGeometry(panel, [("a", okA), ("b", okB)], toleranceDip: 1.0);

            panel.Children.Remove(okB);
            panel.Children.Add(badTall);
            panel.Measure(new Size(300, 40));
            panel.Arrange(new Rect(0, 0, 300, 40));
            panel.UpdateLayout();

            var heightEx = Assert.Throws<TrueException>(() =>
                LayoutAssertions.AssertSameRowGeometry(panel, [("a", okA), ("tall", badTall)], toleranceDip: 1.0));
            Assert.Contains("height mismatch", heightEx.Message, StringComparison.OrdinalIgnoreCase);

            var canvas = new Canvas { Width = 200, Height = 40 };
            var left = new Border { Width = 80, Height = 28 };
            var right = new Border { Width = 80, Height = 28 };
            Canvas.SetLeft(left, 0);
            Canvas.SetLeft(right, 60);
            canvas.Children.Add(left);
            canvas.Children.Add(right);
            canvas.Measure(new Size(200, 40));
            canvas.Arrange(new Rect(0, 0, 200, 40));
            canvas.UpdateLayout();

            var overlapEx = Assert.Throws<TrueException>(() =>
                LayoutAssertions.AssertSameRowGeometry(canvas, [("left", left), ("right", right)], toleranceDip: 1.0));
            Assert.Contains("overlaps", overlapEx.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void AdvancedFilterEditorHost_RowControls_PassGeometryAssertionsInFluentTheme()
    {
        RunOnSta(() =>
        {
            var themeUri = new Uri("pack://application:,,,/IdeviceShared.Wpf;component/Themes/Theme.Fluent.xaml", UriKind.Absolute);

            var root = new StackPanel();
            root.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = themeUri });

            var columns = new[]
            {
                new FilterColumnDescriptor { Key = "name", Label = "Name", EditorKind = FilterEditorKind.Text },
                new FilterColumnDescriptor { Key = "size", Label = "Size", EditorKind = FilterEditorKind.RangeMb },
                new FilterColumnDescriptor
                {
                    Key = "kind",
                    Label = "Kind",
                    EditorKind = FilterEditorKind.Combo,
                    Options = [new("a", "Alpha"), new("b", "Beta")],
                },
            };
            var strings = new AdvancedFilterDialogStrings
            {
                GroupHeaderFormat = "G{0}",
                GroupJoinLabel = "Join",
                JoinAnd = "AND",
                JoinOr = "OR",
                AddCondition = "+",
                RemoveGroup = "-",
                TextModeExact = "Exact",
                TextModeContains = "Contains",
                ModeRange = "Range",
            };

            var host = new AdvancedFilterEditorHost(root, columns, strings, "Theme_SurfaceSubtleBrush");
            host.Load(
            [
                new FilterGroupDraft
                {
                    Conditions =
                    [
                        new() { ColumnKey = "name", Text = "demo" },
                        new() { ColumnKey = "size", Min = "1", Max = "50" },
                        new() { ColumnKey = "kind", ComboValue = "a" },
                    ],
                },
            ]);

            root.Measure(new Size(820, 400));
            root.Arrange(new Rect(0, 0, 820, 400));
            root.UpdateLayout();

            foreach (var row in host.Groups[0].Rows)
            {
                var rowPanel = Assert.IsType<StackPanel>(row.Root.Child);
                var editorHost = Assert.IsType<Border>(rowPanel.Children[2]);
                var innerEditor = LayoutAssertions.FindFirstDescendant<TextBox>(editorHost)
                    ?? LayoutAssertions.FindFirstDescendant<ComboBox>(editorHost);
                Assert.NotNull(innerEditor);

                const double expectedHeight = 28.0;
                LayoutAssertions.AssertSameRowGeometry(
                    rowPanel,
                    [
                        ("ColumnBox", row.ColumnBox),
                        ("InnerEditor", innerEditor!),
                        ("RemoveButton", row.RemoveButton),
                    ],
                    toleranceDip: 1.0,
                    expectedHeightDip: expectedHeight);

                LayoutAssertions.AssertVerticalCentersAligned(
                    rowPanel,
                    [("ColumnBox", row.ColumnBox), ("EditorHost", editorHost), ("RemoveButton", row.RemoveButton)],
                    toleranceDip: 1.0);
            }
        });
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class MainWindowToolbarLayoutTests
{
    [Fact]
    public void MainWindow_LibraryAndBackupsToolbars_PassSameRowGeometry()
    {
        using var ws = new TestWorkspace("toolbar-layout");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
                try
                {
                    window.Width = 1280;
                    window.Height = 760;
                    window.ShowInTaskbar = false;
                    var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    root.Measure(new Size(1280, 760));
                    root.Arrange(new Rect(0, 0, 1280, 760));
                    root.UpdateLayout();

                    var libFilterGroup = Assert.IsType<Border>(window.FindName("AdvancedFilterGroupBorder"));
                    var libSearchBorder = Assert.IsType<ContentControl>(window.FindName("LibrarySearchBorder"));
                    var libToolbarRow = Assert.IsAssignableFrom<FrameworkElement>(libFilterGroup.Parent);
                    LayoutAssertions.AssertSameRowGeometry(
                        libToolbarRow,
                        [("AdvancedFilterGroupBorder", libFilterGroup), ("LibrarySearchBorder", libSearchBorder)],
                        toleranceDip: 1.5);

                    var backupsBtn = Assert.IsType<Button>(window.FindName("BackupsModeButton"));
                    backupsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    root.Measure(new Size(1280, 760));
                    root.Arrange(new Rect(0, 0, 1280, 760));
                    root.UpdateLayout();

                    var bakFilterGroup = Assert.IsType<Border>(window.FindName("BackupsAdvancedFilterGroupBorder"));
                    var bakSearchBorder = Assert.IsType<ContentControl>(window.FindName("BackupsSearchBorder"));
                    var bakToolbarRow = Assert.IsAssignableFrom<FrameworkElement>(bakFilterGroup.Parent);
                    LayoutAssertions.AssertSameRowGeometry(
                        bakToolbarRow,
                        [("BackupsAdvancedFilterGroupBorder", bakFilterGroup), ("BackupsSearchBorder", bakSearchBorder)],
                        toleranceDip: 1.5);
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA toolbar layout test thread timed out after 30s.");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

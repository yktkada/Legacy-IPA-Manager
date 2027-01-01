using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace IdeviceShared;

/// <summary>
/// 设备页签拖动排序事件参数：<see cref="OldIndex"/> / <see cref="NewIndex"/> 均为移除源项并插入后的最终下标。
/// </summary>
public sealed class DeviceTabReorderedEventArgs(object item, int oldIndex, int newIndex) : EventArgs
{
    public object Item { get; } = item;
    public int OldIndex { get; } = oldIndex;
    public int NewIndex { get; } = newIndex;
}

/// <summary>
/// 共享设备切换条：左侧刷新图标按钮 + 无内容区 <see cref="TabControl"/> + 空态文案。
/// 默认按 <see cref="IDeviceTabItem"/> 绑定 <c>TabHeader</c> / <c>Display</c> / <c>IsOnline</c>；
/// 可通过 <see cref="ItemTemplate"/> 覆盖自定义页签内容（如主程序任务状态指示条）。
/// 支持组内（在线/离线不可跨组）左键拖动排序与右键设备页签菜单（<see cref="TabContextMenuFactory"/>）。
/// </summary>
public partial class DeviceTabStrip : UserControl
{
    private const double DropGapTolerance = 8;

    private Point _dragStartPoint;
    private TabItem? _dragSourceTab;
    private object? _dragSourceItem;
    private bool _isDragging;
    private TabItem? _dropTargetTab;
    private bool _dropAfter;

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(DeviceTabStrip),
            new PropertyMetadata(null));

    public static readonly DependencyProperty SelectedItemProperty =
        DependencyProperty.Register(nameof(SelectedItem), typeof(object), typeof(DeviceTabStrip),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty RefreshCommandProperty =
        DependencyProperty.Register(nameof(RefreshCommand), typeof(ICommand), typeof(DeviceTabStrip),
            new PropertyMetadata(null));

    public static readonly DependencyProperty RefreshToolTipProperty =
        DependencyProperty.Register(nameof(RefreshToolTip), typeof(string), typeof(DeviceTabStrip),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty RefreshAutomationNameProperty =
        DependencyProperty.Register(nameof(RefreshAutomationName), typeof(string), typeof(DeviceTabStrip),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty EmptyTextProperty =
        DependencyProperty.Register(nameof(EmptyText), typeof(string), typeof(DeviceTabStrip),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty OfflineToolTipProperty =
        DependencyProperty.Register(nameof(OfflineToolTip), typeof(string), typeof(DeviceTabStrip),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TabAutomationIdProperty =
        DependencyProperty.Register(nameof(TabAutomationId), typeof(string), typeof(DeviceTabStrip),
            new PropertyMetadata("DeviceTabs"));

    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(DeviceTabStrip),
            new PropertyMetadata(null, OnItemTemplateChanged));

    public static readonly DependencyProperty EffectiveItemTemplateProperty =
        DependencyProperty.Register(nameof(EffectiveItemTemplate), typeof(DataTemplate), typeof(DeviceTabStrip),
            new PropertyMetadata(null));

    public DeviceTabStrip()
    {
        InitializeComponent();
        EffectiveItemTemplate = ItemTemplate ?? (DataTemplate)Resources["DefaultTabItemTemplate"];
    }

    public event MouseButtonEventHandler? TabPreviewMouseLeftButtonDown;

    /// <summary>拖动排序完成事件（宿主订阅后由宿主统一保存顺序并重排集合；未订阅时本控件尝试原地 Move）。</summary>
    public event EventHandler<DeviceTabReorderedEventArgs>? TabReordered;

    /// <summary>右键设备页签菜单工厂：入参为该页签 <c>DataContext</c> 对应的设备对象，返回 null 表示不弹菜单。</summary>
    public Func<object, ContextMenu?>? TabContextMenuFactory { get; set; }

    public Button RefreshButton => InnerRefreshButton;
    public TabControl TabControl => InnerTabControl;

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public ICommand? RefreshCommand
    {
        get => (ICommand?)GetValue(RefreshCommandProperty);
        set => SetValue(RefreshCommandProperty, value);
    }

    public string RefreshToolTip
    {
        get => (string)GetValue(RefreshToolTipProperty);
        set => SetValue(RefreshToolTipProperty, value);
    }

    public string RefreshAutomationName
    {
        get => (string)GetValue(RefreshAutomationNameProperty);
        set => SetValue(RefreshAutomationNameProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string OfflineToolTip
    {
        get => (string)GetValue(OfflineToolTipProperty);
        set => SetValue(OfflineToolTipProperty, value);
    }

    public string TabAutomationId
    {
        get => (string)GetValue(TabAutomationIdProperty);
        set => SetValue(TabAutomationIdProperty, value);
    }

    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public DataTemplate? EffectiveItemTemplate
    {
        get => (DataTemplate?)GetValue(EffectiveItemTemplateProperty);
        private set => SetValue(EffectiveItemTemplateProperty, value);
    }

    private static void OnItemTemplateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DeviceTabStrip strip)
            strip.EffectiveItemTemplate = (e.NewValue as DataTemplate) ?? (DataTemplate)strip.Resources["DefaultTabItemTemplate"];
    }

    private void OnInnerTabPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ResetDragState();
        var tabItem = FindTabItem(e.OriginalSource as DependencyObject);
        if (tabItem?.DataContext is { } item)
        {
            _dragStartPoint = e.GetPosition(InnerTabControl);
            _dragSourceTab = tabItem;
            _dragSourceItem = item;
        }

        TabPreviewMouseLeftButtonDown?.Invoke(this, e);
        if (e.Handled)
            ResetDragState();
    }

    private void OnInnerTabPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_isDragging) CancelDrag();
            return;
        }

        if (_dragSourceTab is null || _dragSourceItem is null) return;

        var position = e.GetPosition(InnerTabControl);
        if (!_isDragging)
        {
            if (Math.Abs(position.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!_dragSourceTab.IsVisible)
            {
                ResetDragState();
                return;
            }

            if (!InnerTabControl.CaptureMouse())
            {
                ResetDragState();
                return;
            }
            _isDragging = true;
        }

        UpdateDropTarget(position);
        e.Handled = true;
    }

    private void OnInnerTabPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;

        var sourceTab = _dragSourceTab;
        var sourceItem = _dragSourceItem;
        var targetTab = _dropTargetTab;
        var dropAfter = _dropAfter;

        _isDragging = false;
        ClearDropIndicator();
        if (ReferenceEquals(Mouse.Captured, InnerTabControl))
            InnerTabControl.ReleaseMouseCapture();
        ResetDragState();
        // 拖动结束后吞掉这次抬起，避免被当作单击切换页签
        e.Handled = true;

        if (sourceTab is null || sourceItem is null || targetTab is null) return;
        var targetItem = targetTab.DataContext;
        if (targetItem is null) return;

        var list = ItemsSource as IList;
        var oldIndex = list is not null
            ? list.IndexOf(sourceItem)
            : InnerTabControl.ItemContainerGenerator.IndexFromContainer(sourceTab);
        var targetIndex = list is not null
            ? list.IndexOf(targetItem)
            : InnerTabControl.ItemContainerGenerator.IndexFromContainer(targetTab);
        if (oldIndex < 0 || targetIndex < 0 || oldIndex == targetIndex) return;

        var newIndex = dropAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex) newIndex--;
        if (newIndex < 0 || newIndex == oldIndex) return;

        var handler = TabReordered;
        if (handler is not null)
        {
            handler.Invoke(this, new DeviceTabReorderedEventArgs(sourceItem, oldIndex, newIndex));
        }
        else if (ItemsSource is not null && list is not null)
        {
            TryMoveItemInPlace(ItemsSource, list, oldIndex, newIndex);
        }
    }

    private void OnInnerTabLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ResetDragState();
    }

    private void OnInnerTabPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var factory = TabContextMenuFactory;
        if (factory is null) return;

        CancelDrag();
        var tabItem = FindTabItem(e.OriginalSource as DependencyObject);
        if (tabItem?.DataContext is not { } item) return;

        var menu = factory(item);
        if (menu is null) return;

        menu.DataContext ??= item;
        menu.PlacementTarget = tabItem;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void UpdateDropTarget(Point position)
    {
        TabItem? hit = null;
        Rect hitBounds = Rect.Empty;
        var count = InnerTabControl.Items.Count;
        for (var pass = 0; pass < 2 && hit is null; pass++)
        {
            for (var i = 0; i < count; i++)
            {
                if (InnerTabControl.ItemContainerGenerator.ContainerFromIndex(i) is not TabItem tab || !tab.IsVisible)
                    continue;
                if (!TryGetBoundsInTabControl(tab, out var bounds))
                    continue;

                var inside = pass == 0
                    ? position.X >= bounds.Left && position.X <= bounds.Right && position.Y >= bounds.Top && position.Y <= bounds.Bottom
                    : position.X >= bounds.Left - DropGapTolerance && position.X <= bounds.Right + DropGapTolerance
                      && position.Y >= bounds.Top - DropGapTolerance && position.Y <= bounds.Bottom + DropGapTolerance;
                if (!inside) continue;

                hit = tab;
                hitBounds = bounds;
                break;
            }
        }

        if (hit is null || ReferenceEquals(hit, _dragSourceTab) || !CanDropOn(hit))
        {
            ClearDropIndicator();
            return;
        }

        var dropAfter = position.X >= hitBounds.Left + (hitBounds.Width / 2);
        var edgeX = dropAfter ? hitBounds.Right : hitBounds.Left;
        _dropTargetTab = hit;
        _dropAfter = dropAfter;
        Canvas.SetLeft(DropIndicator, Math.Max(0, edgeX - (DropIndicator.Width / 2)));
        Canvas.SetTop(DropIndicator, Math.Max(0, hitBounds.Top));
        DropIndicator.Height = Math.Max(8, hitBounds.Height);
        DropIndicatorLayer.Visibility = Visibility.Visible;
    }

    private bool CanDropOn(TabItem target)
    {
        // 在线 / 离线分组之间禁止混排：仅当双方都实现 IDeviceTabItem 且在线态一致时允许放置
        if (_dragSourceItem is IDeviceTabItem source && target.DataContext is IDeviceTabItem dest)
            return source.IsOnline == dest.IsOnline;
        return true;
    }

    private bool TryGetBoundsInTabControl(TabItem tab, out Rect bounds)
    {
        bounds = Rect.Empty;
        try
        {
            bounds = tab.TransformToAncestor(InnerTabControl)
                .TransformBounds(new Rect(0, 0, tab.ActualWidth, tab.ActualHeight));
            return bounds.Width > 0 && bounds.Height > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private TabItem? FindTabItem(DependencyObject? source)
    {
        if (source is not Visual and not Visual3D) return null;
        var tab = WpfTreeHelper.FindVisualParent<TabItem>(source);
        return tab is not null && ReferenceEquals(WpfTreeHelper.FindVisualAncestor<TabControl>(tab), InnerTabControl)
            ? tab
            : null;
    }

    private void ClearDropIndicator()
    {
        _dropTargetTab = null;
        _dropAfter = false;
        DropIndicatorLayer.Visibility = Visibility.Collapsed;
    }

    private void CancelDrag()
    {
        _isDragging = false;
        if (ReferenceEquals(Mouse.Captured, InnerTabControl))
            InnerTabControl.ReleaseMouseCapture();
        ResetDragState();
    }

    private void ResetDragState()
    {
        _isDragging = false;
        _dragSourceTab = null;
        _dragSourceItem = null;
        ClearDropIndicator();
    }

    private static bool TryMoveItemInPlace(object itemsSource, IList list, int oldIndex, int newIndex)
    {
        if (list.IsReadOnly || list.IsFixedSize) return false;
        if (oldIndex < 0 || oldIndex >= list.Count || newIndex < 0 || newIndex >= list.Count) return false;

        // 优先调用 ObservableCollection<T>.Move（保持容器复用、只发一条 Move 通知）
        var moveMethod = itemsSource.GetType().GetMethod(
            "Move",
            BindingFlags.Public | BindingFlags.Instance,
            null,
            new[] { typeof(int), typeof(int) },
            null);
        if (moveMethod is not null && moveMethod.ReturnType == typeof(void))
        {
            try
            {
                moveMethod.Invoke(itemsSource, new object[] { oldIndex, newIndex });
                return true;
            }
            catch (Exception ex) when (ex is TargetInvocationException
                                           or MethodAccessException
                                           or InvalidOperationException
                                           or NotSupportedException)
            {
                return false;
            }
        }

        object? moving = null;
        var removed = false;
        try
        {
            moving = list[oldIndex];
            list.RemoveAt(oldIndex);
            removed = true;
            list.Insert(newIndex, moving);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            if (removed)
            {
                try { list.Insert(oldIndex, moving); } catch { }
            }
            return false;
        }
    }
}

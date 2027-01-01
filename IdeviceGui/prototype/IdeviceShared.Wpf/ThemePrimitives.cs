using System.Collections.Specialized;
using System.Globalization;
using System.IO.Packaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace IdeviceShared
{
    /// <summary>
    /// Frozen Material/Fluent vector geometry singletons (compiled cleanly into both apps).
    /// Rendered in Fluent templates.
    /// </summary>
    public static class ThemeIcons
    {
        private static Geometry G(string data)
        {
            var g = Geometry.Parse(data);
            g.Freeze();
            return g;
        }

        private static Geometry? _addFolder;
        public static Geometry AddFolder => _addFolder ??= G("M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4M15,9H17V12H20V14H17V17H15V14H12V12H15V9Z");
        private static Geometry? _indexBrowse;
        public static Geometry IndexBrowse => _indexBrowse ??= G("M12,3C7.58,3 4,4.79 4,7C4,9.21 7.58,11 12,11C16.42,11 20,9.21 20,7C20,4.79 16.42,3 12,3M4,9V12C4,14.21 7.58,16 12,16C16.42,16 20,14.21 20,12V9C20,11.21 16.42,13 12,13C7.58,13 4,11.21 4,9M4,14V17C4,19.21 7.58,21 12,21C16.42,21 20,19.21 20,17V14C20,16.21 16.42,18 12,18C7.58,18 4,16.21 4,14Z");
        private static Geometry? _installTo;
        public static Geometry InstallTo => _installTo ??= G("M5,20H19V18H5M19,9H15V3H9V9H5L12,16L19,9Z");
        private static Geometry? _logs;
        public static Geometry Logs => _logs ??= G("M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M18,20H6V4H13V9H18V20M8,12H16V14H8V12M8,16H14V18H8V16Z");
        private static Geometry? _settings;
        public static Geometry Settings => _settings ??= G("M12,15.5A3.5,3.5 0 0,1 8.5,12A3.5,3.5 0 0,1 12,8.5A3.5,3.5 0 0,1 15.5,12A3.5,3.5 0 0,1 12,15.5M19.43,12.97C19.47,12.65 19.5,12.33 19.5,12C19.5,11.67 19.47,11.34 19.43,11L21.54,9.37C21.73,9.22 21.78,8.95 21.66,8.73L19.66,5.27C19.54,5.05 19.27,4.96 19.05,5.05L16.56,6.05C16.04,5.66 15.5,5.32 14.87,5.07L14.5,2.42C14.46,2.18 14.25,2 14,2H10C9.75,2 9.54,2.18 9.5,2.42L9.13,5.07C8.5,5.32 7.96,5.66 7.44,6.05L4.95,5.05C4.73,4.96 4.46,5.05 4.34,5.27L2.34,8.73C2.21,8.95 2.27,9.22 2.46,9.37L4.57,11C4.53,11.34 4.5,11.67 4.5,12C4.5,12.33 4.53,12.65 4.57,12.97L2.46,14.63C2.27,14.78 2.21,15.05 2.34,15.27L4.34,18.73C4.46,18.95 4.73,19.03 4.95,18.95L7.44,17.94C7.96,18.34 8.5,18.68 9.13,18.93L9.5,21.58C9.54,21.82 9.75,22 10,22H14C14.25,22 14.46,21.82 14.5,21.58L14.87,18.93C15.5,18.67 16.04,18.34 16.56,17.94L19.05,18.95C19.27,19.03 19.54,18.95 19.66,18.73L21.66,15.27C21.78,15.05 21.73,14.78 21.54,14.63L19.43,12.97Z");
        private static Geometry? _refresh;
        public static Geometry Refresh => _refresh ??= G("M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z");
        private static Geometry? _library;
        public static Geometry Library => _library ??= G("M4,6H2V20A2,2 0 0,0 4,22H18V20H4V6M20,2H8A2,2 0 0,0 6,4V16A2,2 0 0,0 8,18H20A2,2 0 0,0 22,16V4A2,2 0 0,0 20,2M20,16H8V4H20V16Z");
        private static Geometry? _deviceApps;
        public static Geometry DeviceApps => _deviceApps ??= G("M17,19H7V5H17M17,1H7C5.89,1 5,1.89 5,3V21A2,2 0 0,0 7,23H17A2,2 0 0,0 19,21V3C19,1.89 18.1,1 17,1Z");
        private static Geometry? _multiSelect;
        public static Geometry MultiSelect => _multiSelect ??= G("M0.41,13.41L6,19L7.41,17.58L1.83,12L0.41,13.41M22.24,5.58L11.66,16.17L7.5,12L6.07,13.41L11.66,19L23.66,7L22.24,5.58M18,7L16.59,5.58L10.24,11.93L11.66,13.34L18,7Z");
        private static Geometry? _group;
        public static Geometry Group => _group ??= G("M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4Z");
        private static Geometry? _scanIncremental;
        public static Geometry ScanIncremental => _scanIncremental ??= G("M13,2.05V5.08C16.39,5.57 19,8.47 19,12C19,12.9 18.82,13.75 18.5,14.54L21.12,16.07C21.68,14.83 22,13.45 22,12C22,6.82 18.05,2.55 13,2.05M12,19A7,7 0 0,1 5,12C5,8.47 7.61,5.57 11,5.08V2.05C5.95,2.55 2,6.82 2,12A10,10 0 0,0 12,22C15.3,22 18.23,20.39 20.05,17.91L17.45,16.41C16.17,17.99 14.21,19 12,19Z");
        private static Geometry? _scanFull;
        public static Geometry ScanFull => _scanFull ??= G("M12,4V1L8,5L12,9V6A6,6 0 0,1 18,12A6,6 0 0,1 12,18A6,6 0 0,1 6,12H4A8,8 0 0,0 12,20A8,8 0 0,0 20,12A8,8 0 0,0 12,4Z");
        private static Geometry? _filter;
        public static Geometry Filter => _filter ??= G("M14,12V19.88C14.04,20.18 13.94,20.5 13.71,20.71C13.32,21.1 12.69,21.1 12.3,20.71L10.29,18.7C10.06,18.47 9.96,18.16 10,17.87V12H9.97L4.21,4.62C3.87,4.19 3.95,3.56 4.38,3.22C4.57,3.08 4.78,3 5,3V3H19V3C19.22,3 19.43,3.08 19.62,3.22C20.05,3.56 20.13,4.19 19.79,4.62L14.03,12H14Z");
        private static Geometry? _pause;
        public static Geometry Pause => _pause ??= G("M14,19H18V5H14M6,19H10V5H6V19Z");
        private static Geometry? _cancel;
        public static Geometry Cancel => _cancel ??= G("M19,6.41L17.59,5L12,10.59L6.41,5L5,6.41L10.59,12L5,17.59L6.41,19L12,13.41L17.59,19L19,17.59L13.41,12L19,6.41Z");
        private static Geometry? _clear;
        public static Geometry Clear => _clear ??= G("M19,4H15.5L14.5,3H9.5L8.5,4H5V6H19M6,19A2,2 0 0,0 8,21H16A2,2 0 0,0 18,19V7H6V19Z");
        private static Geometry? _export;
        public static Geometry Export => _export ??= G("M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M12,19L8,15H10.5V12H13.5V15H16L12,19M13,9V3.5L18.5,9H13Z");
        private static Geometry? _detail;
        public static Geometry Detail => _detail ??= G("M3,4H21V6H3V4M3,9H17V11H3V9M3,14H21V16H3V14M3,19H17V21H3V19Z");
        private static Geometry? _selectAll;
        public static Geometry SelectAll => _selectAll ??= G("M9,9H15V15H9M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M19,19H5V5H19V19Z");
        private static Geometry? _clearSelection;
        public static Geometry ClearSelection => _clearSelection ??= G("M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M19,19H5V5H19V19Z");
        private static Geometry? _copy;
        public static Geometry Copy => _copy ??= G("M19,21H8V7H19M19,5H8A2,2 0 0,0 6,7V21A2,2 0 0,0 8,23H19A2,2 0 0,0 21,21V7A2,2 0 0,0 19,5M16,1H4A2,2 0 0,0 2,3V17H4V3H16V1Z");
        private static Geometry? _openLink;
        public static Geometry OpenLink => _openLink ??= G("M14,3V5H17.59L7.76,14.83L9.17,16.24L19,6.41V10H21V3M19,19H5V5H12V3H5C3.89,3 3,3.9 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V12H19V19Z");
        private static Geometry? _reset;
        public static Geometry Reset => _reset ??= G("M13.5,8H12V13L16.28,15.54L17,14.33L13.5,12.25V8M13,3A9,9 0 0,0 4,12H1L4.96,16.03L9,12H6A7,7 0 0,1 13,5A7,7 0 0,1 20,12A7,7 0 0,1 13,19C11.07,19 9.32,18.21 8.06,16.94L6.64,18.36C8.27,20 10.5,21 13,21A9,9 0 0,0 22,12A9,9 0 0,0 13,3Z");
        private static Geometry? _appearance;
        public static Geometry Appearance => _appearance ??= G("M17.5,12A1.5,1.5 0 0,1 16,10.5A1.5,1.5 0 0,1 17.5,9A1.5,1.5 0 0,1 19,10.5A1.5,1.5 0 0,1 17.5,12M14.5,8A1.5,1.5 0 0,1 13,6.5A1.5,1.5 0 0,1 14.5,5A1.5,1.5 0 0,1 16,6.5A1.5,1.5 0 0,1 14.5,8M9.5,8A1.5,1.5 0 0,1 8,6.5A1.5,1.5 0 0,1 9.5,5A1.5,1.5 0 0,1 11,6.5A1.5,1.5 0 0,1 9.5,8M6.5,12A1.5,1.5 0 0,1 5,10.5A1.5,1.5 0 0,1 6.5,9A1.5,1.5 0 0,1 8,10.5A1.5,1.5 0 0,1 6.5,12M12,3A9,9 0 0,0 3,12A9,9 0 0,0 12,21A1.5,1.5 0 0,0 13.5,19.5C13.5,19.11 13.35,18.76 13.11,18.5C12.88,18.23 12.73,17.88 12.73,17.5A1.5,1.5 0 0,1 14.23,16H16A5,5 0 0,0 21,11C21,6.58 16.97,3 12,3Z");
        private static Geometry? _icons;
        public static Geometry Icons => _icons ??= G("M8.5,13.5L11,16.5L14.5,12L19,18H5M21,19V5C21,3.89 20.1,3 19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19Z");
        private static Geometry? _layout;
        public static Geometry Layout => _layout ??= G("M3,3H11V11H3V3M13,3H21V11H13V3M3,13H11V21H3V13M13,13H21V21H13V13Z");
        private static Geometry? _queue;
        public static Geometry Queue => _queue ??= G("M3,13H5V11H3V13M3,17H5V15H3V17M3,9H5V7H3V9M7,13H21V11H7V13M7,17H21V15H7V17M7,7V9H21V7H7Z");
        private static Geometry? _security;
        public static Geometry Security => _security ??= G("M12,1L3,5V11C3,16.55 6.84,21.74 12,23C17.16,21.74 21,16.55 21,11V5L12,1M12,11.99H19C18.47,16.11 15.72,19.78 12,20.93V12H5V6.3L12,3.19V11.99Z");
        private static Geometry? _tickets;
        public static Geometry Tickets => _tickets ??= G("M19.6,8.0 L18.4,4.4 C18.0,3.3 16.9,2.8 15.8,3.2 L3.1,8.0 C2.1,8.4 1.6,9.5 2.0,10.6 L2.4,11.7 V11.5 C2.4,9.6 3.7,8.0 5.5,8.0 Z M20,9.5 H5.5 C4.4,9.5 3.5,10.4 3.5,11.5 V13.5 C4.6,13.8 5.4,14.6 5.4,15.5 C5.4,16.4 4.6,17.2 3.5,17.5 V19.5 C3.5,20.6 4.4,21.5 5.5,21.5 H20 C21.1,21.5 22,20.6 22,19.5 V17.5 C20.9,17.2 20.1,16.4 20.1,15.5 C20.1,14.6 20.9,13.8 22,13.5 V11.5 C22,10.4 21.1,9.5 20,9.5 Z M11.2,19.4 H9.4 V17.5 H11.2 Z M11.2,16.5 H9.4 V14.5 H11.2 Z M11.2,13.5 H9.4 V11.6 H11.2 Z");
        private static Geometry? _about;
        public static Geometry About => _about ??= G("M11,9H13V7H11M12,20C7.59,20 4,16.41 4,12C4,7.59 7.59,4 12,4C16.41,4 20,7.59 20,12C20,16.41 16.41,20 12,20M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,17H13V11H11V17Z");
        private static Geometry? _network;
        public static Geometry Network => _network ??= G("M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,19.93C7.05,19.44 4,16.08 4,12C4,11.38 4.08,10.79 4.21,10.21L9,15V16A2,2 0 0,0 11,18M17.9,17.39C17.64,16.58 16.9,16 16,16H15V13A1,1 0 0,0 14,12H8V10H10A1,1 0 0,0 11,9V7H13A2,2 0 0,0 15,5V4.59C17.93,5.78 20,8.65 20,12C20,14.08 19.2,15.97 17.9,17.39Z");
        private static Geometry? _lanService;
        public static Geometry LanService => _lanService ??= G("M7,3H17V9H13V12H19V15H22V21H14V15H17V14H7V15H10V21H2V15H5V12H11V9H7V3ZM9,5V7H15V5H9ZM4,17V19H8V17H4ZM16,17V19H20V17H16Z");
        private static Geometry? _panelRight;
        public static Geometry PanelRight => _panelRight ??= G("M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M14,19H5V5H14V19M19,19H16V5H19V19Z");
        private static Geometry? _browseDots;
        public static Geometry BrowseDots => _browseDots ??= G("M19,20H4C2.89,20 2,19.1 2,18V6C2,4.89 2.89,4 4,4H10L12,6H19A2,2 0 0,1 21,8H21L4,8V18L6.14,10H23.21L20.93,18.5C20.7,19.37 19.92,20 19,20Z");
    }

    /// <summary>
    /// Attached interaction and geometry helpers for Fluent theme polish (optional 0.97x press spring,
    /// vector icons via ContentTemplate/HeaderTemplate without mutating string Content/Header, and rounded clipping).
    /// </summary>
    public static class ThemeEffects
    {
        private const double PressedScale = 0.97;
        private static readonly TimeSpan PressDuration = TimeSpan.FromMilliseconds(75);
        private static readonly TimeSpan ReleaseDuration = TimeSpan.FromMilliseconds(165);

        private static readonly CubicEase PressEase = CreatePressEase();
        private static readonly BackEase ReleaseEase = CreateReleaseEase();

        public static readonly DependencyProperty ClickSpringProperty =
            DependencyProperty.RegisterAttached(
                "ClickSpring",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnClickSpringChanged));

        public static readonly DependencyProperty IconDataProperty =
            DependencyProperty.RegisterAttached(
                "IconData",
                typeof(Geometry),
                typeof(ThemeEffects),
                new PropertyMetadata(null));

        public static readonly PropertyPath IconDataPath = new("(0)", IconDataProperty);

        public static readonly DependencyProperty IconSizeProperty =
            DependencyProperty.RegisterAttached(
                "IconSize",
                typeof(double),
                typeof(ThemeEffects),
                new PropertyMetadata(13.0));

        public static readonly PropertyPath IconSizePath = new("(0)", IconSizeProperty);

        public static double GetIconSize(DependencyObject obj) => (double)obj.GetValue(IconSizeProperty);
        public static void SetIconSize(DependencyObject obj, double value) => obj.SetValue(IconSizeProperty, value);

        public static readonly DependencyProperty QueueProgressRatioProperty =
            DependencyProperty.RegisterAttached(
                "QueueProgressRatio",
                typeof(double),
                typeof(ThemeEffects),
                new PropertyMetadata(0d, OnQueueProgressRatioChanged));

        public static double GetQueueProgressRatio(DependencyObject obj) => (double)obj.GetValue(QueueProgressRatioProperty);
        public static void SetQueueProgressRatio(DependencyObject obj, double value) => obj.SetValue(QueueProgressRatioProperty, value);

        private static void OnQueueProgressRatioChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not UIElement element) return;
            var ratio = e.NewValue is double raw && !double.IsNaN(raw) && !double.IsInfinity(raw)
                ? Math.Clamp(raw, 0d, 1d)
                : 0d;
            if (element.RenderTransform is ScaleTransform scale && !scale.IsFrozen)
                scale.ScaleX = ratio;
            else
                element.RenderTransform = new ScaleTransform(ratio, 1d);
        }

        public static readonly DependencyProperty SmartWheelScrollingProperty =
            DependencyProperty.RegisterAttached(
                "SmartWheelScrolling",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnSmartWheelScrollingChanged));

        public static bool GetSmartWheelScrolling(DependencyObject obj) => (bool)obj.GetValue(SmartWheelScrollingProperty);
        public static void SetSmartWheelScrolling(DependencyObject obj, bool value) => obj.SetValue(SmartWheelScrollingProperty, value);

        private static readonly DependencyProperty SmartWheelHookedProperty =
            DependencyProperty.RegisterAttached(
                "SmartWheelHooked",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false));

        public static readonly DependencyProperty RoundedClipProperty =
            DependencyProperty.RegisterAttached(
                "RoundedClip",
                typeof(double),
                typeof(ThemeEffects),
                new PropertyMetadata(0.0, OnRoundedClipChanged));

        public static readonly DependencyProperty FastSubmenuHoverProperty =
            DependencyProperty.RegisterAttached(
                "FastSubmenuHover",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnFastSubmenuHoverChanged));

        public static readonly DependencyProperty ContextMenuShadowPaddingProperty =
            DependencyProperty.RegisterAttached(
                "ContextMenuShadowPadding",
                typeof(Thickness),
                typeof(ThemeEffects),
                new PropertyMetadata(default(Thickness), OnContextMenuShadowPaddingChanged));

        public static Thickness GetContextMenuShadowPadding(DependencyObject obj) => (Thickness)obj.GetValue(ContextMenuShadowPaddingProperty);
        public static void SetContextMenuShadowPadding(DependencyObject obj, Thickness value) => obj.SetValue(ContextMenuShadowPaddingProperty, value);

        public static readonly DependencyProperty SubmenuShadowPaddingProperty =
            DependencyProperty.RegisterAttached(
                "SubmenuShadowPadding",
                typeof(Thickness),
                typeof(ThemeEffects),
                new PropertyMetadata(default(Thickness), OnSubmenuShadowPaddingChanged));

        public static Thickness GetSubmenuShadowPadding(DependencyObject obj) => (Thickness)obj.GetValue(SubmenuShadowPaddingProperty);
        public static void SetSubmenuShadowPadding(DependencyObject obj, Thickness value) => obj.SetValue(SubmenuShadowPaddingProperty, value);

        public static readonly DependencyProperty PopupPassThroughProperty =
            DependencyProperty.RegisterAttached(
                "PopupPassThrough",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnPopupPassThroughChanged));

        public static readonly DependencyProperty LockFixedColumnResizingProperty =
            DependencyProperty.RegisterAttached(
                "LockFixedColumnResizing",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnLockFixedColumnResizingChanged));

        private static readonly TimeSpan SubmenuHoverDelay = TimeSpan.FromMilliseconds(40);

        private static readonly DependencyProperty SubmenuHoverHookedProperty =
            DependencyProperty.RegisterAttached(
                "SubmenuHoverHooked",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false));

        private static readonly DependencyProperty SubmenuHoverTimerProperty =
            DependencyProperty.RegisterAttached(
                "SubmenuHoverTimer",
                typeof(System.Windows.Threading.DispatcherTimer),
                typeof(ThemeEffects),
                new PropertyMetadata(null));

        private static readonly DependencyProperty IsHookedProperty =
            DependencyProperty.RegisterAttached(
                "IsHooked",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false));

        private static readonly DependencyProperty IsClipHookedProperty =
            DependencyProperty.RegisterAttached(
                "IsClipHooked",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false));

        private static readonly DependencyProperty ManagedScaleProperty =
            DependencyProperty.RegisterAttached(
                "ManagedScale",
                typeof(ScaleTransform),
                typeof(ThemeEffects),
                new PropertyMetadata(null));

        private static readonly DependencyProperty IsPressedSpringProperty =
            DependencyProperty.RegisterAttached(
                "IsPressedSpring",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false));

        public static bool GetClickSpring(DependencyObject obj) => (bool)obj.GetValue(ClickSpringProperty);
        public static void SetClickSpring(DependencyObject obj, bool value) => obj.SetValue(ClickSpringProperty, value);

        public static Geometry? GetIconData(DependencyObject obj) => obj.GetValue(IconDataProperty) as Geometry;
        public static void SetIconData(DependencyObject obj, Geometry? value) => obj.SetValue(IconDataProperty, value);

        public static double GetRoundedClip(DependencyObject obj) => (double)obj.GetValue(RoundedClipProperty);
        public static void SetRoundedClip(DependencyObject obj, double value) => obj.SetValue(RoundedClipProperty, value);

        public static bool GetFastSubmenuHover(DependencyObject obj) => (bool)obj.GetValue(FastSubmenuHoverProperty);
        public static void SetFastSubmenuHover(DependencyObject obj, bool value) => obj.SetValue(FastSubmenuHoverProperty, value);

        public static bool GetPopupPassThrough(DependencyObject obj) => (bool)obj.GetValue(PopupPassThroughProperty);
        public static void SetPopupPassThrough(DependencyObject obj, bool value) => obj.SetValue(PopupPassThroughProperty, value);

        public static bool GetLockFixedColumnResizing(DependencyObject obj) => (bool)obj.GetValue(LockFixedColumnResizingProperty);
        public static void SetLockFixedColumnResizing(DependencyObject obj, bool value) => obj.SetValue(LockFixedColumnResizingProperty, value);

        public static bool IsGlobalClickSpringEnabled { get; set; }

        private static CubicEase CreatePressEase()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private static BackEase CreateReleaseEase()
        {
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
            ease.Freeze();
            return ease;
        }

        private static void OnRoundedClipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement element) return;
            var radius = (double)e.NewValue;
            if (radius > 0 && !(bool)element.GetValue(IsClipHookedProperty))
            {
                element.SetValue(IsClipHookedProperty, true);
                element.SizeChanged += OnClipElementSizeChanged;
            }
            UpdateRoundedClip(element, radius);
        }

        private static void OnClipElementSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement element)
                UpdateRoundedClip(element, GetRoundedClip(element));
        }

        private static void UpdateRoundedClip(FrameworkElement element, double radius)
        {
            if (radius <= 0 || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                if (radius <= 0) element.Clip = null;
                return;
            }

            var geo = new RectangleGeometry(new Rect(0, 0, element.ActualWidth, element.ActualHeight), radius, radius);
            geo.Freeze();
            element.Clip = geo;
        }

        private static void OnClickSpringChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not UIElement element) return;

            var enabled = e.NewValue is true;
            if (enabled && !(bool)element.GetValue(IsHookedProperty))
            {
                element.SetValue(IsHookedProperty, true);
                element.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new System.Windows.Input.MouseButtonEventHandler(OnMouseDown), handledEventsToo: true);
                element.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new System.Windows.Input.MouseButtonEventHandler(OnMouseUp), handledEventsToo: true);
                element.MouseLeave += OnMouseLeave;
                element.LostMouseCapture += OnLostCapture;
                element.IsEnabledChanged += OnIsEnabledChanged;
            }
            else if (!enabled)
            {
                ReleaseScale(element, immediate: true);
            }
        }

        private static void OnMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not UIElement element) return;
            if (!IsGlobalClickSpringEnabled || !GetClickSpring(element) || !element.IsEnabled)
                return;

            var scale = EnsureScaleTransform(element);
            element.SetValue(IsPressedSpringProperty, true);
            AnimateScale(scale, PressedScale, PressDuration, PressEase);
        }

        private static void OnMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is UIElement element)
                ReleaseScale(element, immediate: false);
        }

        private static void OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is UIElement element)
                ReleaseScale(element, immediate: false);
        }

        private static void OnLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is UIElement element)
                ReleaseScale(element, immediate: false);
        }

        private static void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is UIElement element && !element.IsEnabled)
                ReleaseScale(element, immediate: true);
        }

        private static void ReleaseScale(UIElement element, bool immediate)
        {
            if (!(bool)element.GetValue(IsPressedSpringProperty)) return;
            element.SetValue(IsPressedSpringProperty, false);

            if (element.GetValue(ManagedScaleProperty) is not ScaleTransform scale)
                return;

            if (immediate)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                return;
            }

            AnimateScale(scale, 1.0, ReleaseDuration, ReleaseEase);
        }

        private static UIElement ResolveSpringTarget(UIElement element)
        {
            if (element is System.Windows.Controls.Control ctrl &&
                ctrl.Template is not null &&
                ctrl.Template.FindName("RootBorder", ctrl) is UIElement rootBorder)
            {
                return rootBorder;
            }
            return element;
        }

        private static ScaleTransform EnsureScaleTransform(UIElement element)
        {
            if (element.GetValue(ManagedScaleProperty) is ScaleTransform cached)
                return cached;

            var target = ResolveSpringTarget(element);
            target.RenderTransformOrigin = new Point(0.5, 0.5);
            ScaleTransform scale;
            if (target.RenderTransform is ScaleTransform existingScale && !existingScale.IsFrozen)
            {
                scale = existingScale;
            }
            else if (target.RenderTransform is null || target.RenderTransform == Transform.Identity)
            {
                scale = new ScaleTransform(1.0, 1.0);
                target.RenderTransform = scale;
            }
            else
            {
                scale = new ScaleTransform(1.0, 1.0);
                var group = new TransformGroup();
                group.Children.Add(target.RenderTransform);
                group.Children.Add(scale);
                target.RenderTransform = group;
            }

            element.SetValue(ManagedScaleProperty, scale);
            return scale;
        }

        private static void AnimateScale(ScaleTransform scale, double target, TimeSpan duration, IEasingFunction easing)
        {
            var animX = new DoubleAnimation(target, duration) { EasingFunction = easing };
            var animY = new DoubleAnimation(target, duration) { EasingFunction = easing };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, animX, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, animY, HandoffBehavior.SnapshotAndReplace);
        }

        private static void OnFastSubmenuHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not System.Windows.Controls.MenuItem item) return;
            if (e.NewValue is not true || (bool)item.GetValue(SubmenuHoverHookedProperty)) return;
            item.SetValue(SubmenuHoverHookedProperty, true);
            item.MouseEnter += OnSubmenuHeaderMouseEnter;
            item.MouseLeave += OnSubmenuHeaderMouseLeave;
            item.SubmenuOpened += OnSubmenuHeaderSubmenuOpened;
            item.Unloaded += OnSubmenuHeaderUnloaded;
        }

        private static void OnSubmenuHeaderMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is not System.Windows.Controls.MenuItem item) return;
            if (item.Role != System.Windows.Controls.MenuItemRole.SubmenuHeader || !item.IsEnabled || item.IsSubmenuOpen)
                return;

            var timer = item.GetValue(SubmenuHoverTimerProperty) as System.Windows.Threading.DispatcherTimer;
            if (timer is null)
            {
                timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
                {
                    Interval = SubmenuHoverDelay,
                };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (!item.IsMouseOver || !item.IsEnabled ||
                        item.Role != System.Windows.Controls.MenuItemRole.SubmenuHeader ||
                        item.IsSubmenuOpen)
                        return;

                    if (System.Windows.Controls.ItemsControl.ItemsControlFromItemContainer(item) is { } parent)
                    {
                        foreach (var obj in parent.Items)
                        {
                            if (obj is System.Windows.Controls.MenuItem sibling &&
                                !ReferenceEquals(sibling, item) &&
                                sibling.IsSubmenuOpen)
                            {
                                sibling.IsSubmenuOpen = false;
                            }
                        }
                    }

                    item.IsSubmenuOpen = true;
                };
                item.SetValue(SubmenuHoverTimerProperty, timer);
            }

            timer.Stop();
            timer.Start();
        }

        private static void OnSubmenuHeaderMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
            => StopSubmenuTimer(sender);

        private static void OnSubmenuHeaderSubmenuOpened(object sender, RoutedEventArgs e)
            => StopSubmenuTimer(sender);

        private static void OnSubmenuHeaderUnloaded(object sender, RoutedEventArgs e)
            => StopSubmenuTimer(sender);

        private static void StopSubmenuTimer(object sender)
        {
            if (sender is System.Windows.Controls.MenuItem item &&
                item.GetValue(SubmenuHoverTimerProperty) is System.Windows.Threading.DispatcherTimer timer)
            {
                timer.Stop();
            }
        }

        private static readonly DependencyProperty PopupPassThroughHookedProperty =
            DependencyProperty.RegisterAttached("PopupPassThroughHooked", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        private static readonly DependencyProperty FixedResizeHookedProperty =
            DependencyProperty.RegisterAttached("FixedResizeHooked", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        public static void SyncHoverAfterLayout(FrameworkElement? element)
        {
            if (element is null) return;
            element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Mouse.Synchronize);
        }

        private static void OnPopupPassThroughChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is not true || (bool)d.GetValue(PopupPassThroughHookedProperty)) return;
            d.SetValue(PopupPassThroughHookedProperty, true);

            if (d is ComboBox combo)
            {
                Mouse.AddPreviewMouseDownOutsideCapturedElementHandler(combo, OnComboOutsideMouseDown);
                combo.DropDownClosed += OnComboDropDownClosed;
                combo.DropDownOpened += OnComboDropDownOpened;
            }
            else if (d is Popup popup)
            {
                Mouse.AddPreviewMouseDownOutsideCapturedElementHandler(popup, OnPopupOutsideMouseDown);
            }
        }

        private static readonly DependencyProperty PendingPassThroughHookProperty =
            DependencyProperty.RegisterAttached("PendingPassThroughHook", typeof(PendingPassThroughState), typeof(ThemeEffects), new PropertyMetadata(null));

        private sealed class PendingPassThroughState
        {
            public Window Window { get; init; } = null!;
            public DependencyObject? ExcludedRoot { get; init; }
            public Point DownPoint { get; init; }
            public MouseButtonEventHandler UpHandler { get; set; } = null!;
            public EventHandler DeactivatedHandler { get; set; } = null!;
            public DispatcherTimer ExpiryTimer { get; set; } = null!;
        }

        private static void OnComboDropDownOpened(object? sender, EventArgs e)
        {
            if (sender is not ComboBox combo) return;
            if (combo.Template?.FindName("PART_Popup", combo) is Popup popup && popup.Child is UIElement child)
            {
                child.MouseLeave -= OnPopupChildMouseLeave;
                child.MouseLeave += OnPopupChildMouseLeave;
            }
        }

        private static void OnComboDropDownClosed(object? sender, EventArgs e)
        {
            if (sender is ComboBox combo)
                combo.Dispatcher.BeginInvoke(DispatcherPriority.Input, Mouse.Synchronize);
        }

        private static void OnPopupChildMouseLeave(object sender, MouseEventArgs e)
        {
            // Do not call Keyboard.ClearFocus() here: WPF ComboBox auto-closes its dropdown
            // whenever keyboard focus leaves the ComboBox/ComboBoxItem subtree.
            if (sender is DependencyObject obj)
                obj.Dispatcher.BeginInvoke(DispatcherPriority.Input, Mouse.Synchronize);
        }

        private static void OnComboOutsideMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ComboBox combo || !combo.IsDropDownOpen || e.ChangedButton != MouseButton.Left)
                return;

            var win = Window.GetWindow(combo);
            if (win is null) return;

            var pt = e.GetPosition(win);
            combo.IsDropDownOpen = false;
            if (ReferenceEquals(Mouse.Captured, combo))
                Mouse.Capture(null);
            e.Handled = true;

            ScheduleForwardOnMouseUp(win, pt, combo);
        }

        private static void OnPopupOutsideMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Popup popup || !popup.IsOpen || e.ChangedButton != MouseButton.Left)
                return;

            var anchor = popup.PlacementTarget ?? (popup.Parent as DependencyObject);
            var win = anchor is not null ? Window.GetWindow(anchor) : null;
            if (win is null) return;

            var pt = e.GetPosition(win);
            popup.IsOpen = false;
            if (ReferenceEquals(Mouse.Captured, popup) || ReferenceEquals(Mouse.Captured, popup.Child))
                Mouse.Capture(null);
            e.Handled = true;

            ScheduleForwardOnMouseUp(win, pt, popup.PlacementTarget);
        }

        private static void ScheduleForwardOnMouseUp(Window win, Point downPt, DependencyObject? excludedRoot)
        {
            CancelPendingPassThrough(win);

            var downTarget = ResolveInteractiveTarget(win, downPt, excludedRoot);
            if (downTarget is null)
            {
                win.Dispatcher.BeginInvoke(DispatcherPriority.Input, Mouse.Synchronize);
                return;
            }

            var state = new PendingPassThroughState
            {
                Window = win,
                ExcludedRoot = excludedRoot,
                DownPoint = downPt,
            };

            state.UpHandler = (_, args) =>
            {
                if (args.ChangedButton != MouseButton.Left) return;
                CancelPendingPassThrough(win);
                if (!win.IsActive) return;

                var upPt = args.GetPosition(win);
                var upTarget = ResolveInteractiveTarget(win, upPt, excludedRoot);
                if (!ReferenceEquals(upTarget, downTarget))
                {
                    Mouse.Synchronize();
                    return;
                }

                args.Handled = true;
                win.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    Mouse.Synchronize();
                    ActivateForwardTarget(upTarget);
                });
            };

            state.DeactivatedHandler = (_, _) => CancelPendingPassThrough(win);
            state.ExpiryTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(1500),
            };
            state.ExpiryTimer.Tick += (_, _) => CancelPendingPassThrough(win);

            win.SetValue(PendingPassThroughHookProperty, state);
            win.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, state.UpHandler, handledEventsToo: true);
            win.Deactivated += state.DeactivatedHandler;
            state.ExpiryTimer.Start();
        }

        private static void CancelPendingPassThrough(Window win)
        {
            if (win.GetValue(PendingPassThroughHookProperty) is not PendingPassThroughState state)
                return;

            win.ClearValue(PendingPassThroughHookProperty);
            win.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, state.UpHandler);
            win.Deactivated -= state.DeactivatedHandler;
            state.ExpiryTimer.Stop();
        }

        private static DependencyObject? ResolveInteractiveTarget(Window win, Point pt, DependencyObject? excludedRoot)
        {
            if (win.InputHitTest(pt) is not DependencyObject hit)
                return null;

            if (excludedRoot is not null && IsSelfOrDescendant(excludedRoot, hit))
                return null;

            var cur = hit;
            while (cur is not null)
            {
                if (cur is ComboBox or ButtonBase or TabItem or TextBox or ListBoxItem)
                    return cur;

                cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
            }

            return null;
        }

        private static void ActivateForwardTarget(DependencyObject target)
        {
            switch (target)
            {
                case ComboBox targetCombo when targetCombo.IsEnabled:
                    targetCombo.Focus();
                    targetCombo.IsDropDownOpen = true;
                    break;

                case ButtonBase btn when btn.IsEnabled:
                    btn.Focus();
                    var peer = UIElementAutomationPeer.CreatePeerForElement(btn);
                    if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoker)
                        invoker.Invoke();
                    else if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggler)
                        toggler.Toggle();
                    else if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider selector)
                        selector.Select();
                    break;

                case TabItem tab when tab.IsEnabled:
                    tab.IsSelected = true;
                    tab.Focus();
                    break;

                case TextBox tb when tb.IsEnabled:
                    tb.Focus();
                    Keyboard.Focus(tb);
                    break;

                case ListBoxItem lbi when lbi.IsEnabled:
                    lbi.IsSelected = true;
                    lbi.Focus();
                    break;
            }
        }

        private static bool IsSelfOrDescendant(DependencyObject root, DependencyObject candidate)
        {
            DependencyObject? cur = candidate;
            while (cur is not null)
            {
                if (ReferenceEquals(cur, root)) return true;
                cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
            }
            return false;
        }

        private static void OnLockFixedColumnResizingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not DataGrid grid || e.NewValue is not true || (bool)grid.GetValue(FixedResizeHookedProperty))
                return;

            grid.SetValue(FixedResizeHookedProperty, true);
            grid.Loaded += (_, _) => UpdateFixedColumnGrippers(grid);
            if (grid.Columns is INotifyCollectionChanged colNotify)
            {
                colNotify.CollectionChanged += (_, _) =>
                    grid.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateFixedColumnGrippers(grid));
            }
            grid.ColumnDisplayIndexChanged += (_, _) =>
                grid.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateFixedColumnGrippers(grid));
            grid.IsVisibleChanged += (_, args) =>
            {
                if (args.NewValue is true)
                    grid.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateFixedColumnGrippers(grid));
            };
            grid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDataGridThumbDragStarted), handledEventsToo: false);
        }

        private static void OnDataGridThumbDragStarted(object sender, DragStartedEventArgs e)
        {
            if (e.OriginalSource is not Thumb { Name: "PART_LeftHeaderGripper" } thumb)
                return;

            var header = FindVisualParent<DataGridColumnHeader>(thumb);
            var grid = FindVisualParent<DataGrid>(header);
            if (header?.Column is null || grid is null) return;

            var prev = PreviousVisibleColumn(grid, header.Column.DisplayIndex);
            if (prev is not null && !prev.CanUserResize)
                e.Handled = true;
        }

        public static void UpdateFixedColumnGrippers(DataGrid grid)
        {
            var headers = new List<DataGridColumnHeader>();
            // OPT-11：优先定位 DataGridColumnHeadersPresenter，仅遍历表头子树 O(columns)，
            // 避免全树扫描大量已实现的数据行与单元格。
            var presenter = FindVisualChild<DataGridColumnHeadersPresenter>(grid);
            if (presenter is not null)
                CollectVisualChildren(presenter, headers);
            else
                CollectVisualChildren(grid, headers);
            foreach (var header in headers)
            {
                if (header.Column is null) continue;
                var prev = PreviousVisibleColumn(grid, header.Column.DisplayIndex);
                var lockLeft = prev is not null && !prev.CanUserResize;
                if (header.Template?.FindName("PART_LeftHeaderGripper", header) is Thumb leftThumb)
                {
                    leftThumb.IsHitTestVisible = !lockLeft;
                    leftThumb.Visibility = lockLeft ? Visibility.Collapsed : Visibility.Visible;
                }
                if (header.Template?.FindName("PART_RightHeaderGripper", header) is Thumb rightThumb)
                {
                    var lockRight = !header.Column.CanUserResize;
                    rightThumb.IsHitTestVisible = !lockRight;
                    rightThumb.Visibility = lockRight ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }

        private static DataGridColumn? PreviousVisibleColumn(DataGrid grid, int displayIndex)
        {
            DataGridColumn? best = null;
            foreach (var col in grid.Columns)
            {
                if (col.Visibility != Visibility.Visible || col.DisplayIndex >= displayIndex) continue;
                if (best is null || col.DisplayIndex > best.DisplayIndex) best = col;
            }
            return best;
        }

        private static T? FindVisualParent<T>(DependencyObject? cur) where T : DependencyObject
            => WpfTreeHelper.FindVisualParent<T>(cur);

        private static void CollectVisualChildren<T>(DependencyObject root, List<T> results) where T : DependencyObject
            => WpfTreeHelper.CollectVisualChildren(root, results);

        private static T? FindVisualAncestor<T>(DependencyObject? child) where T : DependencyObject
            => WpfTreeHelper.FindVisualAncestor<T>(child);

        private static void OnSmartWheelScrollingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not UIElement element || e.NewValue is not true || (bool)element.GetValue(SmartWheelHookedProperty))
                return;

            element.SetValue(SmartWheelHookedProperty, true);
            element.PreviewMouseWheel += OnSmartWheelPreviewMouseWheel;
        }

        private static void OnSmartWheelPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled || e.Delta == 0 || sender is not DependencyObject dep)
                return;

            var ownSv = sender as ScrollViewer ?? FindVisualChild<ScrollViewer>(dep);
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                var targetSv = ownSv is not null && ownSv.ScrollableWidth > 0.5
                    ? ownSv
                    : FindScrollableHorizontalAncestor(dep);
                if (targetSv is null || targetSv.ScrollableWidth <= 0.5)
                    return;

                var step = -e.Delta * 0.4;
                targetSv.ScrollToHorizontalOffset(Math.Clamp(targetSv.HorizontalOffset + step, 0, targetSv.ScrollableWidth));
                e.Handled = true;
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                return;

            var ancestorSv = FindVisualAncestor<ScrollViewer>(dep);
            if (ancestorSv is null)
                return;

            var innerDisabled = ownSv is null ||
                                ownSv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ||
                                ownSv.ScrollableHeight <= 0.5;
            var atBoundary = ownSv is not null && ownSv.ScrollableHeight > 0.5 &&
                             ((e.Delta > 0 && ownSv.VerticalOffset <= 0.5) ||
                              (e.Delta < 0 && ownSv.VerticalOffset >= ownSv.ScrollableHeight - 0.5));

            if (!innerDisabled && !atBoundary)
                return;

            e.Handled = true;
            if (!ancestorSv.CanContentScroll)
            {
                var target = Math.Clamp(ancestorSv.VerticalOffset - e.Delta * 0.4, 0, ancestorSv.ScrollableHeight);
                ancestorSv.ScrollToVerticalOffset(target);
            }
            else if (e.Delta > 0)
            {
                ancestorSv.LineUp();
                ancestorSv.LineUp();
                ancestorSv.LineUp();
            }
            else
            {
                ancestorSv.LineDown();
                ancestorSv.LineDown();
                ancestorSv.LineDown();
            }
        }

        private static ScrollViewer? FindScrollableHorizontalAncestor(DependencyObject child)
        {
            var cur = VisualTreeHelper.GetParent(child);
            while (cur is not null)
            {
                if (cur is ScrollViewer sv && sv.ScrollableWidth > 0.5)
                    return sv;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return null;
        }

        private static readonly DependencyProperty ContextMenuOffsetHookedProperty =
            DependencyProperty.RegisterAttached("ContextMenuOffsetHooked", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        private static readonly DependencyProperty ContextMenuOffsetAdjustedProperty =
            DependencyProperty.RegisterAttached("ContextMenuOffsetAdjusted", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        private static readonly DependencyProperty SubmenuOffsetHookedProperty =
            DependencyProperty.RegisterAttached("SubmenuOffsetHooked", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        private static readonly DependencyProperty SubmenuOffsetAdjustedProperty =
            DependencyProperty.RegisterAttached("SubmenuOffsetAdjusted", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out NativePoint lpPoint);

        public static (double HorizontalOffset, double VerticalOffset) ComputeContextMenuOffsets(
            double cursorX,
            double cursorY,
            double menuLeft,
            double menuTop,
            double menuWidth,
            double menuHeight,
            Thickness shadowPadding)
        {
            var flippedUp = cursorY > menuTop + (menuHeight * 0.5);
            var flippedLeft = cursorX > menuLeft + (menuWidth * 0.5);
            var hOffset = flippedLeft ? shadowPadding.Right : -shadowPadding.Left;
            var vOffset = flippedUp ? shadowPadding.Bottom : -shadowPadding.Top;
            return (hOffset, vOffset);
        }

        public static (double HorizontalOffset, double VerticalOffset) ComputeContextMenuOffsetsForTarget(
            PlacementMode placement,
            Rect targetBounds,
            Rect menuBounds,
            Thickness shadowPadding)
        {
            double hOffset = 0;
            double vOffset = 0;
            var targetCenterX = targetBounds.Left + (targetBounds.Width * 0.5);
            var menuCenterX = menuBounds.Left + (menuBounds.Width * 0.5);

            switch (placement)
            {
                case PlacementMode.Bottom:
                case PlacementMode.Top:
                {
                    var flippedUp = menuBounds.Bottom <= targetBounds.Top + 2 ||
                                    (menuBounds.Top < targetBounds.Top && menuBounds.Bottom < targetBounds.Bottom);
                    vOffset = flippedUp ? shadowPadding.Bottom : -shadowPadding.Top;

                    var alignedRight = Math.Abs(menuBounds.Right - targetBounds.Right) <
                                       Math.Abs(menuBounds.Left - targetBounds.Left) - 1;
                    hOffset = alignedRight ? shadowPadding.Right : -shadowPadding.Left;
                    break;
                }
                case PlacementMode.Right:
                case PlacementMode.Left:
                {
                    var flippedLeft = menuBounds.Right <= targetBounds.Left + 2 || menuCenterX < targetCenterX;
                    hOffset = flippedLeft ? shadowPadding.Right : -shadowPadding.Left;

                    var alignedBottom = Math.Abs(menuBounds.Bottom - targetBounds.Bottom) <
                                        Math.Abs(menuBounds.Top - targetBounds.Top) - 1;
                    vOffset = alignedBottom ? shadowPadding.Bottom : -shadowPadding.Top;
                    break;
                }
                case PlacementMode.Relative:
                case PlacementMode.RelativePoint:
                {
                    hOffset = -shadowPadding.Left;
                    vOffset = -shadowPadding.Top;
                    break;
                }
            }

            return (hOffset, vOffset);
        }

        private static void OnContextMenuShadowPaddingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ContextMenu menu) return;
            if ((bool)menu.GetValue(ContextMenuOffsetHookedProperty)) return;
            menu.SetValue(ContextMenuOffsetHookedProperty, true);

            menu.Opened += OnContextMenuOpenedForShadowOffset;
            menu.Closed += OnContextMenuClosedForShadowOffset;
        }

        private static void OnContextMenuOpenedForShadowOffset(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu menu) return;
            var padding = GetContextMenuShadowPadding(menu);
            if (padding == default) return;

            try
            {
                var source = PresentationSource.FromVisual(menu);
                var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var menuTopLeftDip = transform.Transform(menu.PointToScreen(new Point(0, 0)));
                double hOffset;
                double vOffset;

                if (menu.Placement is PlacementMode.MousePoint or PlacementMode.Mouse)
                {
                    if (!GetCursorPos(out var rawCursor)) return;
                    var cursorDip = transform.Transform(new Point(rawCursor.X, rawCursor.Y));
                    (hOffset, vOffset) = ComputeContextMenuOffsets(
                        cursorDip.X,
                        cursorDip.Y,
                        menuTopLeftDip.X,
                        menuTopLeftDip.Y,
                        menu.ActualWidth,
                        menu.ActualHeight,
                        padding);
                }
                else if (menu.Placement is PlacementMode.Bottom or PlacementMode.Top or PlacementMode.Left or PlacementMode.Right or PlacementMode.Relative or PlacementMode.RelativePoint &&
                         menu.PlacementTarget is FrameworkElement target && target.IsLoaded)
                {
                    var targetP1 = transform.Transform(target.PointToScreen(new Point(0, 0)));
                    var targetP2 = transform.Transform(target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight)));
                    var targetRect = new Rect(
                        new Point(Math.Min(targetP1.X, targetP2.X), Math.Min(targetP1.Y, targetP2.Y)),
                        new Point(Math.Max(targetP1.X, targetP2.X), Math.Max(targetP1.Y, targetP2.Y)));
                    var menuRect = new Rect(menuTopLeftDip, new Size(menu.ActualWidth, menu.ActualHeight));
                    (hOffset, vOffset) = ComputeContextMenuOffsetsForTarget(menu.Placement, targetRect, menuRect, padding);
                }
                else
                {
                    return;
                }

                menu.SetValue(ContextMenuOffsetAdjustedProperty, true);
                menu.HorizontalOffset = hOffset;
                menu.VerticalOffset = vOffset;
            }
            catch (InvalidOperationException)
            {
                // Visual may not be connected to a presentation source during teardown/tests.
            }
        }

        public static (double HorizontalOffset, double VerticalOffset) ComputeSubmenuOffsets(
            Rect targetBounds,
            Rect submenuBounds,
            Thickness shadowPadding,
            double parentInset = 4.0,
            double desiredGap = 0.5,
            double verticalInset = 4.0)
        {
            var targetCenterX = targetBounds.Left + (targetBounds.Width * 0.5);
            var submenuCenterX = submenuBounds.Left + (submenuBounds.Width * 0.5);
            var flippedLeft = submenuBounds.Right <= targetBounds.Left + 2 || submenuCenterX < targetCenterX;

            var hOffset = flippedLeft
                ? shadowPadding.Right - parentInset - desiredGap
                : parentInset + desiredGap - shadowPadding.Left;

            var alignedBottom = Math.Abs(submenuBounds.Bottom - targetBounds.Bottom) <
                                Math.Abs(submenuBounds.Top - targetBounds.Top) - 1;
            var vOffset = alignedBottom
                ? shadowPadding.Bottom + verticalInset
                : -(shadowPadding.Top + verticalInset);

            return (hOffset, vOffset);
        }

        private static void OnSubmenuShadowPaddingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Popup popup) return;
            if ((bool)popup.GetValue(SubmenuOffsetHookedProperty)) return;
            popup.SetValue(SubmenuOffsetHookedProperty, true);

            popup.Opened += OnSubmenuPopupOpenedForShadowOffset;
            popup.Closed += OnSubmenuPopupClosedForShadowOffset;
        }

        private static void OnSubmenuPopupOpenedForShadowOffset(object? sender, EventArgs e)
        {
            if (sender is not Popup popup || popup.Child is not FrameworkElement child || popup.PlacementTarget is not FrameworkElement target)
                return;

            var padding = GetSubmenuShadowPadding(popup);
            if (padding == default || !target.IsLoaded)
                return;

            try
            {
                var source = PresentationSource.FromVisual(child);
                var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var childP1 = transform.Transform(child.PointToScreen(new Point(0, 0)));
                var childSize = new Size(child.ActualWidth, child.ActualHeight);
                var targetP1 = transform.Transform(target.PointToScreen(new Point(0, 0)));
                var targetP2 = transform.Transform(target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight)));
                var targetRect = new Rect(
                    new Point(Math.Min(targetP1.X, targetP2.X), Math.Min(targetP1.Y, targetP2.Y)),
                    new Point(Math.Max(targetP1.X, targetP2.X), Math.Max(targetP1.Y, targetP2.Y)));
                var submenuRect = new Rect(childP1, childSize);
                var (hOffset, vOffset) = ComputeSubmenuOffsets(targetRect, submenuRect, padding);

                popup.SetValue(SubmenuOffsetAdjustedProperty, true);
                popup.HorizontalOffset = hOffset;
                popup.VerticalOffset = vOffset;
            }
            catch (InvalidOperationException)
            {
                // Visual may not be connected to a presentation source during teardown/tests.
            }
        }

        private static void OnSubmenuPopupClosedForShadowOffset(object? sender, EventArgs e)
        {
            if (sender is not Popup popup) return;
            if (!(bool)popup.GetValue(SubmenuOffsetAdjustedProperty)) return;
            popup.SetValue(SubmenuOffsetAdjustedProperty, false);
            popup.HorizontalOffset = 0;
            popup.VerticalOffset = 0;
        }

        private static void OnContextMenuClosedForShadowOffset(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu menu) return;
            if (!(bool)menu.GetValue(ContextMenuOffsetAdjustedProperty)) return;
            menu.SetValue(ContextMenuOffsetAdjustedProperty, false);
            menu.HorizontalOffset = 0;
            menu.VerticalOffset = 0;
        }

        public static readonly DependencyProperty IndeterminateProgressBarProperty =
            DependencyProperty.RegisterAttached(
                "IndeterminateProgressBar",
                typeof(bool),
                typeof(ThemeEffects),
                new PropertyMetadata(false, OnIndeterminateProgressBarChanged));

        public static bool GetIndeterminateProgressBar(DependencyObject obj) => (bool)obj.GetValue(IndeterminateProgressBarProperty);
        public static void SetIndeterminateProgressBar(DependencyObject obj, bool value) => obj.SetValue(IndeterminateProgressBarProperty, value);

        private static readonly DependencyProperty IndeterminateHookedProperty =
            DependencyProperty.RegisterAttached("IndeterminateHooked", typeof(bool), typeof(ThemeEffects), new PropertyMetadata(false));

        private static readonly DependencyProperty IndeterminateTrackProperty =
            DependencyProperty.RegisterAttached("IndeterminateTrack", typeof(FrameworkElement), typeof(ThemeEffects), new PropertyMetadata(null));

        private static readonly DependencyProperty IndeterminateLastWidthProperty =
            DependencyProperty.RegisterAttached("IndeterminateLastWidth", typeof(double), typeof(ThemeEffects), new PropertyMetadata(-1d));

        private static void OnIndeterminateProgressBarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement bar) return;
            if (e.NewValue is not true)
            {
                StopIndeterminateAnimation(bar);
                return;
            }

            if (!(bool)bar.GetValue(IndeterminateHookedProperty))
            {
                bar.SetValue(IndeterminateHookedProperty, true);
                bar.Loaded += OnIndeterminateBarStateChanged;
                bar.IsVisibleChanged += OnIndeterminateBarVisibleChanged;
                bar.Unloaded += OnIndeterminateBarUnloaded;
            }

            EnsureIndeterminateTrackHook(bar);
            UpdateIndeterminateAnimation(bar);
        }

        private static void EnsureIndeterminateTrackHook(FrameworkElement bar)
        {
            var nextTrack = VisualTreeHelper.GetParent(bar) as FrameworkElement;
            var prevTrack = bar.GetValue(IndeterminateTrackProperty) as FrameworkElement;
            if (ReferenceEquals(prevTrack, nextTrack))
                return;

            if (prevTrack is not null)
                prevTrack.SizeChanged -= OnIndeterminateTrackSizeChanged;

            bar.SetValue(IndeterminateTrackProperty, nextTrack);
            if (nextTrack is not null)
                nextTrack.SizeChanged += OnIndeterminateTrackSizeChanged;
        }

        private static void OnIndeterminateTrackSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement track)
            {
                var count = VisualTreeHelper.GetChildrenCount(track);
                for (var i = 0; i < count; i++)
                {
                    if (VisualTreeHelper.GetChild(track, i) is FrameworkElement child && GetIndeterminateProgressBar(child))
                        UpdateIndeterminateAnimation(child);
                }
            }
        }

        private static void OnIndeterminateBarStateChanged(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement bar)
            {
                EnsureIndeterminateTrackHook(bar);
                UpdateIndeterminateAnimation(bar);
            }
        }

        private static void OnIndeterminateBarVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is FrameworkElement bar)
            {
                EnsureIndeterminateTrackHook(bar);
                UpdateIndeterminateAnimation(bar);
            }
        }

        private static void OnIndeterminateBarUnloaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement bar)
                StopIndeterminateAnimation(bar);
        }

        private static void UpdateIndeterminateAnimation(FrameworkElement bar)
        {
            if (!bar.IsVisible || !GetIndeterminateProgressBar(bar))
            {
                StopIndeterminateAnimation(bar);
                return;
            }

            var track = VisualTreeHelper.GetParent(bar) as FrameworkElement;
            var trackWidth = track?.ActualWidth ?? 0d;
            if (trackWidth <= 1d)
            {
                StopIndeterminateAnimation(bar);
                return;
            }

            var lastWidth = (double)bar.GetValue(IndeterminateLastWidthProperty);
            if (lastWidth > 0d && Math.Abs(trackWidth - lastWidth) < 1d && bar.RenderTransform is TranslateTransform)
                return;

            bar.SetValue(IndeterminateLastWidthProperty, trackWidth);

            var barWidth = Math.Clamp(trackWidth * 0.30d, 40d, 180d);
            if (barWidth > trackWidth * 0.65d)
                barWidth = Math.Max(16d, trackWidth * 0.5d);
            bar.Width = barWidth;

            var translate = bar.RenderTransform as TranslateTransform;
            if (translate is null || translate.IsFrozen)
            {
                translate = new TranslateTransform(-barWidth, 0d);
                bar.RenderTransform = translate;
            }

            var durationMs = Math.Clamp(950d + trackWidth * 0.9d, 1100d, 1900d);
            var animation = new DoubleAnimation(-barWidth, trackWidth, TimeSpan.FromMilliseconds(durationMs))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            };
            translate.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }

        private static void StopIndeterminateAnimation(FrameworkElement bar)
        {
            bar.SetValue(IndeterminateLastWidthProperty, -1d);
            if (bar.RenderTransform is TranslateTransform translate && !translate.IsFrozen)
            {
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.X = 0d;
            }
        }

        private static T? FindVisualChild<T>(DependencyObject? root) where T : DependencyObject
        {
            if (root is null) return null;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;
                var nested = FindVisualChild<T>(child);
                if (nested is not null) return nested;
            }
            return null;
        }
    }
}


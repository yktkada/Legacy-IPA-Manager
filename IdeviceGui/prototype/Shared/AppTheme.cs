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
    /// Rendered only in Fluent templates; Legacy templates omit icon presenters cleanly.
    /// </summary>
    internal static class ThemeIcons
    {
        private static Geometry G(string data)
        {
            var g = Geometry.Parse(data);
            g.Freeze();
            return g;
        }

        public static Geometry AddFolder { get; } = G("M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4M15,9H17V12H20V14H17V17H15V14H12V12H15V9Z");
        public static Geometry IndexBrowse { get; } = G("M12,3C7.58,3 4,4.79 4,7C4,9.21 7.58,11 12,11C16.42,11 20,9.21 20,7C20,4.79 16.42,3 12,3M4,9V12C4,14.21 7.58,16 12,16C16.42,16 20,14.21 20,12V9C20,11.21 16.42,13 12,13C7.58,13 4,11.21 4,9M4,14V17C4,19.21 7.58,21 12,21C16.42,21 20,19.21 20,17V14C20,16.21 16.42,18 12,18C7.58,18 4,16.21 4,14Z");
        public static Geometry InstallTo { get; } = G("M5,20H19V18H5M19,9H15V3H9V9H5L12,16L19,9Z");
        public static Geometry Logs { get; } = G("M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M18,20H6V4H13V9H18V20M8,12H16V14H8V12M8,16H14V18H8V16Z");
        public static Geometry Settings { get; } = G("M12,15.5A3.5,3.5 0 0,1 8.5,12A3.5,3.5 0 0,1 12,8.5A3.5,3.5 0 0,1 15.5,12A3.5,3.5 0 0,1 12,15.5M19.43,12.97C19.47,12.65 19.5,12.33 19.5,12C19.5,11.67 19.47,11.34 19.43,11L21.54,9.37C21.73,9.22 21.78,8.95 21.66,8.73L19.66,5.27C19.54,5.05 19.27,4.96 19.05,5.05L16.56,6.05C16.04,5.66 15.5,5.32 14.87,5.07L14.5,2.42C14.46,2.18 14.25,2 14,2H10C9.75,2 9.54,2.18 9.5,2.42L9.13,5.07C8.5,5.32 7.96,5.66 7.44,6.05L4.95,5.05C4.73,4.96 4.46,5.05 4.34,5.27L2.34,8.73C2.21,8.95 2.27,9.22 2.46,9.37L4.57,11C4.53,11.34 4.5,11.67 4.5,12C4.5,12.33 4.53,12.65 4.57,12.97L2.46,14.63C2.27,14.78 2.21,15.05 2.34,15.27L4.34,18.73C4.46,18.95 4.73,19.03 4.95,18.95L7.44,17.94C7.96,18.34 8.5,18.68 9.13,18.93L9.5,21.58C9.54,21.82 9.75,22 10,22H14C14.25,22 14.46,21.82 14.5,21.58L14.87,18.93C15.5,18.67 16.04,18.34 16.56,17.94L19.05,18.95C19.27,19.03 19.54,18.95 19.66,18.73L21.66,15.27C21.78,15.05 21.73,14.78 21.54,14.63L19.43,12.97Z");
        public static Geometry Refresh { get; } = G("M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z");
        public static Geometry Library { get; } = G("M4,6H2V20A2,2 0 0,0 4,22H18V20H4V6M20,2H8A2,2 0 0,0 6,4V16A2,2 0 0,0 8,18H20A2,2 0 0,0 22,16V4A2,2 0 0,0 20,2M20,16H8V4H20V16Z");
        public static Geometry DeviceApps { get; } = G("M17,19H7V5H17M17,1H7C5.89,1 5,1.89 5,3V21A2,2 0 0,0 7,23H17A2,2 0 0,0 19,21V3C19,1.89 18.1,1 17,1Z");
        public static Geometry MultiSelect { get; } = G("M0.41,13.41L6,19L7.41,17.58L1.83,12L0.41,13.41M22.24,5.58L11.66,16.17L7.5,12L6.07,13.41L11.66,19L23.66,7L22.24,5.58M18,7L16.59,5.58L10.24,11.93L11.66,13.34L18,7Z");
        public static Geometry Group { get; } = G("M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4Z");
        public static Geometry ScanIncremental { get; } = G("M13,2.05V5.08C16.39,5.57 19,8.47 19,12C19,12.9 18.82,13.75 18.5,14.54L21.12,16.07C21.68,14.83 22,13.45 22,12C22,6.82 18.05,2.55 13,2.05M12,19A7,7 0 0,1 5,12C5,8.47 7.61,5.57 11,5.08V2.05C5.95,2.55 2,6.82 2,12A10,10 0 0,0 12,22C15.3,22 18.23,20.39 20.05,17.91L17.45,16.41C16.17,17.99 14.21,19 12,19Z");
        public static Geometry ScanFull { get; } = G("M12,4V1L8,5L12,9V6A6,6 0 0,1 18,12A6,6 0 0,1 12,18A6,6 0 0,1 6,12H4A8,8 0 0,0 12,20A8,8 0 0,0 20,12A8,8 0 0,0 12,4Z");
        public static Geometry Filter { get; } = G("M14,12V19.88C14.04,20.18 13.94,20.5 13.71,20.71C13.32,21.1 12.69,21.1 12.3,20.71L10.29,18.7C10.06,18.47 9.96,18.16 10,17.87V12H9.97L4.21,4.62C3.87,4.19 3.95,3.56 4.38,3.22C4.57,3.08 4.78,3 5,3V3H19V3C19.22,3 19.43,3.08 19.62,3.22C20.05,3.56 20.13,4.19 19.79,4.62L14.03,12H14Z");
        public static Geometry Pause { get; } = G("M14,19H18V5H14M6,19H10V5H6V19Z");
        public static Geometry Cancel { get; } = G("M19,6.41L17.59,5L12,10.59L6.41,5L5,6.41L10.59,12L5,17.59L6.41,19L12,13.41L17.59,19L19,17.59L13.41,12L19,6.41Z");
        public static Geometry Clear { get; } = G("M19,4H15.5L14.5,3H9.5L8.5,4H5V6H19M6,19A2,2 0 0,0 8,21H16A2,2 0 0,0 18,19V7H6V19Z");
        public static Geometry Export { get; } = G("M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M12,19L8,15H10.5V12H13.5V15H16L12,19M13,9V3.5L18.5,9H13Z");
        public static Geometry Detail { get; } = G("M3,4H21V6H3V4M3,9H17V11H3V9M3,14H21V16H3V14M3,19H17V21H3V19Z");
        public static Geometry SelectAll { get; } = G("M9,9H15V15H9M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M19,19H5V5H19V19Z");
        public static Geometry ClearSelection { get; } = G("M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M19,19H5V5H19V19Z");
        public static Geometry Copy { get; } = G("M19,21H8V7H19M19,5H8A2,2 0 0,0 6,7V21A2,2 0 0,0 8,23H19A2,2 0 0,0 21,21V7A2,2 0 0,0 19,5M16,1H4A2,2 0 0,0 2,3V17H4V3H16V1Z");
        public static Geometry OpenLink { get; } = G("M14,3V5H17.59L7.76,14.83L9.17,16.24L19,6.41V10H21V3M19,19H5V5H12V3H5C3.89,3 3,3.9 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V12H19V19Z");
        public static Geometry Reset { get; } = G("M13.5,8H12V13L16.28,15.54L17,14.33L13.5,12.25V8M13,3A9,9 0 0,0 4,12H1L4.96,16.03L9,12H6A7,7 0 0,1 13,5A7,7 0 0,1 20,12A7,7 0 0,1 13,19C11.07,19 9.32,18.21 8.06,16.94L6.64,18.36C8.27,20 10.5,21 13,21A9,9 0 0,0 22,12A9,9 0 0,0 13,3Z");
        public static Geometry Appearance { get; } = G("M17.5,12A1.5,1.5 0 0,1 16,10.5A1.5,1.5 0 0,1 17.5,9A1.5,1.5 0 0,1 19,10.5A1.5,1.5 0 0,1 17.5,12M14.5,8A1.5,1.5 0 0,1 13,6.5A1.5,1.5 0 0,1 14.5,5A1.5,1.5 0 0,1 16,6.5A1.5,1.5 0 0,1 14.5,8M9.5,8A1.5,1.5 0 0,1 8,6.5A1.5,1.5 0 0,1 9.5,5A1.5,1.5 0 0,1 11,6.5A1.5,1.5 0 0,1 9.5,8M6.5,12A1.5,1.5 0 0,1 5,10.5A1.5,1.5 0 0,1 6.5,9A1.5,1.5 0 0,1 8,10.5A1.5,1.5 0 0,1 6.5,12M12,3A9,9 0 0,0 3,12A9,9 0 0,0 12,21A1.5,1.5 0 0,0 13.5,19.5C13.5,19.11 13.35,18.76 13.11,18.5C12.88,18.23 12.73,17.88 12.73,17.5A1.5,1.5 0 0,1 14.23,16H16A5,5 0 0,0 21,11C21,6.58 16.97,3 12,3Z");
        public static Geometry Icons { get; } = G("M8.5,13.5L11,16.5L14.5,12L19,18H5M21,19V5C21,3.89 20.1,3 19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19Z");
        public static Geometry Layout { get; } = G("M3,3H11V11H3V3M13,3H21V11H13V3M3,13H11V21H3V13M13,13H21V21H13V13Z");
        public static Geometry Queue { get; } = G("M3,13H5V11H3V13M3,17H5V15H3V17M3,9H5V7H3V9M7,13H21V11H7V13M7,17H21V15H7V17M7,7V9H21V7H7Z");
        public static Geometry Security { get; } = G("M12,1L3,5V11C3,16.55 6.84,21.74 12,23C17.16,21.74 21,16.55 21,11V5L12,1M12,11.99H19C18.47,16.11 15.72,19.78 12,20.93V12H5V6.3L12,3.19V11.99Z");
        public static Geometry Tickets { get; } = G("M19.6,8.0 L18.4,4.4 C18.0,3.3 16.9,2.8 15.8,3.2 L3.1,8.0 C2.1,8.4 1.6,9.5 2.0,10.6 L2.4,11.7 V11.5 C2.4,9.6 3.7,8.0 5.5,8.0 Z M20,9.5 H5.5 C4.4,9.5 3.5,10.4 3.5,11.5 V13.5 C4.6,13.8 5.4,14.6 5.4,15.5 C5.4,16.4 4.6,17.2 3.5,17.5 V19.5 C3.5,20.6 4.4,21.5 5.5,21.5 H20 C21.1,21.5 22,20.6 22,19.5 V17.5 C20.9,17.2 20.1,16.4 20.1,15.5 C20.1,14.6 20.9,13.8 22,13.5 V11.5 C22,10.4 21.1,9.5 20,9.5 Z M11.2,19.4 H9.4 V17.5 H11.2 Z M11.2,16.5 H9.4 V14.5 H11.2 Z M11.2,13.5 H9.4 V11.6 H11.2 Z");
        public static Geometry About { get; } = G("M11,9H13V7H11M12,20C7.59,20 4,16.41 4,12C4,7.59 7.59,4 12,4C16.41,4 20,7.59 20,12C20,16.41 16.41,20 12,20M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,17H13V11H11V17Z");
        public static Geometry Network { get; } = G("M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,19.93C7.05,19.44 4,16.08 4,12C4,11.38 4.08,10.79 4.21,10.21L9,15V16A2,2 0 0,0 11,18M17.9,17.39C17.64,16.58 16.9,16 16,16H15V13A1,1 0 0,0 14,12H8V10H10A1,1 0 0,0 11,9V7H13A2,2 0 0,0 15,5V4.59C17.93,5.78 20,8.65 20,12C20,14.08 19.2,15.97 17.9,17.39Z");
        public static Geometry PanelRight { get; } = G("M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M14,19H5V5H14V19M19,19H16V5H19V19Z");
        public static Geometry BrowseDots { get; } = G("M19,20H4C2.89,20 2,19.1 2,18V6C2,4.89 2.89,4 4,4H10L12,6H19A2,2 0 0,1 21,8H21L4,8V18L6.14,10H23.21L20.93,18.5C20.7,19.37 19.92,20 19,20Z");
    }

    /// <summary>
    /// Attached interaction and geometry helpers for Fluent theme polish (optional 0.97x press spring,
    /// vector icons via ContentTemplate/HeaderTemplate without mutating string Content/Header, and rounded clipping).
    /// </summary>
    internal static class ThemeEffects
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

        internal static bool IsGlobalClickSpringEnabled { get; set; }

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

        internal static void UpdateFixedColumnGrippers(DataGrid grid)
        {
            var headers = new List<DataGridColumnHeader>();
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
        {
            while (cur is not null)
            {
                if (cur is T match) return match;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return null;
        }

        private static void CollectVisualChildren<T>(DependencyObject root, List<T> results) where T : DependencyObject
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) results.Add(match);
                CollectVisualChildren(child, results);
            }
        }

        private static T? FindVisualAncestor<T>(DependencyObject? child) where T : DependencyObject
        {
            var cur = child is null ? null : VisualTreeHelper.GetParent(child);
            while (cur is not null)
            {
                if (cur is T match) return match;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return null;
        }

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

#if IDEVICEINDEX
namespace IdeviceIndex
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Views
#elif IDEVICEWEB
namespace IdeviceWeb.Views
#else
namespace IdeviceGui.Views
#endif
{
    internal sealed record ThemeConfig(
        string Style,
        string ColorMode,
        bool MicaEnabled,
        bool ClickSpringEnabled)
    {
        public const string StyleKey = "Ui.ThemeStyle";
        public const string StyleFluent = "fluent";
        public const string StyleLegacy = "legacy";

        public const string ColorModeKey = "Ui.ColorMode";
        public const string ColorSystem = "system";
        public const string ColorLight = "light";
        public const string ColorDark = "dark";

        public const string MicaKey = "Ui.MicaBackdrop";
        public const string ClickSpringKey = "Ui.ClickSpring";

        public static ThemeConfig Default { get; } = new(StyleFluent, ColorSystem, MicaEnabled: true, ClickSpringEnabled: false);
        public static ThemeConfig LegacyDefault { get; } = new(StyleLegacy, ColorLight, MicaEnabled: false, ClickSpringEnabled: false);

        public bool IsFluent => string.Equals(Style, StyleFluent, StringComparison.Ordinal);

        public ThemeConfig Normalize()
        {
            var normalizedStyle = NormalizeStyle(Style);
            var normalizedColor = NormalizeColorMode(ColorMode);
            return new ThemeConfig(normalizedStyle, normalizedColor, MicaEnabled, ClickSpringEnabled);
        }

        public static string NormalizeStyle(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return StyleFluent;
            var trimmed = raw.Trim().Trim('"');
            if (string.Equals(trimmed, StyleLegacy, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "classic", StringComparison.OrdinalIgnoreCase))
            {
                return StyleLegacy;
            }
            return StyleFluent;
        }

        public static string NormalizeColorMode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return ColorSystem;
            var trimmed = raw.Trim().Trim('"');
            if (string.Equals(trimmed, ColorLight, StringComparison.OrdinalIgnoreCase))
                return ColorLight;
            if (string.Equals(trimmed, ColorDark, StringComparison.OrdinalIgnoreCase))
                return ColorDark;
            return ColorSystem;
        }
    }

    /// <summary>
    /// Dual-mode theme coordinator (Legacy Classic vs Fluent + Light/Dark/System, Win11 Mica backdrop,
    /// and shared semantic brush keys) for both IdeviceGui and IdeviceIndex.
    /// </summary>
    internal static class AppTheme
    {
        public const string TextPrimaryBrushKey = "Theme_TextPrimaryBrush";
        public const string TextSecondaryBrushKey = "Theme_TextSecondaryBrush";
        public const string TextMutedBrushKey = "Theme_TextMutedBrush";
        public const string WindowCanvasBrushKey = "Theme_WindowCanvasBrush";
        public const string SurfaceCardBrushKey = "Theme_SurfaceCardBrush";
        public const string SurfaceSubtleBrushKey = "Theme_SurfaceSubtleBrush";
        public const string BorderBrushKey = "Theme_BorderBrush";
        public const string CardBorderBrushKey = "Theme_CardBorderBrush";
        public const string GridLineBrushKey = "Theme_GridLineBrush";
        public const string SplitterBrushKey = "Theme_SplitterBrush";
        public const string ScrollTrackBrushKey = "Theme_ScrollTrackBrush";
        public const string ScrollThumbBrushKey = "Theme_ScrollThumbBrush";

        public const string AccentBrushKey = "Theme_AccentBrush";
        public const string AccentHoverBrushKey = "Theme_AccentHoverBrush";
        public const string AccentPressedBrushKey = "Theme_AccentPressedBrush";
        public const string AccentFgBrushKey = "Theme_AccentFgBrush";
        public const string FocusAccentLineBrushKey = "Theme_FocusAccentLineBrush";
        public const string SelectedAccentPillBrushKey = "Theme_SelectedAccentPillBrush";
        public const string BadgeBgBrushKey = "Theme_BadgeBgBrush";
        public const string BadgeBorderBrushKey = "Theme_BadgeBorderBrush";
        public const string ToolbarControlBgBrushKey = "Theme_ToolbarControlBgBrush";
        public const string ToolbarControlHoverBrushKey = "Theme_ToolbarControlHoverBrush";
        public const string MenuItemHoverBrushKey = "Theme_MenuItemHoverBrush";
        public const string GridRowHoverBrushKey = "Theme_GridRowHoverBrush";

        public const string WarningBgBrushKey = "Theme_WarningBgBrush";
        public const string WarningBorderBrushKey = "Theme_WarningBorderBrush";
        public const string WarningFgBrushKey = "Theme_WarningFgBrush";
        public const string InfoBgBrushKey = "Theme_InfoBgBrush";
        public const string InfoBorderBrushKey = "Theme_InfoBorderBrush";
        public const string InfoFgBrushKey = "Theme_InfoFgBrush";
        public const string ErrorTextBrushKey = "Theme_ErrorTextBrush";
        public const string SuccessTextBrushKey = "Theme_SuccessTextBrush";
        public const string LogErrorBrushKey = "Theme_LogErrorBrush";
        public const string LogEndBrushKey = "Theme_LogEndBrush";

        public const string SelectedRowBrushKey = "Theme_SelectedRowBrush";
        public const string MissingRowBrushKey = "Theme_MissingRowBrush";
        public const string ArmedRowBrushKey = "Theme_ArmedRowBrush";
        public const string ArmedTextBrushKey = "Theme_ArmedTextBrush";
        public const string InstalledRowBrushKey = "Theme_InstalledRowBrush";
        public const string FailedRowBrushKey = "Theme_FailedRowBrush";
        public const string InstallWaitingRowBrushKey = "Theme_InstallWaitingRowBrush";
        public const string InstallActiveRowBrushKey = "Theme_InstallActiveRowBrush";
        public const string UninstallWaitingRowBrushKey = "Theme_UninstallWaitingRowBrush";
        public const string UninstallActiveRowBrushKey = "Theme_UninstallActiveRowBrush";
        public const string PausedRowBrushKey = "Theme_PausedRowBrush";
        public const string TabInactiveBgBrushKey = "Theme_TabInactiveBgBrush";
        public const string TabSelectedBgBrushKey = "Theme_TabSelectedBgBrush";

        public const string JumpBarBgBrushKey = "Theme_JumpBarBgBrush";
        public const string JumpBarBorderBrushKey = "Theme_JumpBarBorderBrush";
        public const string JumpBarFgBrushKey = "Theme_JumpBarFgBrush";
        public const string JumpBarHoverBrushKey = "Theme_JumpBarHoverBrush";
        public const string JumpBarPressedBrushKey = "Theme_JumpBarPressedBrush";
        public const string JumpBarDisabledFgBrushKey = "Theme_JumpBarDisabledFgBrush";
        public const string JumpBarCornerRadiusKey = "Theme_JumpBarCornerRadius";
        public const string JumpBarBorderThicknessKey = "Theme_JumpBarBorderThickness";

        public const string MenuIconNormalBrushKey = "Theme_MenuIconNormalBrush";
        public const string MenuIconDisabledBrushKey = "Theme_MenuIconDisabledBrush";
        public const string CjkOpticalOffsetKey = "Theme_CjkOpticalOffset";

        private const string ThemeDictMarkerKey = "__IdeviceThemeDictionaryMarker";
        private const int DwmUseImmersiveDarkModeFallback19 = 19;
        private const int DwmUseImmersiveDarkMode = 20;
        private const int DwmBorderColor = 34;
        private const int DwmCaptionColor = 35;
        private const int DwmTextColor = 36;
        private const int DwmSystemBackdropType = 38;
        private const int DwmsbtMainWindow = 2; // Mica
        private const int DwmsbtNone = 1;
        private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);

        private static Application? _hookedApp;
        private static UserPreferenceChangedEventHandler? _prefHandler;
        private static ThemeConfig _activeConfig = ThemeConfig.Default;
        private static bool? _currentDark;

        public static ThemeConfig ActiveConfig => _activeConfig;
        public static bool IsFluent => _activeConfig.IsFluent;
        public static bool ClickSpringEnabled => _activeConfig.IsFluent && _activeConfig.ClickSpringEnabled;
        public static bool IsDarkMode => _currentDark ?? ResolveDarkMode(_activeConfig);

        public static void Initialize(Application app, ThemeConfig? config = null)
        {
            ArgumentNullException.ThrowIfNull(app);

            _activeConfig = (config ?? ThemeConfig.Default).Normalize();
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = _activeConfig.IsFluent && _activeConfig.ClickSpringEnabled;

            app.ThemeMode = ResolveWpfThemeMode(_activeConfig);

            var isDark = ResolveDarkMode(_activeConfig);
            _currentDark = isDark;
            ApplyThemeDictionary(app.Resources, _activeConfig.IsFluent);
            ApplySemanticBrushes(app.Resources, isDark, _activeConfig.IsFluent);

            if (_hookedApp is not null)
                return;

            _hookedApp = app;
            _prefHandler = (_, _) =>
            {
                var cfg = _activeConfig;
                var nextDark = ResolveDarkMode(cfg);
                if (_currentDark == nextDark) return;
                _currentDark = nextDark;
                var targetApp = _hookedApp;
                if (targetApp is null) return;
                targetApp.Dispatcher.BeginInvoke(() =>
                {
                    if (_hookedApp is null) return;
                    ApplySemanticBrushes(targetApp.Resources, nextDark, _activeConfig.IsFluent);
                    foreach (Window win in targetApp.Windows)
                        ApplyWindowChromeBackdrop(win);
                    ThemeChanged?.Invoke();
                });
            };
            SystemEvents.UserPreferenceChanged += _prefHandler;
        }

        internal static event Action? ThemeChanged;

        /// <summary>Applies theme style, color mode, Mica backdrop, and semantic brushes immediately to all open windows.</summary>
        public static void ApplyLive(Application app, ThemeConfig config)
        {
            ArgumentNullException.ThrowIfNull(app);

            var normalized = config.Normalize();
            _activeConfig = normalized;
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = normalized.IsFluent && normalized.ClickSpringEnabled;

            app.ThemeMode = ResolveWpfThemeMode(normalized);
            var isDark = ResolveDarkMode(normalized);
            _currentDark = isDark;

            ApplyThemeDictionary(app.Resources, normalized.IsFluent);
            ApplySemanticBrushes(app.Resources, isDark, normalized.IsFluent);

            foreach (Window win in app.Windows)
            {
                if (!normalized.IsFluent)
                    win.ClearValue(Control.FontFamilyProperty);
                AttachWindowBackdrop(win, normalized, isDark);
            }

            ThemeChanged?.Invoke();
        }

        /// <summary>Updates static active theme state for headless tests where Application.Initialize did not run.</summary>
        internal static ThemeConfig SetActiveConfigForTesting(ThemeConfig config)
        {
            var prev = _activeConfig;
            _activeConfig = config.Normalize();
            _currentDark = ResolveDarkMode(_activeConfig);
            ThemeChanged?.Invoke();
            return prev;
        }

        public static void EnsureForWindow(FrameworkElement window, ThemeConfig? overrideConfig = null)
        {
            ArgumentNullException.ThrowIfNull(window);

            if (overrideConfig is not null)
            {
                var normalized = overrideConfig.Normalize();
                var isDark = ResolveDarkMode(normalized);
                ApplyThemeDictionary(window.Resources, normalized.IsFluent);
                ApplySemanticBrushes(window.Resources, isDark, normalized.IsFluent);
                if (window is Window customWin)
                    AttachWindowBackdrop(customWin, normalized, isDark);
                return;
            }

            if (Application.Current is { } app)
            {
                if (!app.Resources.Contains(TextPrimaryBrushKey))
                    Initialize(app, _activeConfig);
                else
                {
                    app.Resources[CjkOpticalOffsetKey] = _activeConfig.IsFluent
                        ? new Thickness(0, 0, 0, 1)
                        : new Thickness(0);
                }

                if (window is Window appWin)
                    AttachWindowBackdrop(appWin, _activeConfig, IsDarkMode);
                return;
            }

            if (!window.Resources.Contains(TextPrimaryBrushKey))
            {
                var cfg = _activeConfig;
                var isDark = ResolveDarkMode(cfg);
                ApplyThemeDictionary(window.Resources, cfg.IsFluent);
                ApplySemanticBrushes(window.Resources, isDark, cfg.IsFluent);
            }

            if (window is Window standaloneWin)
                AttachWindowBackdrop(standaloneWin, _activeConfig, ResolveDarkMode(_activeConfig));
        }

        public static void Shutdown()
        {
            if (_prefHandler is not null)
            {
                SystemEvents.UserPreferenceChanged -= _prefHandler;
                _prefHandler = null;
            }
            _hookedApp = null;
        }

        public static ThemeMode ResolveWpfThemeMode(ThemeConfig config)
        {
            if (!config.IsFluent)
                return ThemeMode.None;

            return config.ColorMode switch
            {
                ThemeConfig.ColorLight => ThemeMode.Light,
                ThemeConfig.ColorDark => ThemeMode.Dark,
                _ => ThemeMode.System,
            };
        }

        public static bool ResolveDarkMode(ThemeConfig config)
        {
            if (!config.IsFluent)
                return false;

            return config.ColorMode switch
            {
                ThemeConfig.ColorDark => true,
                ThemeConfig.ColorLight => false,
                _ => DetectSystemDarkMode(),
            };
        }

        public static bool DetectSystemDarkMode()
        {
            try
            {
                if (SystemParameters.HighContrast)
                {
                    var bg = SystemColors.WindowColor;
                    var luminance = (0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B);
                    return luminance < 128.0;
                }

                const string personalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                var val = Registry.GetValue(personalizeKey, "AppsUseLightTheme", 1);
                return val is int intVal && intVal == 0;
            }
            catch
            {
                return false;
            }
        }

        public static void ApplySemanticBrushes(ResourceDictionary resources, bool isDark, bool isFluent = true)
        {
            ArgumentNullException.ThrowIfNull(resources);
            if (!isFluent) isDark = false;

            Set(resources, TextPrimaryBrushKey, isDark ? "#FFD2D5DC" : (isFluent ? "#FF1E2229" : "#FF1A1A1A"));
            Set(resources, TextSecondaryBrushKey, isDark ? "#FF9DA3AF" : (isFluent ? "#FF5B616D" : "#FF555555"));
            Set(resources, TextMutedBrushKey, isDark ? "#FF7A808C" : (isFluent ? "#FF828894" : "#FF888888"));

            if (isFluent)
            {
                Set(resources, WindowCanvasBrushKey, isDark ? "#FF26282E" : "#FFECEFF4");
                Set(resources, SurfaceCardBrushKey, isDark ? "#FF30333A" : "#FFF8F9FB");
                Set(resources, SurfaceSubtleBrushKey, isDark ? "#FF2B2D34" : "#FFF2F4F8");
                Set(resources, BorderBrushKey, isDark ? "#FF454954" : "#FFD0D5DF");
                Set(resources, CardBorderBrushKey, isDark ? "#FF3E424C" : "#FFD8DCE5");
                Set(resources, GridLineBrushKey, isDark ? "#12FFFFFF" : "#0D000000");
                Set(resources, SplitterBrushKey, isDark ? "#FF40444E" : "#FFD0D5DF");
                Set(resources, AccentBrushKey, isDark ? "#FF527FA8" : "#FF1767B2");
                Set(resources, AccentHoverBrushKey, isDark ? "#FF618EB8" : "#FF2375C0");
                Set(resources, AccentPressedBrushKey, isDark ? "#FF466F96" : "#FF125696");
                Set(resources, AccentFgBrushKey, isDark ? "#FFE6EAF0" : "#FFF8F9FB");
                Set(resources, FocusAccentLineBrushKey, isDark ? "#FF6D9EC4" : "#FF1767B2");
                Set(resources, SelectedAccentPillBrushKey, isDark ? "#FF6D9EC4" : "#FF1767B2");
                Set(resources, BadgeBgBrushKey, isDark ? "#FF363942" : "#FFE4E8F0");
                Set(resources, BadgeBorderBrushKey, isDark ? "#FF484C58" : "#FFD2D7E2");
                Set(resources, ToolbarControlBgBrushKey, isDark ? "#FF363941" : "#FFFBFBFD");
                Set(resources, ToolbarControlHoverBrushKey, isDark ? "#FF41454F" : "#FFEEF1F6");
                Set(resources, MenuItemHoverBrushKey, isDark ? "#FF495262" : "#FFDFE6F0");
                Set(resources, GridRowHoverBrushKey, isDark ? "#0DFFFFFF" : "#09000000");

                // Normal selection = Win11 slate; 400ms armed / multi-select = muted steel-blue + primary text.
                Set(resources, SelectedRowBrushKey, isDark ? "#FF464D5B" : "#FFE1E5EE");
                Set(resources, ArmedRowBrushKey, isDark ? "#FF314B66" : "#FFD6E6F7");
                Set(resources, ArmedTextBrushKey, isDark ? "#FFDCE2EC" : "#FF1E2229");
            }
            else
            {
                // Classic Legacy palette matching 7c8805f exactly.
                Set(resources, WindowCanvasBrushKey, "#FFFFFFFF");
                Set(resources, SurfaceCardBrushKey, "#FFFFFFFF");
                Set(resources, SurfaceSubtleBrushKey, "#FFF6F7F9");
                Set(resources, BorderBrushKey, "#FFC8C8C8");
                Set(resources, CardBorderBrushKey, "#FFC8C8C8");
                Set(resources, GridLineBrushKey, "#FFC8C8C8");
                Set(resources, SplitterBrushKey, "#FFC8C8C8");
                Set(resources, AccentBrushKey, "#FF0078D7");
                Set(resources, AccentHoverBrushKey, "#FF106EBE");
                Set(resources, AccentPressedBrushKey, "#FF005A9E");
                Set(resources, AccentFgBrushKey, "#FFFFFFFF");
                Set(resources, FocusAccentLineBrushKey, "#FF0078D7");
                Set(resources, SelectedAccentPillBrushKey, "#FF0078D7");
                Set(resources, BadgeBgBrushKey, "#00FFFFFF");
                Set(resources, BadgeBorderBrushKey, "#00FFFFFF");
                Set(resources, ToolbarControlBgBrushKey, "#FFFFFFFF");
                Set(resources, ToolbarControlHoverBrushKey, "#FFF0F0F0");
                Set(resources, MenuItemHoverBrushKey, "#FFE6E6E6");
                Set(resources, GridRowHoverBrushKey, "#08000000");

                Set(resources, SelectedRowBrushKey, "#FFE6E6E6");
                Set(resources, ArmedRowBrushKey, "#FF2F6FD0");
                Set(resources, ArmedTextBrushKey, "#FFFFFFFF");
            }

            Set(resources, ScrollTrackBrushKey, isFluent ? "#00FFFFFF" : (isDark ? "#1AFFFFFF" : "#12000000"));
            Set(resources, ScrollThumbBrushKey, isDark ? "#8BFFFFFF" : (isFluent ? "#72000000" : "#60000000"));

            Set(resources, WarningBgBrushKey, isDark ? "#FF403728" : (isFluent ? "#FFFAF1DF" : "#FFFFF4E5"));
            Set(resources, WarningBorderBrushKey, isDark ? "#FF6E5D3D" : (isFluent ? "#FFDFC186" : "#FFE5B870"));
            Set(resources, WarningFgBrushKey, isDark ? "#FFDCC496" : (isFluent ? "#FF66440A" : "#FF663C00"));
            Set(resources, InfoBgBrushKey, isDark ? "#FF2A394A" : (isFluent ? "#FFE8F0FA" : "#FFEFF6FF"));
            Set(resources, InfoBorderBrushKey, isDark ? "#FF466280" : (isFluent ? "#FFA6C4E6" : "#FF93C5FD"));
            Set(resources, InfoFgBrushKey, isDark ? "#FFB4CAE0" : (isFluent ? "#FF1F426E" : "#FF1E3A8A"));
            Set(resources, ErrorTextBrushKey, isDark ? "#FFD4827D" : (isFluent ? "#FFC93B32" : "#FFD93025"));
            Set(resources, SuccessTextBrushKey, isDark ? "#FF74B38A" : (isFluent ? "#FF267342" : "#FF1E7A1E"));
            Set(resources, LogErrorBrushKey, isDark ? "#FFD4827D" : (isFluent ? "#FFB8322B" : "#FFC62828"));
            Set(resources, LogEndBrushKey, isDark ? "#FF74B38A" : (isFluent ? "#FF2D7A49" : "#FF2E7D32"));

            Set(resources, MissingRowBrushKey, isDark ? "#FF2B2D33" : (isFluent ? "#FFE6E9EF" : "#FFECECEC"));
            Set(resources, InstalledRowBrushKey, isDark ? "#FF2B4535" : (isFluent ? "#FFDCEFE0" : "#FFD9F2D9"));
            Set(resources, FailedRowBrushKey, isDark ? "#FF523338" : (isFluent ? "#FFF5DCDC" : "#FFFFD9D9"));
            Set(resources, InstallWaitingRowBrushKey, isDark ? "#FF2F4257" : (isFluent ? "#FFC8DCF0" : "#FFB4D2F0"));
            Set(resources, InstallActiveRowBrushKey, isDark ? "#FF365370" : (isFluent ? "#FF9CBCE2" : "#FF7FA9DC"));
            Set(resources, UninstallWaitingRowBrushKey, isDark ? "#FF4B422D" : (isFluent ? "#FFF5E1A4" : "#FFFFDD85"));
            Set(resources, UninstallActiveRowBrushKey, isDark ? "#FF5E5030" : (isFluent ? "#FFE6C167" : "#FFEDB93F"));
            Set(resources, PausedRowBrushKey, isDark ? "#FF3A3C42" : (isFluent ? "#FFD8DBE2" : "#FFD0D0D0"));
            Set(resources, TabInactiveBgBrushKey, isDark ? "#FF2D3037" : (isFluent ? "#FFE7EAF0" : "#FFF0F0F0"));
            Set(resources, TabSelectedBgBrushKey, isDark ? "#FF3D414A" : (isFluent ? "#FFF8F9FB" : "#FFFFFFFF"));

            Set(resources, JumpBarBgBrushKey, isDark ? "#FF2A2C33" : (isFluent ? "#FFF2F4F8" : "#FFFAFAFC"));
            Set(resources, JumpBarBorderBrushKey, isDark ? "#FF424650" : (isFluent ? "#FFD8DCE5" : "#FFE2E2E2"));
            Set(resources, JumpBarFgBrushKey, isDark ? "#FFC8CDD6" : (isFluent ? "#FF2D3542" : "#FF2D3748"));
            Set(resources, JumpBarHoverBrushKey, isDark ? "#FF3D424E" : (isFluent ? "#FFE2E7F0" : "#FFE2E8F0"));
            Set(resources, JumpBarPressedBrushKey, isDark ? "#FF4B5260" : (isFluent ? "#FFD0D7E5" : "#FFCBD5E1"));
            Set(resources, JumpBarDisabledFgBrushKey, isDark ? "#FF6D7380" : (isFluent ? "#FFA8AEBA" : "#FFB8B8C0"));

            Set(resources, MenuIconNormalBrushKey, isDark ? "#FF96A2B4" : (isFluent ? "#FF5E6A7D" : "#FF64748B"));
            Set(resources, MenuIconDisabledBrushKey, isDark ? "#FF656B76" : (isFluent ? "#FFA8AEBA" : "#FFB0B0B8"));

            resources[CjkOpticalOffsetKey] = isFluent ? new Thickness(0, 0, 0, 1) : new Thickness(0);
        }

        internal static void ApplyThemeDictionary(ResourceDictionary resources, bool isFluent)
        {
            ArgumentNullException.ThrowIfNull(resources);

            for (var i = resources.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                if (resources.MergedDictionaries[i].Contains(ThemeDictMarkerKey))
                    resources.MergedDictionaries.RemoveAt(i);
            }

            _ = PackUriHelper.UriSchemePack;
            var asmName = typeof(AppTheme).Assembly.GetName().Name;
            var fileName = isFluent ? "Theme.Fluent.xaml" : "Theme.Legacy.xaml";
            var uri = new Uri($"/{asmName};component/Themes/{fileName}", UriKind.Relative);
            if (Application.LoadComponent(uri) is ResourceDictionary dict)
            {
                dict[ThemeDictMarkerKey] = true;
                resources.MergedDictionaries.Add(dict);
            }
        }

        private static readonly DependencyProperty PendingBackdropConfigProperty =
            DependencyProperty.RegisterAttached("PendingBackdropConfig", typeof((ThemeConfig Config, bool IsDark)?), typeof(AppTheme));

        private static readonly DependencyProperty BackdropHookedProperty =
            DependencyProperty.RegisterAttached("BackdropHooked", typeof(bool), typeof(AppTheme));

        private static void AttachWindowBackdrop(Window window, ThemeConfig config, bool isDark)
        {
            window.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, TextPrimaryBrushKey);
            if (config.IsFluent)
            {
                window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, WindowCanvasBrushKey);
                window.FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
            }
            else
            {
                window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, SurfaceCardBrushKey);
            }

            if (PresentationSource.FromVisual(window) is HwndSource)
            {
                window.ClearValue(PendingBackdropConfigProperty);
                ApplyWindowChromeBackdrop(window, config, isDark);
                return;
            }

            window.SetValue(PendingBackdropConfigProperty, ((ThemeConfig Config, bool IsDark)?)(config, isDark));
            if ((bool)window.GetValue(BackdropHookedProperty))
                return;

            window.SetValue(BackdropHookedProperty, true);
            window.SourceInitialized += OnWindowSourceInitialized;
        }

        private static void OnWindowSourceInitialized(object? sender, EventArgs args)
        {
            if (sender is not Window win) return;
            win.SourceInitialized -= OnWindowSourceInitialized;
            win.ClearValue(BackdropHookedProperty);
            var pending = ((ThemeConfig Config, bool IsDark)?)win.GetValue(PendingBackdropConfigProperty);
            win.ClearValue(PendingBackdropConfigProperty);
            if (pending is { } state)
                ApplyWindowChromeBackdrop(win, state.Config, state.IsDark);
            else
                ApplyWindowChromeBackdrop(win, _activeConfig, IsDarkMode);
        }

        private static void ApplyWindowChromeBackdrop(Window window)
            => ApplyWindowChromeBackdrop(window, _activeConfig, IsDarkMode);

        private static void ApplyWindowChromeBackdrop(Window window, ThemeConfig config, bool isDark)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            var darkAttr = isDark ? 1 : 0;
            if (NativeDwm.DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref darkAttr, sizeof(int)) != 0)
                _ = NativeDwm.DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkModeFallback19, ref darkAttr, sizeof(int));

            if (!config.IsFluent || !config.MicaEnabled || !IsMicaSupportedOs())
            {
                var noneBackdrop = DwmsbtNone;
                _ = NativeDwm.DwmSetWindowAttribute(hwnd, DwmSystemBackdropType, ref noneBackdrop, sizeof(int));
                var bgColor = isDark
                    ? Color.FromRgb(0x26, 0x28, 0x2E)
                    : (config.IsFluent ? Color.FromRgb(0xEC, 0xEF, 0xF4) : Color.FromRgb(0xFF, 0xFF, 0xFF));
                var fgColor = isDark
                    ? Color.FromRgb(0xD2, 0xD5, 0xDC)
                    : (config.IsFluent ? Color.FromRgb(0x1E, 0x22, 0x29) : Color.FromRgb(0x1A, 0x1A, 0x1A));
                if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                    target.BackgroundColor = bgColor;
                ApplyCaptionColors(hwnd, config.IsFluent ? ToColorRef(bgColor) : DwmColorDefault, config.IsFluent ? ToColorRef(fgColor) : DwmColorDefault);
                window.SetResourceReference(
                    System.Windows.Controls.Control.BackgroundProperty,
                    config.IsFluent ? WindowCanvasBrushKey : SurfaceCardBrushKey);
                return;
            }

            var micaApplied = false;
            try
            {
                if (NativeDwm.DwmIsCompositionEnabled(out var compositionEnabled) == 0 && compositionEnabled)
                {
                    var margins = new NativeDwm.Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    _ = NativeDwm.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                    var backdrop = DwmsbtMainWindow;
                    var hr = NativeDwm.DwmSetWindowAttribute(hwnd, DwmSystemBackdropType, ref backdrop, sizeof(int));
                    if (hr == 0 && HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                    {
                        target.BackgroundColor = Colors.Transparent;
                        window.Background = Brushes.Transparent;
                        micaApplied = true;
                    }
                }
            }
            catch
            {
                micaApplied = false;
            }

            if (micaApplied)
            {
                ApplyCaptionColors(hwnd, DwmColorDefault, DwmColorDefault);
            }
            else
            {
                var bgColor = isDark ? Color.FromRgb(0x26, 0x28, 0x2E) : Color.FromRgb(0xEC, 0xEF, 0xF4);
                var fgColor = isDark ? Color.FromRgb(0xD2, 0xD5, 0xDC) : Color.FromRgb(0x1E, 0x22, 0x29);
                ApplyCaptionColors(hwnd, ToColorRef(bgColor), ToColorRef(fgColor));
                window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, WindowCanvasBrushKey);
            }
        }

        private static void ApplyCaptionColors(IntPtr hwnd, int captionColorRef, int textColorRef)
        {
            if (!IsCaptionColorSupportedOs())
                return;

            _ = NativeDwm.DwmSetWindowAttribute(hwnd, DwmCaptionColor, ref captionColorRef, sizeof(int));
            _ = NativeDwm.DwmSetWindowAttribute(hwnd, DwmTextColor, ref textColorRef, sizeof(int));
        }

        private static int ToColorRef(Color color)
            => color.R | (color.G << 8) | (color.B << 16);

        private static bool IsCaptionColorSupportedOs()
        {
            var version = Environment.OSVersion.Version;
            return version.Major > 10 || (version.Major == 10 && version.Build >= 22000);
        }

        private static bool IsMicaSupportedOs()
        {
            var version = Environment.OSVersion.Version;
            return version.Major > 10 || (version.Major == 10 && version.Build >= 22621);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SolidColorBrush> s_frozenBrushCache =
            new(StringComparer.Ordinal);

        internal static SolidColorBrush FrozenBrush(string hex)
        {
            return s_frozenBrushCache.GetOrAdd(hex, static h =>
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h));
                brush.Freeze();
                return brush;
            });
        }

        internal static SolidColorBrush ResolveThemeBrush(string key)
        {
            var isFluent = IsFluent;
            var isDark = isFluent && IsDarkMode;
            var hex = key switch
            {
                TextPrimaryBrushKey => isDark ? "#FFD2D5DC" : (isFluent ? "#FF1E2229" : "#FF1A1A1A"),
                TextMutedBrushKey => isDark ? "#FF7A808C" : (isFluent ? "#FF828894" : "#FF888888"),
                SurfaceCardBrushKey => isFluent ? (isDark ? "#FF30333A" : "#FFF8F9FB") : "#FFFFFFFF",
                ToolbarControlHoverBrushKey => isFluent ? (isDark ? "#FF41454F" : "#FFEEF1F6") : "#FFF0F0F0",
                MenuItemHoverBrushKey => isFluent ? (isDark ? "#FF495262" : "#FFDFE6F0") : "#FFE6E6E6",
                BorderBrushKey => isFluent ? (isDark ? "#FF454954" : "#FFD0D5DF") : "#FFC8C8C8",
                MissingRowBrushKey => isDark ? "#FF2B2D33" : (isFluent ? "#FFE6E9EF" : "#FFECECEC"),
                ArmedRowBrushKey => isFluent ? (isDark ? "#FF314B66" : "#FFD6E6F7") : "#FF2F6FD0",
                ArmedTextBrushKey => isFluent ? (isDark ? "#FFDCE2EC" : "#FF1E2229") : "#FFFFFFFF",
                InstalledRowBrushKey => isDark ? "#FF2B4535" : (isFluent ? "#FFDCEFE0" : "#FFD9F2D9"),
                FailedRowBrushKey => isDark ? "#FF523338" : (isFluent ? "#FFF5DCDC" : "#FFFFD9D9"),
                InstallWaitingRowBrushKey => isDark ? "#FF2F4257" : (isFluent ? "#FFC8DCF0" : "#FFB4D2F0"),
                InstallActiveRowBrushKey => isDark ? "#FF365370" : (isFluent ? "#FF9CBCE2" : "#FF7FA9DC"),
                UninstallWaitingRowBrushKey => isDark ? "#FF4B422D" : (isFluent ? "#FFF5E1A4" : "#FFFFDD85"),
                UninstallActiveRowBrushKey => isDark ? "#FF5E5030" : (isFluent ? "#FFE6C167" : "#FFEDB93F"),
                PausedRowBrushKey => isDark ? "#FF3A3C42" : (isFluent ? "#FFD8DBE2" : "#FFD0D0D0"),
                ErrorTextBrushKey => isDark ? "#FFD4827D" : (isFluent ? "#FFC93B32" : "#FFD93025"),
                _ => "#00FFFFFF",
            };
            return FrozenBrush(hex);
        }

        public static ImageSource? LoadLargeAppIcon(Assembly? assembly, int minLargePx = 64)
        {
            var asmName = (assembly ?? typeof(AppTheme).Assembly).GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName)) return null;
            try
            {
                _ = PackUriHelper.UriSchemePack;
                var uri = new Uri($"pack://application:,,,/{asmName};component/app.ico", UriKind.Absolute);
                var info = Application.GetResourceStream(uri);
                if (info?.Stream is null) return null;
                using var stream = info.Stream;
                var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var large = decoder.Frames
                    .Where(f => f.PixelWidth >= minLargePx && f.PixelHeight >= minLargePx)
                    .OrderByDescending(f => f.PixelWidth)
                    .FirstOrDefault()
                    ?? decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
                large?.Freeze();
                return large;
            }
            catch
            {
                return null;
            }
        }

        private static void Set(ResourceDictionary resources, string key, string hex)
            => resources[key] = FrozenBrush(hex);

        private static class NativeDwm
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct Margins
            {
                public int Left;
                public int Right;
                public int Top;
                public int Bottom;
            }

            [DllImport("dwmapi.dll")]
            public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

            [DllImport("dwmapi.dll")]
            public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

            [DllImport("dwmapi.dll")]
            public static extern int DwmIsCompositionEnabled(out bool pfEnabled);
        }
    }
}

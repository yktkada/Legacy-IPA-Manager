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


#if IDEVICEINDEX
namespace IdeviceIndex
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Views
#elif IDEVICEWEB
namespace IdeviceWeb.Views
#elif IDEVICEUPDATER
namespace IdeviceUpdater.Views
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
        internal static (long LoadDictUs, long BrushesUs) LastInitBreakdown { get; private set; }
        internal static long LastApplyLiveUs { get; private set; }

        public static void Initialize(Application app, ThemeConfig? config = null)
        {
            ArgumentNullException.ThrowIfNull(app);

            _activeConfig = (config ?? ThemeConfig.Default).Normalize();
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = _activeConfig.IsFluent && _activeConfig.ClickSpringEnabled;

            // 暗色与亮色均由 Theme.Fluent.xaml 与语义画刷自包含（不设置 app.ThemeMode，避免启动期加载 ~1.5 MB PresentationFramework.Fluent 字典）。
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var isDark = ResolveDarkMode(_activeConfig);
            _currentDark = isDark;
            ApplyThemeDictionary(app.Resources, _activeConfig.IsFluent);
            var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            ApplySemanticBrushes(app.Resources, isDark, _activeConfig.IsFluent);
            var t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            LastInitBreakdown = (
                (long)Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(t1, t2).TotalMicroseconds),
                (long)Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(t2, t3).TotalMicroseconds));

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
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();

            var normalized = config.Normalize();
            _activeConfig = normalized;
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = normalized.IsFluent && normalized.ClickSpringEnabled;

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
            LastApplyLiveUs = (long)Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(t0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMicroseconds);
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
            var asmName = typeof(IdeviceShared.ThemeEffects).Assembly.GetName().Name;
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

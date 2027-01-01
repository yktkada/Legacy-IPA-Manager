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
        bool ClickSpringEnabled,
        double FontSize = ThemeConfig.DefaultFontSize)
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
        public const string FontSizeKey = "Ui.FontSize";
        public const double DefaultFontSize = 12.0;
        public const double MinFontSize = 10.0;
        public const double MaxFontSize = 16.0;

        public static ThemeConfig Default { get; } = new(StyleFluent, ColorSystem, MicaEnabled: true, ClickSpringEnabled: false, DefaultFontSize);

        /// <summary>Fluent 为唯一主题；保留属性仅为兼容既有调用方，恒为 true。</summary>
        public bool IsFluent => true;

        public ThemeConfig Normalize()
        {
            var normalizedStyle = NormalizeStyle(Style);
            var normalizedColor = NormalizeColorMode(ColorMode);
            var normalizedFontSize = NormalizeFontSize(FontSize);
            return new ThemeConfig(normalizedStyle, normalizedColor, MicaEnabled, ClickSpringEnabled, normalizedFontSize);
        }

        public static double NormalizeFontSize(double raw)
        {
            if (!double.IsFinite(raw)) return DefaultFontSize;
            var clamped = Math.Clamp(raw, MinFontSize, MaxFontSize);
            return Math.Round(clamped * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        }

        public static double ParseFontSize(string? raw, double fallback = DefaultFontSize)
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0) return NormalizeFontSize(fallback);
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
                return NormalizeFontSize(parsed);
            return NormalizeFontSize(fallback);
        }

        /// <summary>
        /// 严格解析用户输入的字号：必须是有限值且落在 [<see cref="MinFontSize"/>, <see cref="MaxFontSize"/>] 内；
        /// 成功输出按 0.5 步长规范化的值，失败输出 <see cref="DefaultFontSize"/> 并返回 false（NaN/Infinity 一律拒绝）。
        /// </summary>
        public static bool TryParseFontSize(string? raw, out double value)
        {
            value = DefaultFontSize;
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0) return false;
            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
                return false;
            if (!double.IsFinite(parsed) || parsed < MinFontSize || parsed > MaxFontSize)
                return false;
            value = NormalizeFontSize(parsed);
            return true;
        }

        public static string FormatFontSize(double value)
            => NormalizeFontSize(value).ToString("0.#", CultureInfo.InvariantCulture);

        public static double ClampFontSizeForRowHeight(double fontSize, double rowHeight)
        {
            var normalized = NormalizeFontSize(fontSize);
            if (!double.IsFinite(rowHeight) || rowHeight <= 0) return normalized;
            var maxFit = Math.Floor(((rowHeight - 2.0) / 1.32) * 2.0) / 2.0;
            return Math.Min(normalized, Math.Max(9.0, maxFit));
        }

        /// <summary>Legacy 主题已删除：任何 historical 值（含 "legacy"/"classic"/空/未知）静默迁移为 Fluent。</summary>
        public static string NormalizeStyle(string? raw)
        {
            _ = raw;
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
    /// Fluent theme coordinator (Light/Dark/System, Win11 Mica backdrop, and shared semantic brush keys)
    /// for both IdeviceGui and IdeviceIndex.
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
        public const string ControlPressedBrushKey = "Theme_ControlPressedBrush";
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
        public const string FontSizeResourceKey = "Theme_FontSize";
        public const string GridFontSizeResourceKey = "Theme_GridFontSize";

        private const string ThemeDictMarkerKey = "__IdeviceThemeDictionaryMarker";
        internal const string ThemeDeferredMarkerKey = "__IdeviceThemeDeferredDictionaryMarker";
        private const string FluentCoreOnlyKey = "Theme_FluentComboBoxTemplate";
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
        public static bool IsFluent => true;
        public static bool ClickSpringEnabled => _activeConfig.ClickSpringEnabled;
        public static bool IsDarkMode => _currentDark ?? ResolveDarkMode(_activeConfig);
        internal static (long LoadDictUs, long BrushesUs) LastInitBreakdown { get; private set; }
        internal static long LastApplyLiveUs { get; private set; }
        internal static long LastDeferredMergeUs { get; private set; }

        public static void Initialize(Application app, ThemeConfig? config = null)
        {
            ArgumentNullException.ThrowIfNull(app);

            _activeConfig = (config ?? ThemeConfig.Default).Normalize();
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = _activeConfig.ClickSpringEnabled;

            // 暗色与亮色均由 Theme.Fluent.xaml 与语义画刷自包含（不设置 app.ThemeMode，避免启动期加载 ~1.5 MB PresentationFramework.Fluent 字典）。
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var isDark = ResolveDarkMode(_activeConfig);
            _currentDark = isDark;
            ApplyThemeDictionary(app.Resources);
            var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            ApplySemanticBrushes(app.Resources, isDark);
            ApplyFontSizeResources(app.Resources, _activeConfig.FontSize, gridRowHeight: null);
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
                    ApplySemanticBrushes(targetApp.Resources, nextDark);
                    foreach (Window win in targetApp.Windows)
                        ApplyWindowChromeBackdrop(win);
                    ThemeChanged?.Invoke();
                });
            };
            SystemEvents.UserPreferenceChanged += _prefHandler;
        }

        internal static event Action? ThemeChanged;

        /// <summary>Applies theme style, color mode, Mica backdrop, and semantic brushes immediately to all open windows. Returns false when unchanged.</summary>
        public static bool ApplyLive(Application app, ThemeConfig config)
        {
            ArgumentNullException.ThrowIfNull(app);
            return ApplyLiveCore(app.Resources, app.Windows, config);
        }

        /// <summary>实时主题应用核心（HD-12：无变化早退；有变化时换字典、重算画刷、逐窗重设背景并广播 ThemeChanged）。</summary>
        internal static bool ApplyLiveCore(ResourceDictionary resources, System.Collections.IEnumerable windows, ThemeConfig config)
        {
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(windows);
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var normalized = config.Normalize();

            // HD-12：无变化早退，跳过字典重挂、语义画刷重算、逐窗背景重设与 ThemeChanged 广播。
            if (!ApplyLiveThemeState(resources, normalized))
            {
                LastApplyLiveUs = ElapsedUs(t0, System.Diagnostics.Stopwatch.GetTimestamp());
                return false;
            }

            var isDark = _currentDark ?? ResolveDarkMode(normalized);
            foreach (var item in windows)
            {
                if (item is not Window win) continue;
                AttachWindowBackdrop(win, normalized, isDark);
            }

            ThemeChanged?.Invoke();
            LastApplyLiveUs = ElapsedUs(t0, System.Diagnostics.Stopwatch.GetTimestamp());
            return true;
        }

        /// <summary>
        /// 应用一次实时主题状态到指定资源字典（不触碰窗口与 ThemeChanged 广播）。
        /// 当规则（Style/ColorMode/Mica/ClickSpring）、解析后的 isDark 与当前一致且对应主题字典已挂载时直接早退并返回 false。
        /// </summary>
        internal static bool ApplyLiveThemeState(ResourceDictionary resources, ThemeConfig config)
        {
            ArgumentNullException.ThrowIfNull(resources);
            var normalized = config.Normalize();
            var isDark = ResolveDarkMode(normalized);
            var previous = _activeConfig;
            if (normalized == previous && _currentDark == isDark && HasThemeDictionary(resources))
                return false;

            // APP-TH-P3-01：仅 Mica/ClickSpring 变化（颜色模式、解析后的明暗与已挂载字典均未变）时
            // 无需重解析核心/延迟主题 BAML 与重算语义画刷，只更新全局效果开关并交由调用方重设窗口背景。
            var visualThemeUnchanged = string.Equals(normalized.ColorMode, previous.ColorMode, StringComparison.Ordinal)
                && _currentDark == isDark
                && HasThemeDictionary(resources);

            _activeConfig = normalized;
            IdeviceShared.ThemeEffects.IsGlobalClickSpringEnabled = normalized.ClickSpringEnabled;
            _currentDark = isDark;

            if (visualThemeUnchanged)
            {
                if (Math.Abs(normalized.FontSize - previous.FontSize) > 0.001)
                    ApplyFontSizeResources(resources, normalized.FontSize, gridRowHeight: null);
                return true;
            }

            ApplyThemeDictionary(resources);
            EnsureDeferredThemeMerged(resources);
            ApplySemanticBrushes(resources, isDark);
            ApplyFontSizeResources(resources, normalized.FontSize, gridRowHeight: null);
            return true;
        }

        public static void ApplyFontSizeResources(ResourceDictionary resources, double fontSize, double? gridRowHeight = null)
        {
            ArgumentNullException.ThrowIfNull(resources);
            var normalized = ThemeConfig.NormalizeFontSize(fontSize);
            resources[FontSizeResourceKey] = normalized;
            resources[GridFontSizeResourceKey] = gridRowHeight.HasValue
                ? ThemeConfig.ClampFontSizeForRowHeight(normalized, gridRowHeight.Value)
                : normalized;
        }

        private static bool HasThemeDictionary(ResourceDictionary resources)
        {
            for (var i = resources.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var dict = resources.MergedDictionaries[i];
                if (dict.Contains(ThemeDictMarkerKey) && dict.Contains(FluentCoreOnlyKey))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 按需、幂等地并入 Fluent 延迟主题字典（仅设置窗口/对话框/滑块/单选框/密码框等首屏外控件使用）。
        /// 重复调用不会产生重复字典。
        /// </summary>
        internal static void EnsureDeferredThemeMerged(ResourceDictionary resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            MergeDeferredTheme(resources);
        }

        private static void MergeDeferredTheme(ResourceDictionary resources)
        {
            ArgumentNullException.ThrowIfNull(resources);
            for (var i = resources.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                if (resources.MergedDictionaries[i].Contains(ThemeDeferredMarkerKey))
                    return;
            }

            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var dict = LoadDeferredThemeDictionary();
            if (dict is null)
                return;

            resources.MergedDictionaries.Add(dict);
            LastDeferredMergeUs = ElapsedUs(t0, System.Diagnostics.Stopwatch.GetTimestamp());
            LogPerfPhase("B1-ThemeLazyMerge", $"elapsed_us={LastDeferredMergeUs}");
        }

        internal static void EnsureDeferredThemeMerged(FrameworkElement window)
        {
            ArgumentNullException.ThrowIfNull(window);
            EnsureDeferredThemeMerged(Application.Current?.Resources ?? window.Resources);
        }

        private static ResourceDictionary? LoadDeferredThemeDictionary()
        {
            _ = PackUriHelper.UriSchemePack;
            var asmName = typeof(IdeviceShared.ThemeEffects).Assembly.GetName().Name;
            var uri = new Uri($"/{asmName};component/Themes/Theme.Fluent.Deferred.xaml", UriKind.Relative);
            if (Application.LoadComponent(uri) is ResourceDictionary dict)
            {
                dict[ThemeDeferredMarkerKey] = true;
                return dict;
            }
            return null;
        }

        private static long ElapsedUs(long startTimestamp, long endTimestamp) =>
            (long)Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalMicroseconds);

        private static void LogPerfPhase(string category, string fields)
        {
#if !IDEVICEINDEX && !CYDOWNLOADREFRESH && !IDEVICEWEB && !IDEVICEUPDATER
            IdeviceGui.Services.PerfProbeLog.WritePhase(category, fields);
#endif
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
                ApplyThemeDictionary(window.Resources);
                MergeDeferredTheme(window.Resources);
                ApplySemanticBrushes(window.Resources, isDark);
                ApplyFontSizeResources(window.Resources, normalized.FontSize, gridRowHeight: null);
                if (window is Window customWin)
                    AttachWindowBackdrop(customWin, normalized, isDark);
                return;
            }

            if (Application.Current is { } app)
            {
                if (!app.Resources.Contains(TextPrimaryBrushKey))
                    Initialize(app, _activeConfig);
                else
                    app.Resources[CjkOpticalOffsetKey] = new Thickness(0, 0, 0, 1);

                if (window is Window appWin)
                    AttachWindowBackdrop(appWin, _activeConfig, IsDarkMode);
                return;
            }

            if (!window.Resources.Contains(TextPrimaryBrushKey))
            {
                var cfg = _activeConfig;
                var isDark = ResolveDarkMode(cfg);
                ApplyThemeDictionary(window.Resources);
                MergeDeferredTheme(window.Resources);
                ApplySemanticBrushes(window.Resources, isDark);
                ApplyFontSizeResources(window.Resources, cfg.FontSize, gridRowHeight: null);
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
            _ = isFluent; // 仅保留签名兼容既有调用方；Fluent 是唯一色板。

            Set(resources, TextPrimaryBrushKey, isDark ? "#FFD2D5DC" : "#FF1E2229");
            Set(resources, TextSecondaryBrushKey, isDark ? "#FF9DA3AF" : "#FF5B616D");
            Set(resources, TextMutedBrushKey, isDark ? "#FF7A808C" : "#FF828894");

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
            Set(resources, ToolbarControlHoverBrushKey, isDark ? "#FF3F424A" : "#FFEEEFF2");
            Set(resources, ControlPressedBrushKey, isDark ? "#28000000" : "#1C000000");
            Set(resources, MenuItemHoverBrushKey, isDark ? "#10FFFFFF" : "#0C000000");
            Set(resources, GridRowHoverBrushKey, isDark ? "#10FFFFFF" : "#0C000000");

            // Normal selection = neutral gray (no white hover veil); 400ms armed / multi-select = muted steel-blue + primary text.
            Set(resources, SelectedRowBrushKey, isDark ? "#FF4B4F57" : "#FFDDDFE4");
            Set(resources, ArmedRowBrushKey, isDark ? "#FF314B66" : "#FFD6E6F7");
            Set(resources, ArmedTextBrushKey, isDark ? "#FFDCE2EC" : "#FF1E2229");

            Set(resources, ScrollTrackBrushKey, "#00FFFFFF");
            Set(resources, ScrollThumbBrushKey, isDark ? "#8BFFFFFF" : "#72000000");

            Set(resources, WarningBgBrushKey, isDark ? "#FF403728" : "#FFFAF1DF");
            Set(resources, WarningBorderBrushKey, isDark ? "#FF6E5D3D" : "#FFDFC186");
            Set(resources, WarningFgBrushKey, isDark ? "#FFDCC496" : "#FF66440A");
            Set(resources, InfoBgBrushKey, isDark ? "#FF2A394A" : "#FFE8F0FA");
            Set(resources, InfoBorderBrushKey, isDark ? "#FF466280" : "#FFA6C4E6");
            Set(resources, InfoFgBrushKey, isDark ? "#FFB4CAE0" : "#FF1F426E");
            Set(resources, ErrorTextBrushKey, isDark ? "#FFD4827D" : "#FFC93B32");
            Set(resources, SuccessTextBrushKey, isDark ? "#FF74B38A" : "#FF267342");
            Set(resources, LogErrorBrushKey, isDark ? "#FFD4827D" : "#FFB8322B");
            Set(resources, LogEndBrushKey, isDark ? "#FF74B38A" : "#FF2D7A49");

            Set(resources, MissingRowBrushKey, isDark ? "#FF2B2D33" : "#FFE6E9EF");
            Set(resources, InstalledRowBrushKey, isDark ? "#FF2B4535" : "#FFDCEFE0");
            Set(resources, FailedRowBrushKey, isDark ? "#FF523338" : "#FFF5DCDC");
            Set(resources, InstallWaitingRowBrushKey, isDark ? "#FF2F4257" : "#FFC8DCF0");
            Set(resources, InstallActiveRowBrushKey, isDark ? "#FF365370" : "#FF9CBCE2");
            Set(resources, UninstallWaitingRowBrushKey, isDark ? "#FF4B422D" : "#FFF5E1A4");
            Set(resources, UninstallActiveRowBrushKey, isDark ? "#FF5E5030" : "#FFE6C167");
            Set(resources, PausedRowBrushKey, isDark ? "#FF3A3C42" : "#FFD8DBE2");
            Set(resources, TabInactiveBgBrushKey, isDark ? "#FF2D3037" : "#FFE7EAF0");
            Set(resources, TabSelectedBgBrushKey, isDark ? "#FF363941" : "#FFFBFBFD");

            Set(resources, JumpBarBgBrushKey, isDark ? "#FF2A2C33" : "#FFF2F4F8");
            Set(resources, JumpBarBorderBrushKey, isDark ? "#FF424650" : "#FFD8DCE5");
            Set(resources, JumpBarFgBrushKey, isDark ? "#FFC8CDD6" : "#FF2D3542");
            Set(resources, JumpBarHoverBrushKey, isDark ? "#10FFFFFF" : "#0C000000");
            Set(resources, JumpBarPressedBrushKey, isDark ? "#28000000" : "#1C000000");
            Set(resources, JumpBarDisabledFgBrushKey, isDark ? "#FF6D7380" : "#FFA8AEBA");

            Set(resources, MenuIconNormalBrushKey, isDark ? "#FF96A2B4" : "#FF5E6A7D");
            Set(resources, MenuIconDisabledBrushKey, isDark ? "#FF656B76" : "#FFA8AEBA");

            resources[CjkOpticalOffsetKey] = new Thickness(0, 0, 0, 1);
        }

        internal static void ApplyThemeDictionary(ResourceDictionary resources, bool isFluent = true)
        {
            ArgumentNullException.ThrowIfNull(resources);
            _ = isFluent; // 仅保留签名兼容既有调用方；Legacy 字典已删除。

            for (var i = resources.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var merged = resources.MergedDictionaries[i];
                if (merged.Contains(ThemeDictMarkerKey) || merged.Contains(ThemeDeferredMarkerKey))
                    resources.MergedDictionaries.RemoveAt(i);
            }

            _ = PackUriHelper.UriSchemePack;
            var asmName = typeof(IdeviceShared.ThemeEffects).Assembly.GetName().Name;
            var uri = new Uri($"/{asmName};component/Themes/Theme.Fluent.xaml", UriKind.Relative);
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
            window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, WindowCanvasBrushKey);
            window.FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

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

            if (!config.MicaEnabled || !IsMicaSupportedOs())
            {
                var noneBackdrop = DwmsbtNone;
                _ = NativeDwm.DwmSetWindowAttribute(hwnd, DwmSystemBackdropType, ref noneBackdrop, sizeof(int));
                var bgColor = isDark
                    ? Color.FromRgb(0x26, 0x28, 0x2E)
                    : Color.FromRgb(0xEC, 0xEF, 0xF4);
                var fgColor = isDark
                    ? Color.FromRgb(0xD2, 0xD5, 0xDC)
                    : Color.FromRgb(0x1E, 0x22, 0x29);
                if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                    target.BackgroundColor = bgColor;
                ApplyCaptionColors(hwnd, ToColorRef(bgColor), ToColorRef(fgColor));
                window.SetResourceReference(
                    System.Windows.Controls.Control.BackgroundProperty,
                    WindowCanvasBrushKey);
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
            var isDark = IsDarkMode;
            var hex = key switch
            {
                TextPrimaryBrushKey => isDark ? "#FFD2D5DC" : "#FF1E2229",
                TextMutedBrushKey => isDark ? "#FF7A808C" : "#FF828894",
                SurfaceCardBrushKey => isDark ? "#FF30333A" : "#FFF8F9FB",
                ToolbarControlHoverBrushKey => isDark ? "#FF3F424A" : "#FFEEEFF2",
                MenuItemHoverBrushKey => isDark ? "#10FFFFFF" : "#0C000000",
                BorderBrushKey => isDark ? "#FF454954" : "#FFD0D5DF",
                MissingRowBrushKey => isDark ? "#FF2B2D33" : "#FFE6E9EF",
                ArmedRowBrushKey => isDark ? "#FF314B66" : "#FFD6E6F7",
                ArmedTextBrushKey => isDark ? "#FFDCE2EC" : "#FF1E2229",
                InstalledRowBrushKey => isDark ? "#FF2B4535" : "#FFDCEFE0",
                FailedRowBrushKey => isDark ? "#FF523338" : "#FFF5DCDC",
                InstallWaitingRowBrushKey => isDark ? "#FF2F4257" : "#FFC8DCF0",
                InstallActiveRowBrushKey => isDark ? "#FF365370" : "#FF9CBCE2",
                UninstallWaitingRowBrushKey => isDark ? "#FF4B422D" : "#FFF5E1A4",
                UninstallActiveRowBrushKey => isDark ? "#FF5E5030" : "#FFE6C167",
                PausedRowBrushKey => isDark ? "#FF3A3C42" : "#FFD8DBE2",
                ErrorTextBrushKey => isDark ? "#FFD4827D" : "#FFC93B32",
                SuccessTextBrushKey => isDark ? "#FF74B38A" : "#FF267342",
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

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Microsoft.Win32;

namespace IdeviceGui.Views;

/// <summary>
/// 设置窗口（2026-11-02 用户定，docs/01 §2.4）：七个设置分组，每组一个「恢复默认」，另有只读英文「关于」页；
/// **窗口内即时预览，点「确定 / 应用」才写库**；「取消 / 关窗」回滚到打开窗口时的值。
/// </summary>
internal partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly MainWindow _owner;

    private SettingsDraft _initial;
    private SettingsDraft _draft;
    private bool _loading = true;   // XAML 加载期间 Slider 的 Min/Max 赋值会触发 ValueChanged，先挡住
    private bool _applied;
    private bool _hasAppliedChanges;
    private bool _applying;
    private bool _rootOperationRunning;
    private bool _closed;           // 审查 N4：窗口已关，async void 根操作不要再弹框 / 碰控件
    private bool _dirty;            // 审查 N6：没改过就不要在关窗时"回滚一次"（会白跳一下）
    private long _editVersion;      // 保存期间若用户继续编辑，避免误清 _dirty
    private UpdaterStateSnapshot? _latestUpdateState;
    private readonly AboutSyncCoordinator _aboutSync = new();
    private bool _iconStatsLoaded;
    private bool _iconStatsLoading;
    private readonly System.Windows.Controls.TabItem? _iconsTab;
    private bool _statsLoaded;
    private bool _statsDirty;
    private long _statsRequestVersion;
    private LibraryStatsItem[] _statsItems = [];
    private (long RootId, string Label, string Path)[] _statsRootsMeta = [];
    private readonly ObservableCollection<StatsRootCheckItem> _statsRoots = new();
    private readonly System.Windows.Controls.TabItem? _statsTab;
    private readonly System.Windows.Threading.DispatcherTimer _previewTimer;   // 审查 N8：文本框防抖 300 ms

    private readonly List<(LibrarySortField Field, string Text)> _sortOptions = new()
    {
        (LibrarySortField.AppSize, Strings.Main_Column_AppSize),
        (LibrarySortField.Name, Strings.Main_Column_Name),
        (LibrarySortField.Version, Strings.Main_Column_Version),
        (LibrarySortField.MinOs, Strings.Main_Column_MinOs),
        (LibrarySortField.DeviceFamily, Strings.Main_Column_DeviceFamily),
        (LibrarySortField.BundleId, "BundleId"),
        (LibrarySortField.Arch, Strings.Main_Column_Arch),
        (LibrarySortField.FileSize, Strings.Main_Column_FileSize),
        (LibrarySortField.State, Strings.Main_Column_State),
    };

    private readonly List<(SearchMatchMode Mode, string Text)> _matchOptions = new()
    {
        (SearchMatchMode.Contains, Strings.Main_Search_ModeContains),
        (SearchMatchMode.Prefix, Strings.Main_Search_ModePrefix),
        (SearchMatchMode.Exact, Strings.Main_Search_ModeExact),
    };

    private readonly List<(LibraryBundleDisplayMode Mode, string Text)> _bundleModeOptions = new()
    {
        (LibraryBundleDisplayMode.Collapsed, Strings.Main_Library_BundleModeCollapsed),
        (LibraryBundleDisplayMode.Adjacent, Strings.Main_Library_BundleModeAdjacent),
        (LibraryBundleDisplayMode.Off, Strings.Main_Library_BundleModeOff),
    };

    private readonly ObservableCollection<FieldItem> _fields = new();
    private readonly ObservableCollection<QueueFieldItem> _queueFields = new();
    private readonly List<(SearchField Field, System.Windows.Controls.CheckBox Box)> _scopeBoxes = new();
    private readonly Dictionary<string, bool> _initialColumnVisibility = new(StringComparer.Ordinal);
    private readonly List<(string Key, System.Windows.Controls.CheckBox Box)> _columnBoxes = new();

    public SettingsWindow(MainViewModel vm, MainWindow owner, UpdaterStateSnapshot? initialUpdateState = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        _vm = vm;
        _owner = owner;
        _latestUpdateState = initialUpdateState;
        _aboutSync.SeedRevision(_latestUpdateState?.StateRevision);

        var version = typeof(SettingsWindow).Assembly.GetName().Version;
        AboutVersionText.Text = Strings.Format(
            nameof(Strings.Settings_About_VersionFormat),
            version is null ? "unknown" : version.ToString(3));
        AboutAppIconImage.Source = AppTheme.LoadLargeAppIcon(typeof(SettingsWindow).Assembly);

        // 取消回滚基线 = 当前视图；默认排序/搜索范围显示 = 已保存的默认值（用户 2026-11-08）。
        _initial = vm.CaptureSettings();
        _initial.LogHidden = owner.SettingsLogHidden;
        _initial.LogOverlayWidth = owner.SettingsLogOverlayWidth;
        _draft = vm.CaptureDefaultSettings();
        _draft.LogHidden = _initial.LogHidden;
        _draft.LogOverlayWidth = _initial.LogOverlayWidth;

        BuildStaticChoices();
        BuildColumnChoices();
        FieldsList.ItemsSource = _fields;
        QueueFieldsList.ItemsSource = _queueFields;
        LoadDraftToControls();
        ReloadRoots();
        TroubleshootFullRescanButton.IsEnabled = _vm.IsLibraryInteractive;
        SingleInstanceFallbackWarning.Visibility = (App.UsedSessionSingleInstanceFallback || App.SingleInstanceUnknown)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _loading = false;

        _previewTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            if (!_loading && !_closed) Preview();
        };
        var isStore = MsixRuntime.IsStoreMode;
        AboutUpdateActionsPanel.Visibility = isStore ? Visibility.Collapsed : Visibility.Visible;
        AboutStoreUpdatesText.Visibility = isStore ? Visibility.Visible : Visibility.Collapsed;
        ApplyUpdateStateToUi(_latestUpdateState);
        _iconsTab = FindOwningTabItem(IconDiskStatsText);
        _statsTab = FindOwningTabItem(StatsSummaryText);
        StatsRootsList.ItemsSource = _statsRoots;
        Tabs.SelectionChanged += OnTabsSelectionChanged;
        if (ReferenceEquals(Tabs.SelectedItem, _iconsTab))
            EnsureIconDiskStatsLoaded();
        if (ReferenceEquals(Tabs.SelectedItem, _statsTab))
            EnsureLibraryStatsLoaded();
        Loaded += (_, _) => _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: true);
        Activated += (_, _) => _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: false);
        UpdateFooterState();
    }

    // ── 构建静态选项 ─────────────────────────────────────────────────────────

    private void BuildStaticChoices()
    {
        SortFieldCombo.ItemsSource = _sortOptions.Select(o => o.Text).ToList();
        MatchModeCombo.ItemsSource = _matchOptions.Select(o => o.Text).ToList();
        BundleModeCombo.ItemsSource = _bundleModeOptions.Select(o => o.Text).ToList();

        foreach (var field in Enum.GetValues<SearchField>())
        {
            var box = new System.Windows.Controls.CheckBox
            {
                Content = ScopeName(field),
                Margin = new Thickness(0, 2, 10, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            box.Click += OnAnyChanged;
            _scopeBoxes.Add((field, box));
            ScopePanel.Children.Add(box);
        }
    }

    private void BuildColumnChoices()
    {
        ColumnsPanel.Children.Clear();
        _columnBoxes.Clear();
        _initialColumnVisibility.Clear();
        foreach (var spec in LibraryColumns.Defaults)
        {
            var visible = _owner.IsLibraryColumnVisible(spec.Key) ?? true;
            _initialColumnVisibility[spec.Key] = visible;
            var box = new System.Windows.Controls.CheckBox
            {
                Content = LibraryColumnHeader(spec.Key, spec.Header),
                IsChecked = visible,
                Margin = new Thickness(0, 2, 10, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var key = spec.Key;
            box.Click += (_, _) =>
            {
                if (_loading) return;
                _owner.SetLibraryColumnVisible(key, box.IsChecked == true);
                MarkDirty();
            };
            _columnBoxes.Add((key, box));
            ColumnsPanel.Children.Add(box);
        }
    }

    private void RestoreColumnVisibility()
    {
        foreach (var (key, box) in _columnBoxes)
        {
            var visible = !_initialColumnVisibility.TryGetValue(key, out var value) || value;
            box.IsChecked = visible;
            _owner.SetLibraryColumnVisible(key, visible);
        }
    }

    /// <summary>P2-05：仅在 ApplyAllAsync 整体成功（列可见性 + 全部设置落库）后才更新列可见性基线。</summary>
    private void CommitColumnVisibilityBaseline()
    {
        foreach (var (key, box) in _columnBoxes) _initialColumnVisibility[key] = box.IsChecked == true;
    }

    private static string LibraryColumnHeader(string key, string fallback) => key switch
    {
        LibraryColumns.Installed => Strings.Settings_Library_ColumnInstalled,
        LibraryColumns.Icon => Strings.Main_Column_Icon,
        LibraryColumns.Name => Strings.Main_Column_Name,
        LibraryColumns.Origin => Strings.Main_Column_Origin,
        LibraryColumns.AppSize => Strings.Main_Column_AppSize,
        LibraryColumns.Version => Strings.Main_Column_Version,
        LibraryColumns.MinOs => "iOS",
        LibraryColumns.DeviceFamily => Strings.Main_Column_DeviceFamily,
        LibraryColumns.BundleId => "BundleId",
        LibraryColumns.Arch => Strings.Main_Column_Arch,
        LibraryColumns.FileSize => Strings.Main_Column_FileSize,
        LibraryColumns.State => Strings.Main_Column_State,
        LibraryColumns.FilePath => Strings.Main_Column_FilePath,
        _ => fallback,
    };

    private static string ScopeName(SearchField field) => field switch
    {
        SearchField.Name => Strings.Main_Column_Name,
        SearchField.BundleId => "BundleId",
        SearchField.FileName => Strings.Main_Library_SearchFieldFileName,
        SearchField.Version => Strings.Main_Column_Version,
        SearchField.MinOs => Strings.Main_Column_MinOs,
        SearchField.DeviceFamily => Strings.Main_Column_DeviceFamily,
        SearchField.Origin => Strings.Main_Column_Origin,
        SearchField.Arch => Strings.Main_Column_Arch,
        SearchField.FilePath => Strings.Main_Column_FilePath,
        SearchField.State => Strings.Main_Column_State,
        SearchField.AppSize => Strings.Main_Column_AppSize,
        SearchField.FileSize => Strings.Main_Column_FileSize,
        SearchField.PurchaserAccount => Strings.Main_Library_SearchFieldPurchaserAccount,
        _ => field.ToString(),
    };

    private void ReloadRoots()
    {
        _statsDirty = true;
        var entries = _vm.ScanRootEntries()
            .Select(e => new RootItem(
                e.Row,
                e.Label,
                e.Packages,
                !ScanRootIncrementalPrefs.Contains(_draft.StartupSkippedRoots, e.Row.Path),
                !ScanRootIncrementalPrefs.Contains(_draft.ChangesSkippedRoots, e.Row.Path),
                !ScanRootIncrementalPrefs.Contains(_draft.HiddenLibraryRoots, e.Row.Path)))
            .ToList();
        RootsList.ItemsSource = entries;
        RootsHint.Text = entries.Count == 0
            ? Strings.Settings_Scan_NoRoots
            : Strings.Format(nameof(Strings.Settings_Scan_RootsCountFormat), entries.Count);
        UpdateRootButtonsState();
    }

    private void OnRootsSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateRootButtonsState();

    private void UpdateRootButtonsState()
    {
        if (_closed) return;
        AddRootFolderButton.IsEnabled = !_rootOperationRunning;
        DeleteRootButton.IsEnabled = !_rootOperationRunning && RootsList.SelectedItem is RootItem;
    }

    private static void SelectOwningListBoxItem(object sender)
    {
        var current = sender as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.ListBoxItem item)
            {
                item.IsSelected = true;
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    // ── 草稿 ↔ 控件 ─────────────────────────────────────────────────────────

    private void LoadDraftToControls()
    {
        _loading = true;
        try
        {
            RowHeightSlider.Value = _draft.RowHeight;
            RowHeightBox.Text = LibraryPrefs.FormatRowHeight(_draft.RowHeight);
            SearchRowsBox.Text = _draft.SearchDebounceRows.ToString(CultureInfo.InvariantCulture);
            SearchDelayBox.Text = _draft.SearchDebounceMs.ToString(CultureInfo.InvariantCulture);

            var sortIndex = _sortOptions.FindIndex(o => o.Field == _draft.Sort.Field);
            SortFieldCombo.SelectedIndex = sortIndex >= 0 ? sortIndex : 0;
            SortDescendingCheck.IsChecked = _draft.Sort.Descending;

            var matchIndex = _matchOptions.FindIndex(o => o.Mode == _draft.MatchMode);
            MatchModeCombo.SelectedIndex = matchIndex >= 0 ? matchIndex : 0;

            foreach (var (field, box) in _scopeBoxes) box.IsChecked = _draft.Scope.Includes(field);

            var bundleIndex = _bundleModeOptions.FindIndex(o => o.Mode == _draft.BundleDisplayMode);
            BundleModeCombo.SelectedIndex = bundleIndex >= 0 ? bundleIndex : 0;
            MissingCheck.IsChecked = _draft.ShowMissingFiles;
            DeviceFamilyRetinaCheck.IsChecked = _draft.DeviceFamilyRetinaText;
            SimpleArchDisplayCheck.IsChecked = _draft.SimpleArchDisplay;

            BatchSizeBox.Text = _draft.ScanBatchSize.ToString(CultureInfo.InvariantCulture);
            SkipStartupScanCheck.IsChecked = _draft.SkipStartupScan;
            if (RootsList.ItemsSource is IEnumerable<RootItem> rootItems)
            {
                foreach (var rootItem in rootItems)
                {
                    rootItem.IncludeInStartup = !ScanRootIncrementalPrefs.Contains(_draft.StartupSkippedRoots, rootItem.Row.Path);
                    rootItem.IncludeInChanges = !ScanRootIncrementalPrefs.Contains(_draft.ChangesSkippedRoots, rootItem.Row.Path);
                    rootItem.ShowInLibrary = !ScanRootIncrementalPrefs.Contains(_draft.HiddenLibraryRoots, rootItem.Row.Path);
                }
            }

            CacheMaxBox.Text = _draft.IconCacheMaxMb.ToString(CultureInfo.InvariantCulture);
            IconMemoryCacheMaxBox.Text = _draft.IconMemoryCacheMaxMb.ToString(CultureInfo.InvariantCulture);
            IconMatchScaleCheck.IsChecked = _draft.IconMatchDisplayScale;
            IconDownscaleCheck.IsChecked = _draft.IconDownscaleCache;
            IconLoadWhileDraggingCheck.IsChecked = _draft.IconLoadWhileDragging;
            HighPerformanceScrollingCheck.IsChecked = _draft.HighPerformanceScrolling;
            ScrollPreviewThresholdBox.Text = _draft.ScrollPreviewThresholdRows.ToString(CultureInfo.InvariantCulture);
            ScrollPreviewIntervalBox.Text = _draft.ScrollPreviewIntervalMs.ToString(CultureInfo.InvariantCulture);
            ShowLowIntegrityWarningCheck.IsChecked = !_draft.SuppressLowIntegrityWarning;
            IconBucketHint.Text = Strings.Settings_Icons_BucketHint;

            LogToFileCheck.IsChecked = _draft.LogToFile;
            LogDetailCheck.IsChecked = _draft.LogDetailMode;

            LogHiddenCheck.IsChecked = _draft.LogHidden;
            ShowHorizontalScrollBarCheck.IsChecked = _draft.ShowHorizontalScrollBar;
            OverlayWidthBox.Text = _draft.LogOverlayWidth.ToString("0", CultureInfo.InvariantCulture);

            var normalizedLang = UiLanguage.NormalizeSetting(_draft.UiLanguage);
            var langIndex = 0;
            for (var i = 0; i < LanguageCombo.Items.Count; i++)
            {
                if (LanguageCombo.Items[i] is System.Windows.Controls.ComboBoxItem item &&
                    string.Equals(item.Tag as string, normalizedLang, StringComparison.Ordinal))
                {
                    langIndex = i;
                    break;
                }
            }
            LanguageCombo.SelectedIndex = langIndex;

            var normalizedTheme = _draft.Theme.Normalize();
            SelectComboTag(ColorModeCombo, normalizedTheme.ColorMode);
            FontSizeSlider.Value = normalizedTheme.FontSize;
            FontSizeBox.Text = ThemeConfig.FormatFontSize(normalizedTheme.FontSize);
            MicaBackdropCheck.IsChecked = normalizedTheme.MicaEnabled;
            ClickSpringCheck.IsChecked = normalizedTheme.ClickSpringEnabled;

            PollSecondsBox.Text = _draft.PollSeconds.ToString(CultureInfo.InvariantCulture);
            StableSecondsBox.Text = _draft.ReconnectStableSeconds.ToString(CultureInfo.InvariantCulture);
            AutoRetryAttemptsBox.Text = _draft.AutoRetryAttempts.ToString(CultureInfo.InvariantCulture);
            AutoResumeCheck.IsChecked = _draft.AutoResume;
            RelaxIphone6To4InchCheck.IsChecked = _draft.RelaxIphone6To4Inch;

            var orderedFields = _draft.DeviceFields.OrderBy(f => f.Order).ToList();
            if (_fields.Count != orderedFields.Count ||
                _fields.Zip(orderedFields, (cur, next) => cur.Field == next.Field).Any(same => !same))
            {
                _fields.Clear();
                foreach (var setting in orderedFields)
                    _fields.Add(new FieldItem(setting.Field, setting.Visible));
            }
            else
            {
                for (var i = 0; i < orderedFields.Count; i++)
                    _fields[i].Visible = orderedFields[i].Visible;
            }
            if (!ReferenceEquals(FieldsList.ItemsSource, _fields))
                FieldsList.ItemsSource = _fields;

            var orderedQueueFields = _draft.QueueColumns.OrderBy(f => f.Order).ToList();
            if (_queueFields.Count != orderedQueueFields.Count ||
                _queueFields.Zip(orderedQueueFields, (cur, next) => cur.Column == next.Column).Any(same => !same))
            {
                _queueFields.Clear();
                foreach (var setting in orderedQueueFields)
                    _queueFields.Add(new QueueFieldItem(setting.Column, setting.Visible));
            }
            else
            {
                for (var i = 0; i < orderedQueueFields.Count; i++)
                    _queueFields[i].Visible = orderedQueueFields[i].Visible;
            }
            if (!ReferenceEquals(QueueFieldsList.ItemsSource, _queueFields))
                QueueFieldsList.ItemsSource = _queueFields;

            AllowOutsideWriteCheck.IsChecked = _draft.AllowOutsideProgramDirWrite;
            BackupFlushToDiskCheck.IsChecked = _draft.BackupFlushToDisk;
            IpaExtractModeCombo.SelectedIndex = string.Equals(_draft.IpaExtractMode, SshTarIpaExtractor.ModeSshTar, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SimpleCryptDisplayCheck.IsChecked = _draft.SimpleCryptDisplay;
            MyAppleIdsBox.Text = _draft.MyAppleIdsText ?? "";
            VaultDecryptWarningText.Visibility = _vm.AppleIdVaultDecryptFailed ? Visibility.Visible : Visibility.Collapsed;
            MyDsidErrorText.Visibility = Visibility.Collapsed;
            MyDsidErrorText.Text = "";
            RefreshMyDsidsUi();
        }
        finally
        {
            _loading = false;
        }

        UpdateDerivedHints();
    }

    private void ReadControlsToDraft()
    {
        _draft.RowHeight = LibraryPrefs.ParseRowHeight(RowHeightBox.Text);
        _draft.SearchDebounceRows = ParseInt(SearchRowsBox.Text, _draft.SearchDebounceRows,
            LibraryPrefs.MinSearchDebounceRows, LibraryPrefs.MaxSearchDebounceRows);
        _draft.SearchDebounceMs = ParseInt(SearchDelayBox.Text, _draft.SearchDebounceMs,
            LibraryPrefs.MinSearchDebounceMs, LibraryPrefs.MaxSearchDebounceMs);

        var sortField = _sortOptions[Math.Max(0, SortFieldCombo.SelectedIndex)].Field;
        _draft.Sort = new LibrarySort(sortField, SortDescendingCheck.IsChecked == true);

        _draft.MatchMode = _matchOptions[Math.Max(0, MatchModeCombo.SelectedIndex)].Mode;

        var scope = new SearchScope();
        foreach (var (field, box) in _scopeBoxes) scope.Set(field, box.IsChecked == true);
        _draft.Scope = scope;

        _draft.BundleDisplayMode = _bundleModeOptions[Math.Max(0, BundleModeCombo.SelectedIndex)].Mode;
        _draft.ShowMissingFiles = MissingCheck.IsChecked == true;
        _draft.DeviceFamilyRetinaText = DeviceFamilyRetinaCheck.IsChecked == true;
        _draft.SimpleArchDisplay = SimpleArchDisplayCheck.IsChecked == true;

        _draft.ScanBatchSize = ParseInt(BatchSizeBox.Text, _draft.ScanBatchSize, 1, ScanOptions.MaxBatchSize);
        _draft.SkipStartupScan = SkipStartupScanCheck.IsChecked == true;
        if (RootsList.ItemsSource is IEnumerable<RootItem> rootItems)
        {
            var items = rootItems.ToList();
            _draft.StartupSkippedRoots = new HashSet<string>(
                items.Where(i => !i.IncludeInStartup)
                    .Select(i => ScanRootNumbers.Normalize(i.Row.Path))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            _draft.ChangesSkippedRoots = new HashSet<string>(
                items.Where(i => !i.IncludeInChanges)
                    .Select(i => ScanRootNumbers.Normalize(i.Row.Path))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            _draft.HiddenLibraryRoots = new HashSet<string>(
                items.Where(i => !i.ShowInLibrary)
                    .Select(i => ScanRootNumbers.Normalize(i.Row.Path))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);
        }

        _draft.IconCacheMaxMb = ParseInt(CacheMaxBox.Text, _draft.IconCacheMaxMb, 64, 20480);
        _draft.IconMemoryCacheMaxMb = ParseInt(IconMemoryCacheMaxBox.Text, _draft.IconMemoryCacheMaxMb,
            Services.Imaging.IconMemoryCache.MinMaxMb, Services.Imaging.IconMemoryCache.MaxMaxMb);
        _draft.IconMatchDisplayScale = IconMatchScaleCheck.IsChecked == true;
        _draft.IconDownscaleCache = IconDownscaleCheck.IsChecked == true;
        _draft.IconLoadWhileDragging = IconLoadWhileDraggingCheck.IsChecked == true;
        _draft.HighPerformanceScrolling = HighPerformanceScrollingCheck.IsChecked == true;
        _draft.ScrollPreviewThresholdRows = ParseInt(
            ScrollPreviewThresholdBox.Text,
            _draft.ScrollPreviewThresholdRows,
            DeferredScrollPreviewController.MinSpeedThreshold,
            DeferredScrollPreviewController.MaxSpeedThreshold);
        _draft.ScrollPreviewIntervalMs = ParseInt(
            ScrollPreviewIntervalBox.Text,
            _draft.ScrollPreviewIntervalMs,
            DeferredScrollPreviewController.MinPreviewIntervalMs,
            DeferredScrollPreviewController.MaxPreviewIntervalMs);
        _draft.SuppressLowIntegrityWarning = ShowLowIntegrityWarningCheck.IsChecked != true;

        _draft.LogToFile = LogToFileCheck.IsChecked == true;
        _draft.LogDetailMode = LogDetailCheck.IsChecked == true;

        _draft.LogHidden = LogHiddenCheck.IsChecked == true;
        _draft.ShowHorizontalScrollBar = ShowHorizontalScrollBarCheck.IsChecked == true;
        _draft.LogOverlayWidth = ParseInt(OverlayWidthBox.Text, (int)_draft.LogOverlayWidth, 260, 900);
        _draft.UiLanguage = UiLanguage.NormalizeSetting(
            (LanguageCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string);
        var colorMode = GetComboTag(ColorModeCombo, ThemeConfig.ColorSystem);
        _draft.Theme = new ThemeConfig(
            ThemeConfig.StyleFluent,
            colorMode,
            MicaBackdropCheck.IsChecked == true,
            ClickSpringCheck.IsChecked == true,
            ThemeConfig.ParseFontSize(FontSizeBox.Text, _draft.Theme.FontSize)).Normalize();

        _draft.PollSeconds = ParseInt(PollSecondsBox.Text, _draft.PollSeconds, 1, 10);
        _draft.ReconnectStableSeconds = ParseInt(StableSecondsBox.Text, _draft.ReconnectStableSeconds, 1, 10);
        _draft.AutoRetryAttempts = ParseInt(AutoRetryAttemptsBox.Text, _draft.AutoRetryAttempts, 2, 5);
        _draft.AutoResume = AutoResumeCheck.IsChecked == true;
        _draft.RelaxIphone6To4Inch = RelaxIphone6To4InchCheck.IsChecked == true;

        _draft.DeviceFields = _fields
            .Select((item, index) => new DeviceInfoFieldSetting(item.Field, item.Visible, index))
            .ToList();
        _draft.QueueColumns = _queueFields
            .Select((item, index) => new QueueColumnSetting(item.Column, item.Visible, index))
            .ToList();

        _draft.AllowOutsideProgramDirWrite = AllowOutsideWriteCheck.IsChecked == true;
        _draft.BackupFlushToDisk = BackupFlushToDiskCheck.IsChecked == true;
        _draft.IpaExtractMode = IpaExtractModeCombo.SelectedIndex == 1 ? SshTarIpaExtractor.ModeSshTar : SshTarIpaExtractor.ModeAfc;
        _draft.SimpleCryptDisplay = SimpleCryptDisplayCheck.IsChecked == true;
        _draft.MyAppleIdsText = MyAppleIdsBox.Text ?? "";
    }

    private sealed record DsidDisplayItem(uint Value, string DisplayText);

    private void RefreshMyDsidsUi()
    {
        var manual = (_draft.MyDsids ?? [])
            .Where(static d => d != 0)
            .Distinct()
            .Select(static d => new DsidDisplayItem(d, Services.Security.AppleIdVault.FormatDsidDisplay(d)))
            .ToArray();
        MyDsidsList.ItemsSource = manual;
        MyDsidsManualEmptyText.Visibility = manual.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearMyDsidsButton.IsEnabled = manual.Length > 0;

        var auto = _vm.GetMyAutoAssociatedDsids()
            .Select(static d => new DsidDisplayItem(d, Services.Security.AppleIdVault.FormatDsidDisplay(d)))
            .ToArray();
        MyAutoDsidsList.ItemsSource = auto;
        MyAutoDsidsEmptyText.Visibility = auto.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMyDsidInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        TryAddMyDsidFromInput();
    }

    private void OnAddMyDsidClick(object sender, RoutedEventArgs e) => TryAddMyDsidFromInput();

    private void TryAddMyDsidFromInput()
    {
        if (_loading || _closed) return;
        var raw = MyDsidInputBox.Text;
        if (!Services.Security.AppleIdVault.TryParseDsid(raw, out var dsid))
        {
            MyDsidErrorText.Text = Strings.Settings_Security_MyDsidInvalid;
            MyDsidErrorText.Visibility = Visibility.Visible;
            return;
        }

        _draft.MyDsids ??= [];
        if (_draft.MyDsids.Contains(dsid))
        {
            MyDsidErrorText.Text = Strings.Settings_Security_MyDsidDuplicate;
            MyDsidErrorText.Visibility = Visibility.Visible;
            return;
        }

        _draft.MyDsids.Add(dsid);
        MyDsidInputBox.Text = "";
        MyDsidErrorText.Text = "";
        MyDsidErrorText.Visibility = Visibility.Collapsed;
        RefreshMyDsidsUi();
        MarkDirty();
    }

    private void OnRemoveMyDsidClick(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        if (sender is not System.Windows.Controls.Button { Tag: uint dsid }) return;
        if (_draft.MyDsids is null || !_draft.MyDsids.Remove(dsid)) return;
        MyDsidErrorText.Visibility = Visibility.Collapsed;
        RefreshMyDsidsUi();
        MarkDirty();
    }

    private void OnClearMyDsidsClick(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        if (_draft.MyDsids is null || _draft.MyDsids.Count == 0) return;
        _draft.MyDsids.Clear();
        MyDsidErrorText.Visibility = Visibility.Collapsed;
        RefreshMyDsidsUi();
        MarkDirty();
    }

    private static int ParseInt(string? raw, int fallback, int min, int max)
    {
        if (!int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private double? GetDraftNumericValue(object? sender)
    {
        if (ReferenceEquals(sender, RowHeightBox)) return _draft.RowHeight;
        if (ReferenceEquals(sender, FontSizeBox)) return _draft.Theme.FontSize;
        if (ReferenceEquals(sender, SearchRowsBox)) return _draft.SearchDebounceRows;
        if (ReferenceEquals(sender, SearchDelayBox)) return _draft.SearchDebounceMs;
        if (ReferenceEquals(sender, BatchSizeBox)) return _draft.ScanBatchSize;
        if (ReferenceEquals(sender, CacheMaxBox)) return _draft.IconCacheMaxMb;
        if (ReferenceEquals(sender, IconMemoryCacheMaxBox)) return _draft.IconMemoryCacheMaxMb;
        if (ReferenceEquals(sender, OverlayWidthBox)) return _draft.LogOverlayWidth;
        if (ReferenceEquals(sender, PollSecondsBox)) return _draft.PollSeconds;
        if (ReferenceEquals(sender, StableSecondsBox)) return _draft.ReconnectStableSeconds;
        if (ReferenceEquals(sender, AutoRetryAttemptsBox)) return _draft.AutoRetryAttempts;
        if (ReferenceEquals(sender, ScrollPreviewThresholdBox)) return _draft.ScrollPreviewThresholdRows;
        if (ReferenceEquals(sender, ScrollPreviewIntervalBox)) return _draft.ScrollPreviewIntervalMs;
        return null;
    }

    private static System.Windows.Controls.TabItem? FindOwningTabItem(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is System.Windows.Controls.TabItem tab) return tab;
            element = LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void OnTabsSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_closed || !ReferenceEquals(e.Source, Tabs)) return;
        if (ReferenceEquals(Tabs.SelectedItem, _iconsTab))
            EnsureIconDiskStatsLoaded();
        else if (ReferenceEquals(Tabs.SelectedItem, _statsTab))
            EnsureLibraryStatsLoaded();
    }

    internal void EnsureLibraryStatsLoaded(bool force = false)
    {
        if (_closed || (!force && _statsLoaded && !_statsDirty)) return;
        _statsDirty = false;
        var (items, rootsMeta) = _vm.CaptureLibraryStatsSnapshot();
        _statsItems = items;
        _statsRootsMeta = rootsMeta;

        var previousSelected = _statsLoaded
            ? _statsRoots.Where(r => r.IsSelected).Select(r => r.RootId).ToHashSet()
            : null;
        var selectedIds = previousSelected is null
            ? rootsMeta.Select(r => r.RootId).ToHashSet()
            : rootsMeta.Select(r => r.RootId).Where(id => previousSelected.Contains(id)).ToHashSet();

        StatsSummaryText.Text = Strings.Settings_Stats_Loading;
        StatsRefreshButton.IsEnabled = false;
        _ = RecomputeLibraryStatsAsync(selectedIds, rebuildRoots: true);
    }

    private void OnStatsRefreshClick(object sender, RoutedEventArgs e)
        => EnsureLibraryStatsLoaded(force: true);

    private void OnStatsRootCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_closed || !_statsLoaded) return;
        var selectedIds = _statsRoots.Where(r => r.IsSelected).Select(r => r.RootId).ToHashSet();
        _ = RecomputeLibraryStatsAsync(selectedIds, rebuildRoots: false);
    }

    private void OnStatsSelectAllRootsClick(object sender, RoutedEventArgs e)
    {
        if (_closed || !_statsLoaded) return;
        foreach (var root in _statsRoots) root.IsSelected = true;
        var selectedIds = _statsRoots.Select(r => r.RootId).ToHashSet();
        _ = RecomputeLibraryStatsAsync(selectedIds, rebuildRoots: false);
    }

    private void OnStatsSelectNoneRootsClick(object sender, RoutedEventArgs e)
    {
        if (_closed || !_statsLoaded) return;
        foreach (var root in _statsRoots) root.IsSelected = false;
        _ = RecomputeLibraryStatsAsync(new HashSet<long>(), rebuildRoots: false);
    }

    private async Task RecomputeLibraryStatsAsync(HashSet<long> selectedIds, bool rebuildRoots)
    {
        var reqVersion = ++_statsRequestVersion;
        var items = _statsItems;
        var rootsMeta = _statsRootsMeta;
        try
        {
            var report = await Task.Run(() => LibraryStatsCalculator.Compute(items, selectedIds)).ConfigureAwait(true);
            if (_closed || reqVersion != _statsRequestVersion) return;

            _statsLoaded = true;
            if (rebuildRoots)
            {
                var byRootId = report.Roots.ToDictionary(r => r.ScanRootId);
                _statsRoots.Clear();
                foreach (var meta in rootsMeta)
                {
                    var agg = byRootId.GetValueOrDefault(meta.RootId);
                    var display = string.IsNullOrWhiteSpace(meta.Path) ? meta.Label : $"{meta.Label} — {meta.Path}";
                    var summary = Strings.Format(
                        nameof(Strings.Settings_Stats_RootSummaryFormat),
                        agg?.OnlineCount ?? 0,
                        agg?.MissingCount ?? 0,
                        LibraryStatsCalculator.FormatBytes(agg?.FileSizeBytes ?? 0),
                        LibraryStatsCalculator.FormatBytes(agg?.AppSizeBytes ?? 0));
                    _statsRoots.Add(new StatsRootCheckItem(meta.RootId, display, meta.Path, summary, selectedIds.Contains(meta.RootId)));
                }
            }

            StatsSummaryText.Text = Strings.Format(
                nameof(Strings.Settings_Stats_SummaryFormat),
                report.OnlineCount,
                report.MissingCount,
                report.UniqueBundleCount,
                LibraryStatsCalculator.FormatBytes(report.TotalFileSizeBytes),
                LibraryStatsCalculator.FormatBytes(report.TotalAppSizeBytes));

            var isEmpty = report.OnlineCount == 0 && report.MissingCount == 0;
            StatsEmptyText.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

            StatsOriginList.ItemsSource = ToStatsRows(report.Origins, LocalizeOriginKey);
            StatsCryptList.ItemsSource = ToStatsRows(report.CryptStatuses, LocalizeCryptKey);
            StatsArchList.ItemsSource = ToStatsRows(report.Arches, static k => k);
            StatsFamilyList.ItemsSource = ToStatsRows(report.DeviceFamilies, static k => k);
            StatsStateList.ItemsSource = ToStatsRows(report.States, LocalizeStateKey);
            StatsFileSizeList.ItemsSource = ToStatsRows(report.FileSizeBuckets, LocalizeSizeBucketKey);
            StatsAppSizeList.ItemsSource = ToStatsRows(report.AppSizeBuckets, LocalizeSizeBucketKey);
        }
        catch
        {
            // best-effort stats refresh
        }
        finally
        {
            if (!_closed && reqVersion == _statsRequestVersion)
                StatsRefreshButton.IsEnabled = true;
        }
    }

    private static StatsBucketRowItem[] ToStatsRows(IReadOnlyList<LibraryStatsBucket> buckets, Func<string, string> labelizer)
        => buckets.Select(b => new StatsBucketRowItem(
            labelizer(b.Key),
            b.Count.ToString("N0", CultureInfo.CurrentCulture),
            (b.Ratio * 100d).ToString("0.0", CultureInfo.InvariantCulture) + "%",
            LibraryStatsCalculator.FormatBytes(b.FileSizeBytes),
            LibraryStatsCalculator.FormatBytes(b.AppSizeBytes))).ToArray();

    private static string LocalizeOriginKey(string key) => key switch
    {
        "原始 App Store" => Strings.Filter_Origin_AppStore,
        "已重签名" => Strings.Filter_Origin_Resigned,
        "已解密" => Strings.Filter_Origin_NoCredential,
        _ => key,
    };

    private static string LocalizeCryptKey(string key) => key switch
    {
        "加密" => Strings.Main_DeviceApps_Crypt_Encrypted,
        "仅32位解密" => Strings.Main_DeviceApps_Crypt_Decrypted32Only,
        "仅64位解密" => Strings.Main_DeviceApps_Crypt_Decrypted64Only,
        "部分加密" => Strings.Main_DeviceApps_Crypt_PartiallyEncrypted,
        "已解密" => Strings.Filter_Origin_Decrypted,
        "未加密" => Strings.Main_DeviceApps_Crypt_Unencrypted,
        _ => key,
    };

    private static string LocalizeStateKey(string key) => key switch
    {
        "正常" => Strings.Filter_State_Normal,
        "文件缺失" => Strings.Filter_State_Missing,
        "解析未完成" => Strings.Filter_State_ParseFailed,
        "未解析" => Strings.Filter_State_Pending,
        _ => key,
    };

    private static string LocalizeSizeBucketKey(string key) => key switch
    {
        LibraryStatsCalculator.SizeBucketUnder50 => Strings.Filter_Quick_SizeUnder50,
        LibraryStatsCalculator.SizeBucket50To200 => Strings.Filter_Quick_Size50To200,
        LibraryStatsCalculator.SizeBucket200To1024 => Strings.Filter_Quick_Size200To1024,
        LibraryStatsCalculator.SizeBucketOver1024 => Strings.Filter_Quick_SizeOver1024,
        LibraryStatsCalculator.SizeBucketUnknown => Strings.Settings_Stats_SizeUnknown,
        _ => key,
    };

    internal void EnsureIconDiskStatsLoaded(bool force = false)
    {
        if (_closed || _iconStatsLoading || (!force && _iconStatsLoaded)) return;
        _iconStatsLoading = true;
        _ = RefreshIconDiskStatsAsync();
    }

    internal bool HasLoadedIconDiskStatsForTest => _iconStatsLoaded;
    internal bool IsIconsTabSelectedForTest => ReferenceEquals(Tabs.SelectedItem, _iconsTab);
    internal System.Windows.Controls.TabItem? IconsTabForTest => _iconsTab;

    private async Task RefreshIconDiskStatsAsync()
    {
        try
        {
            var stats = await _vm.MeasureIconDiskStatsAsync().ConfigureAwait(true);
            if (_closed) return;
            _iconStatsLoaded = true;
            IconDiskStatsText.Text = Strings.Format(
                nameof(Strings.Settings_Icons_DiskStatsFormat),
                stats.TotalCount,
                stats.TotalBytes / 1024.0 / 1024.0,
                stats.UnreferencedCount,
                stats.UnreferencedBytes / 1024.0 / 1024.0);
        }
        catch
        {
            // best-effort stats refresh
        }
        finally
        {
            _iconStatsLoading = false;
        }
    }

    private void OnEvictUnreferencedIconsClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_closed) return;
            EvictIconsButton.IsEnabled = false;
            try
            {
                var stats = await _vm.MeasureIconDiskStatsAsync().ConfigureAwait(true);
                if (_closed) return;
                if (stats.UnreferencedCount == 0)
                {
                    AppDialog.Show(this, Strings.Settings_Icons_EvictNone, Strings.Settings_Icons_EvictButton, MessageBoxButton.OK, MessageBoxImage.Information);
                    await RefreshIconDiskStatsAsync().ConfigureAwait(true);
                    return;
                }

                var confirm = AppDialog.Show(
                    this,
                    Strings.Format(
                        nameof(Strings.Settings_Icons_EvictConfirmFormat),
                        stats.UnreferencedCount,
                        stats.UnreferencedBytes / 1024.0 / 1024.0),
                    Strings.Settings_Icons_EvictButton,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes || _closed) return;

                var result = await _vm.EvictUnreferencedIconsAsync().ConfigureAwait(true);
                if (_closed) return;
                await RefreshIconDiskStatsAsync().ConfigureAwait(true);
                if (_closed) return;
                AppDialog.Show(
                    this,
                    Strings.Format(
                        nameof(Strings.Settings_Icons_EvictDoneFormat),
                        result.RemovedCount,
                        result.FreedBytes / 1024.0 / 1024.0),
                    Strings.Settings_Icons_EvictButton,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            finally
            {
                if (!_closed) EvictIconsButton.IsEnabled = true;
            }
        }, "清理未引用图标缓存");

    private static bool NumericValuesEqual(double? before, double? after)
        => before.HasValue && after.HasValue
            ? Math.Abs(before.Value - after.Value) < 1e-6
            : !before.HasValue && !after.HasValue;

    private void OnNumericTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading || _closed) return;
        var beforeVal = GetDraftNumericValue(sender);
        ReadControlsToDraft();
        var afterVal = GetDraftNumericValue(sender);
        if (NumericValuesEqual(beforeVal, afterVal))
            return;

        MarkDirty();
        SchedulePreview();
    }

    /// <summary>
    /// 数值框失焦：把非法/越界输入规范成实际生效值并回填（审查 N5：之前输入 `abc` 会静默用旧值、文本还留着）；
    /// 仅当解析后的语义值实际改变时才置脏，等价写法（如 " 850 "/"0850"）或非法输入归位不误判脏（P3-7）。
    /// </summary>
    private void OnNumericLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        var textBefore = (sender as System.Windows.Controls.TextBox)?.Text;
        var beforeVal = GetDraftNumericValue(sender);
        ReadControlsToDraft();
        var afterVal = GetDraftNumericValue(sender);
        LoadDraftToControls();   // 用规范化后的草稿回填所有控件（含滑杆/下拉，简单且一致）
        var textAfter = (sender as System.Windows.Controls.TextBox)?.Text;
        if (!NumericValuesEqual(beforeVal, afterVal))
        {
            MarkDirty();
            SchedulePreview();
        }
        else if (_dirty && !string.Equals(textBefore, textAfter, StringComparison.Ordinal))
        {
            SchedulePreview();
        }
    }

    private void UpdateDerivedHints()
    {
        if (RootsList.ItemsSource is IEnumerable<RootItem> items)
        {
            var count = items.Count();
            RootsHint.Text = count == 0
                ? Strings.Settings_Scan_NoRoots
                : Strings.Format(nameof(Strings.Settings_Scan_RootsCountFormat), count);
        }
    }

    // ── 事件 ────────────────────────────────────────────────────────────────

    /// <summary>行高滑杆：先把值同步到输入框，再走统一的"改草稿"路径（输入框是唯一事实来源）。</summary>
    private void OnRowHeightSliderChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        RowHeightBox.Text = LibraryPrefs.FormatRowHeight(RowHeightSlider.Value);
        Changed();
    }

    private void OnFontSizeSliderChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        FontSizeBox.Text = ThemeConfig.FormatFontSize(FontSizeSlider.Value);
        Changed();
    }

    private void OnAnyChanged(object sender, RoutedEventArgs e) => Changed();

    private void OnAnyChanged(object sender, EventArgs e) => Changed();

    private void OnRootPrefChanged(object sender, RoutedEventArgs e)
    {
        SelectOwningListBoxItem(sender);
        Changed();
    }

    private void OnFullRescanSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_vm.RescanAllCommand.CanExecute(null))
            _vm.RescanAllCommand.Execute(null);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName is null or nameof(MainViewModel.IsLibraryInteractive) or nameof(MainViewModel.IsScanningLibrary))
            TroubleshootFullRescanButton.IsEnabled = _vm.IsLibraryInteractive;
    }

    private void OnColorModeSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading || _closed) return;
        Changed();
    }

    private static void SelectComboTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is System.Windows.Controls.ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetComboTag(System.Windows.Controls.ComboBox combo, string fallback)
        => (combo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? fallback;

    private void OnFieldCheckChanged(object sender, RoutedEventArgs e)
    {
        SelectOwningListBoxItem(e.OriginalSource);
        Changed();
    }

    internal Func<bool>? ConfirmAllowOutsideWriteForTest { get; set; }

    private void OnAllowOutsideWriteClick(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        if (AllowOutsideWriteCheck.IsChecked == true &&
            !(ConfirmAllowOutsideWriteForTest?.Invoke() ?? ConfirmAllowOutsideWrite()))
        {
            _loading = true;
            try { AllowOutsideWriteCheck.IsChecked = false; }
            finally { _loading = false; }
            return;
        }

        Changed();
    }

    /// <summary>
    /// 开启「允许程序在程序目录外写入」时的独立声明弹窗（docs/12 §3.4.2）：
    /// 不放任何勾选框；默认焦点在「取消」。
    /// </summary>
    private bool ConfirmAllowOutsideWrite()
    {
        var (dialog, _, _) = BuildConfirmAllowOutsideWriteDialog();
        return dialog.ShowDialog() == true;
    }

    internal (Window Dialog, System.Windows.Controls.Button CancelButton, System.Windows.Controls.Button EnableButton) BuildConfirmAllowOutsideWriteDialog()
    {
        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = Strings.Settings_Security_ConfirmCancel,
            Width = 76,
            Padding = new Thickness(0, 4, 0, 4),
            IsCancel = true,
            IsDefault = true,
        };
        var enableBtn = new System.Windows.Controls.Button
        {
            Content = Strings.Settings_Security_ConfirmEnable,
            Width = 76,
            Padding = new Thickness(0, 4, 0, 4),
            Margin = new Thickness(8, 0, 0, 0),
        };

        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(enableBtn);

        var body = new System.Windows.Controls.TextBlock
        {
            Text = Strings.Settings_Security_ConfirmBody,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        };

        var root = new System.Windows.Controls.DockPanel { Margin = new Thickness(16) };
        System.Windows.Controls.DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(body);

        var dialog = new Window
        {
            Title = Strings.Settings_Security_ConfirmTitle,
            Owner = IsLoaded ? this : null,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = IsLoaded ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Content = root,
        };
        AppTheme.EnsureForWindow(dialog);
        enableBtn.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => cancelBtn.Focus();
        return (dialog, cancelBtn, enableBtn);
    }

    /// <summary>任何设置改动：读草稿 + 置 dirty + 300 ms 防抖后预览（审查 N8：文本框每键重建扫描器太浪费）。</summary>
    private void Changed()
    {
        if (_loading || _closed) return;
        ReadControlsToDraft();
        MarkDirty();
        SchedulePreview();
    }

    private void MarkDirty()
    {
        if (_loading || _closed) return;
        _dirty = true;
        _editVersion++;
        UpdateFooterState();
    }

    internal static bool ShouldClearDirtyAfterSave(long currentEditVersion, long savedEditVersion)
        => currentEditVersion == savedEditVersion;

    internal static bool ShouldCloseAfterOkSave(bool isDirty)
        => !isDirty;

    private void UpdateFooterState()
    {
        SettingsFooterHelper.UpdateFooterState(
            OkButton,
            ApplyButton,
            CancelButton,
            ApplyStatusText,
            isBusy: _applying,
            isDirty: _dirty,
            hasApplied: _hasAppliedChanges,
            cancelText: Strings.Settings_Button_Cancel,
            closeText: Strings.Settings_Button_Close,
            appliedText: Strings.Settings_Status_Applied);
    }

    private void SchedulePreview()
    {
        if (_loading || _closed) return;
        _previewTimer.Stop();
        _previewTimer.Start();
        UpdateDerivedHints();
    }

    private void Preview()
    {
        _vm.ApplySettings(_draft, persist: false);
        _owner.ApplySettingsLayout(_draft.LogHidden, _draft.LogOverlayWidth);
    }

    private void OnOpenPrimaryLicenseLinkClick(object sender, RoutedEventArgs e)
        => IdeviceShared.LicenseDialogWindow.ShowPrimaryLicense(
            this,
            Strings.License_PrimaryDialog_Title,
            Strings.License_PrimaryDialog_Header,
            Strings.License_PrimaryDialog_Fallback,
            Strings.License_PrimaryDialog_OpenFile,
            Strings.License_Dialog_Close,
            Strings.License_Dialog_MissingPathFormat,
            Strings.License_Dialog_OpenFileFailedFormat,
            Strings.License_Dialog_CopyAll,
            Strings.License_Dialog_Copied);

    private void OnOpenLicensesLinkClick(object sender, RoutedEventArgs e)
        => IdeviceShared.LicenseDialogWindow.ShowThirdPartyNotices(
            this,
            Strings.License_ThirdPartyDialog_Title,
            Strings.License_ThirdPartyDialog_Header,
            Strings.License_ThirdPartyDialog_Body,
            Strings.License_ThirdPartyDialog_OpenFolder,
            Strings.License_Dialog_Close,
            Strings.License_Dialog_MissingPathFormat,
            Strings.License_Dialog_CopyAll,
            Strings.License_Dialog_Copied,
            Strings.Main_Status_OpenFilePathLowIntegrityFormat,
            Strings.Main_Status_OpenFilePathFailedFormat);

    private void OnOpenIndexFromAboutLinkClick(object sender, RoutedEventArgs e)
        => _owner.OpenIdeviceIndex();

    private UpdaterAboutUiTargets CreateUpdateTargets() => new(
        AboutUpdateBanner,
        AboutUpdateAvailableText,
        AboutUpdateStatusText,
        AboutLastCheckedText,
        CheckUpdateNowButton);

    private static UpdaterAboutUiLabels CreateUpdateLabels() => new(
        Strings.Settings_About_Checking,
        Strings.Settings_About_CheckFailedFormat,
        Strings.Settings_About_LaunchUpdaterFailedFormat,
        Strings.Settings_About_LastCheckedFormat,
        Strings.Settings_About_UpdateAvailableFormat,
        Strings.Settings_About_UpToDateFormat);

    private void UpdateSyncedState(UpdaterStateSnapshot state)
    {
        _latestUpdateState = state;
        _owner.UpdateCachedUpdateState(state);
    }

    private Task RefreshUpdateStateFromDaemonAsync(bool ignoreThrottle)
        => UpdaterAboutUiHelper.RefreshStateAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState,
            coordinator: _aboutSync,
            ignoreThrottle: ignoreThrottle);

    private async void OnCheckUpdateNowClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.CheckNowAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState,
            coordinator: _aboutSync);

    private async void OnOpenUpdaterSettingsClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenUpdaterSettingsAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            language: UiLanguage.NormalizeSetting(_draft.UiLanguage),
            themeStyle: _draft.Theme.Style,
            colorMode: _draft.Theme.ColorMode);

    private async void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenReleasePageAsync(
            CreateUpdateTargets(),
            () => !_closed,
            _latestUpdateState);

    private void ApplyUpdateStateToUi(UpdaterStateSnapshot? state)
        => UpdaterAboutUiHelper.ApplyState(CreateUpdateTargets(), CreateUpdateLabels(), state);

    private void OnResetAllSettingsClick(object sender, RoutedEventArgs e)
    {
        var confirm = AppDialog.Show(
            this,
            Strings.Settings_Troubleshoot_ResetAllConfirm,
            Strings.Settings_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _draft.ResetAll();
        LoadDraftToControls();
        MarkDirty();
        Preview();
    }

    private void OnResetColumnsClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        // 审查 N2：立即生效的动作（不进草稿），界面上已标注"不受取消影响"
        _owner.ResetSettingsLayoutColumns();
    }

    private void OnAddRootClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_closed || _rootOperationRunning) return;
            var dialog = new OpenFolderDialog { Title = Strings.Settings_Scan_AddRootDialogTitle };
            if (dialog.ShowDialog(this) != true) return;

            _rootOperationRunning = true;
            UpdateRootButtonsState();
            try
            {
                var (ok, error) = await _vm.AddScanRootAsync(dialog.FolderName);

                // 审查 N4：await 期间用户可能已关窗 → 只写日志/状态栏，不再弹 MessageBox / 碰控件
                if (_closed) return;
                if (!ok)
                {
                    AppDialog.Show(this,
                        Strings.Format(nameof(Strings.Settings_Scan_AddRootFailedFormat), error ?? Strings.Settings_Scan_UnknownError),
                        Strings.Settings_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                ReloadRoots();
            }
            finally
            {
                _rootOperationRunning = false;
                UpdateRootButtonsState();
            }
        }, "添加扫描根");

    private void OnDeleteRootClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_closed || _rootOperationRunning) return;
            if (RootsList.SelectedItem is not RootItem item) return;

            var answer = AppDialog.Show(this,
                Strings.Format(nameof(Strings.Settings_Scan_DeleteRootConfirmFormat), item.Display, item.Packages),
                Strings.Settings_Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) return;

            _rootOperationRunning = true;
            UpdateRootButtonsState();
            try
            {
                var (ok, error) = await _vm.DeleteScanRootAsync(item.Row);

                if (_closed) return;   // 审查 N4：关窗后不再弹框/碰控件
                if (!ok)
                {
                    AppDialog.Show(this,
                        Strings.Format(nameof(Strings.Settings_Scan_DeleteRootFailedFormat), error ?? Strings.Settings_Scan_UnknownError),
                        Strings.Settings_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var deletedKey = ScanRootNumbers.Normalize(item.Row.Path);
                _draft.StartupSkippedRoots.Remove(deletedKey);
                _draft.ChangesSkippedRoots.Remove(deletedKey);
                _draft.HiddenLibraryRoots.Remove(deletedKey);
                _initial.StartupSkippedRoots.Remove(deletedKey);
                _initial.ChangesSkippedRoots.Remove(deletedKey);
                _initial.HiddenLibraryRoots.Remove(deletedKey);
                ReloadRoots();
            }
            finally
            {
                _rootOperationRunning = false;
                UpdateRootButtonsState();
            }
        }, "删除扫描根");

    private void OnFieldUpClick(object sender, RoutedEventArgs e) => MoveField(-1);

    private void OnFieldDownClick(object sender, RoutedEventArgs e) => MoveField(1);

    private void MoveField(int delta)
    {
        var index = FieldsList.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _fields.Count) return;

        var item = _fields[index];
        _fields.Move(index, target);
        FieldsList.SelectedIndex = target;
        ReadControlsToDraft();
        MarkDirty();
        SchedulePreview();
    }

    private void OnQueueFieldCheckChanged(object sender, RoutedEventArgs e)
    {
        SelectOwningListBoxItem(e.OriginalSource);
        Changed();
    }

    private void OnQueueFieldUpClick(object sender, RoutedEventArgs e) => MoveQueueField(-1);

    private void OnQueueFieldDownClick(object sender, RoutedEventArgs e) => MoveQueueField(1);

    private void MoveQueueField(int delta)
    {
        var index = QueueFieldsList.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _queueFields.Count) return;

        var item = _queueFields[index];
        _queueFields.Move(index, target);
        QueueFieldsList.SelectedIndex = target;
        ReadControlsToDraft();
        MarkDirty();
        SchedulePreview();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_closed || _applying) return;
            _applying = true;
            SetActionButtonsEnabled(false);
            try
            {
                await ApplyAllAsync(persist: true);
                _applying = false;
                _applied = !_dirty;
                Title = Strings.Settings_Title;
                if (!ShouldCloseAfterOkSave(_dirty))
                {
                    UpdateFooterState();
                    if (!_closed && IsVisible)
                    {
                        AppDialog.Show(
                            this,
                            Strings.Settings_Status_SavedWithNewEdits,
                            Strings.Settings_Title,
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                    return;
                }
                if (!_closed && IsVisible) Close();
            }
            catch (Exception ex)
            {
                if (!_closed && IsVisible)
                {
                    AppDialog.Show(this,
                        Strings.Format(nameof(Strings.Settings_Status_SaveFailedRevertedFormat), ex.GetType().Name + ": " + ex.Message),
                        Strings.Settings_Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                _applying = false;
                if (!_closed)
                {
                    Title = Strings.Settings_Title;
                    SetActionButtonsEnabled(true);
                }
            }
        }, "确定设置");

    private void OnApplyClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_closed || _applying) return;
            _applying = true;
            SetActionButtonsEnabled(false);
            try
            {
                await ApplyAllAsync(persist: true);
            }
            catch (Exception ex)
            {
                if (!_closed && IsVisible)
                {
                    AppDialog.Show(this,
                        Strings.Format(nameof(Strings.Settings_Status_SaveFailedRevertedFormat), ex.GetType().Name + ": " + ex.Message),
                        Strings.Settings_Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                _applying = false;
                if (!_closed)
                {
                    Title = Strings.Settings_Title;
                    SetActionButtonsEnabled(true);
                }
            }
        }, "应用设置");

    private void SetActionButtonsEnabled(bool enabled)
    {
        if (!enabled)
        {
            OkButton.IsEnabled = false;
            ApplyButton.IsEnabled = false;
            return;
        }
        UpdateFooterState();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private async Task ApplyAllAsync(bool persist)
    {
        if (_closed) return;
        _previewTimer.Stop();
        ReadControlsToDraft();
        var snapshot = _draft.Clone();
        var savedVersion = _editVersion;
        // 实时换肤等操作可能触发子控件模板重建，期间屏蔽控件事件避免把 _dirty 误置回 true
        var wasLoading = _loading;
        _loading = true;
        IReadOnlyList<string> applyKeys = Array.Empty<string>();
        try
        {
            // P2-05：本次 Apply 的设置推迟到列可见性写成功后再一起落库，失败时可按批次键精确撤销
            _vm.ApplySettings(snapshot, persist, deferFlush: true);
            if (persist) applyKeys = _vm.LastSettingsBatchKeys;
            _owner.ApplySettingsLayout(snapshot.LogHidden, snapshot.LogOverlayWidth);
        }
        finally
        {
            _loading = wasLoading;
        }

        if (persist)
        {
            try
            {
                // S3-P2-2：列配置与设置项并入同一待写批次，由 FlushSettingsAsync 在单次 SQLite 事务内原子提交，
                // 避免“先写列配置成功、后续 Flush 失败却提示已回退”的部分提交。
                var columns = _owner.CaptureLibraryColumns();
                var columnKeys = _vm.QueueGridColumnsForBatch(columns);
                if (columnKeys.Count > 0)
                    applyKeys = applyKeys.Concat(columnKeys).Distinct(StringComparer.Ordinal).ToArray();

                // 审查 N7：一次事务写完再返回（之前每键 fire-and-forget，关程序可能丢写）
                await _vm.FlushSettingsAsync();
                // P2-05：整体成功后才更新列可见性基线
                CommitColumnVisibilityBaseline();
            }
            catch
            {
                // P3-5 + P2-05：写库失败时只撤销**本次 Apply 排队的设置键**（不误清其它来源的待写设置），
                // 并把内存/布局回退到最后已持久化基线，同时保留 _dirty 供用户重试或取消。
                _vm.DiscardPendingSettingsWrites(applyKeys);
                wasLoading = _loading;
                _loading = true;
                try
                {
                    _vm.ApplySettings(_initial, persist: false);
                    _owner.ApplySettingsLayout(_initial.LogHidden, _initial.LogOverlayWidth);
                    RestoreColumnVisibility();
                }
                finally
                {
                    _loading = wasLoading;
                }
                _dirty = true;
                if (!_closed) UpdateFooterState();
                throw;
            }

            // 审查 N1：应用之后**取消**不该把界面回滚到"打开窗口时"（库已是新值）；
            // 验收基线改为本次提交的快照——之后取消只会撤销"应用之后又改的那部分"。
            _initial = snapshot.Clone();
            _hasAppliedChanges = true;
            if (ShouldClearDirtyAfterSave(_editVersion, savedVersion))
            {
                _previewTimer.Stop();
                _dirty = false;
            }
            if (!_closed)
            {
                RefreshMyDsidsUi();
                UpdateFooterState();
            }
        }

        if (!_closed) UpdateDerivedHints();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_applying)
        {
            e.Cancel = true;
            Title = Strings.Settings_Title_Applying;
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _aboutSync.Dispose();
        Tabs.SelectionChanged -= OnTabsSelectionChanged;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _previewTimer.Stop();

        // 审查 N6：没改过就别回滚（否则行高/布局/列宽会白跳一下）；
        // 审查 N1：改过且没点确定/应用 → 回滚到"最后一次持久化的基线"（初始值或上次应用的值）。
        if (!_applied && _dirty)
        {
            _vm.ApplySettings(_initial, persist: false);
            _owner.ApplySettingsLayout(_initial.LogHidden, _initial.LogOverlayWidth);
            RestoreColumnVisibility();
        }

        base.OnClosed(e);
    }

    // ── 列表项模型 ──────────────────────────────────────────────────────────

    private sealed class RootItem : ObservableObject
    {
        private bool _includeInStartup;
        private bool _includeInChanges;
        private bool _showInLibrary;

        public RootItem(
            ScanRootRow row,
            string label,
            int packages,
            bool includeInStartup,
            bool includeInChanges,
            bool showInLibrary)
        {
            Row = row;
            Label = label;
            Packages = packages;
            _includeInStartup = includeInStartup;
            _includeInChanges = includeInChanges;
            _showInLibrary = showInLibrary;
        }

        public ScanRootRow Row { get; }
        public string Label { get; }
        public int Packages { get; }

        public bool IncludeInStartup
        {
            get => _includeInStartup;
            set => SetProperty(ref _includeInStartup, value);
        }

        public bool IncludeInChanges
        {
            get => _includeInChanges;
            set => SetProperty(ref _includeInChanges, value);
        }

        public bool ShowInLibrary
        {
            get => _showInLibrary;
            set => SetProperty(ref _showInLibrary, value);
        }

        public string Display => Strings.Format(nameof(Strings.Settings_Scan_RootItemFormat), Label, Row.Path, Packages);

        public override string ToString() => Display;
    }

    private sealed class StatsRootCheckItem : ObservableObject
    {
        private bool _isSelected;

        public StatsRootCheckItem(long rootId, string label, string path, string summaryText, bool isSelected)
        {
            RootId = rootId;
            Label = label;
            ToolTipText = string.IsNullOrWhiteSpace(path) ? label : path;
            SummaryText = summaryText;
            _isSelected = isSelected;
        }

        public long RootId { get; }
        public string Label { get; }
        public string ToolTipText { get; }
        public string SummaryText { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    private sealed record StatsBucketRowItem(
        string Label,
        string CountText,
        string RatioText,
        string FileSizeText,
        string AppSizeText);

    private sealed class FieldItem : ObservableObject
    {
        private bool _visible;

        public FieldItem(DeviceInfoField field, bool visible)
        {
            Field = field;
            _visible = visible;
        }

        public DeviceInfoField Field { get; }

        public string Name => Field switch
        {
            DeviceInfoField.Name => Strings.Settings_Device_FieldName,
            DeviceInfoField.Product => Strings.Settings_Device_FieldProduct,
            DeviceInfoField.Version => Strings.Settings_Device_FieldVersion,
            DeviceInfoField.Capacity => Strings.Settings_Device_FieldCapacity,
            DeviceInfoField.Color => Strings.Settings_Device_FieldColor,
            DeviceInfoField.BatteryHealth => Strings.Settings_Device_FieldBatteryHealth,
            DeviceInfoField.Ecid => "ECID",
            _ => Field.ToString(),
        };

        public bool Visible
        {
            get => _visible;
            set => SetProperty(ref _visible, value);
        }
    }

    private sealed class QueueFieldItem : ObservableObject
    {
        private bool _visible;

        public QueueFieldItem(QueueColumn column, bool visible)
        {
            Column = column;
            _visible = visible;
        }

        public QueueColumn Column { get; }
        public string Name => QueueColumnHeader(Column);

        private static string QueueColumnHeader(QueueColumn column) => column switch
        {
            QueueColumn.Status => Strings.Settings_Queue_ColStatus,
            QueueColumn.Note => Strings.Settings_Queue_ColNote,
            QueueColumn.Name => Strings.Main_Column_Name,
            QueueColumn.Version => Strings.Main_Column_Version,
            QueueColumn.InstalledSize => Strings.Settings_Queue_ColInstalledSize,
            QueueColumn.BundleId => "BundleId",
            QueueColumn.FilePath => Strings.Main_Column_FilePath,
            QueueColumn.Origin => Strings.Main_Column_Origin,
            QueueColumn.MinOs => Strings.Main_Column_MinOs,
            QueueColumn.DeviceFamily => Strings.Main_Column_DeviceFamily,
            _ => column.ToString(),
        };

        public bool Visible
        {
            get => _visible;
            set => SetProperty(ref _visible, value);
        }
    }
}

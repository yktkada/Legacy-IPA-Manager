using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IdeviceIndex.Resources;
using Microsoft.Win32;

namespace IdeviceIndex;

internal partial class IndexImportWindow : Window
{
    private readonly string _programDir;
    private readonly string? _currentDbPath;
    private readonly bool _currentIsExternal;
    private readonly string? _settingsPath;
    private readonly Action<string>? _onImported;

    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _closed;
    private bool _userTouchedJsonMode;

    public string? ImportedDbPath { get; private set; }

    public IndexImportWindow(
        string? programDir = null,
        string? currentDbPath = null,
        bool currentIsExternal = false,
        string? settingsPath = null,
        Action<string>? onImported = null,
        Window? owner = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        Owner = owner;
        _programDir = string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir;
        _currentDbPath = string.IsNullOrWhiteSpace(currentDbPath) ? null : currentDbPath;
        _currentIsExternal = currentIsExternal;
        _settingsPath = settingsPath;
        _onImported = onImported;

        // Avoid synchronous File.Exists on the UI thread (P2-index-new-1); refine after Loaded in Task.Run.
        var hasBaseHint = !string.IsNullOrWhiteSpace(_currentDbPath);
        JsonIncrementalRadio.IsChecked = hasBaseHint;
        JsonFullReplaceRadio.IsChecked = !hasBaseHint;

        JsonIncrementalRadio.Checked += (_, _) => _userTouchedJsonMode = true;
        JsonFullReplaceRadio.Checked += (_, _) => _userTouchedJsonMode = true;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: import CTS already disposed */ }
            _cts?.Dispose();
            _cts = null;
        };

        UpdateModePanels();
        UpdateRemoteButtonState();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var savedUrlTask = Task.Run(() => IndexerSettings.LoadUpdateUrl(_settingsPath));
            var dbExistsTask = !string.IsNullOrWhiteSpace(_currentDbPath)
                ? Task.Run(() =>
                {
                    try { return File.Exists(_currentDbPath); } catch { return false; }
                })
                : Task.FromResult(false);

            await Task.WhenAll(savedUrlTask, dbExistsTask);
            var savedUrl = await savedUrlTask;
            var hasBaseDb = await dbExistsTask;
            if (_closed) return;

            if (string.IsNullOrWhiteSpace(UpdateUrlBox.Text) && !string.IsNullOrWhiteSpace(savedUrl))
                UpdateUrlBox.Text = savedUrl;
            UpdateInsecureUrlWarning();

            if (!_userTouchedJsonMode && !_running)
            {
                JsonIncrementalRadio.IsChecked = hasBaseDb;
                JsonFullReplaceRadio.IsChecked = !hasBaseDb;
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
                ImportStatusText.Text = ex.Message;
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_running) return;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: import CTS already disposed */ }
        e.Cancel = true;
    }

    private void OnFilePathChanged(object sender, TextChangedEventArgs e) => UpdateModePanels();

    private void OnUpdateUrlChanged(object sender, TextChangedEventArgs e)
    {
        UpdateModePanels();
        UpdateRemoteButtonState();
        UpdateInsecureUrlWarning();
    }

    private void OnFilePathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!_running && !_closed && !string.IsNullOrWhiteSpace(FilePathBox.Text))
            OnImportClick(sender, e);
    }

    private void OnUpdateUrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!_running && !_closed && !string.IsNullOrWhiteSpace(UpdateUrlBox.Text))
            OnDownloadUpdateClick(sender, e);
    }

    private void OnAllowInsecureUpdateChanged(object sender, RoutedEventArgs e) => UpdateInsecureUrlWarning();

    private void UpdateInsecureUrlWarning()
    {
        if (InsecureUrlWarningText is null || AllowInsecureUpdateCheck is null) return;
        var url = (UpdateUrlBox.Text ?? "").Trim();
        var isHttp = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        var isRawDb = ExternalLinkOpener.TryCreateSafeHttpUri(url, out var uri) && uri is not null &&
                      Path.GetFileName(uri.AbsolutePath).EndsWith(".db", StringComparison.OrdinalIgnoreCase);
        InsecureUrlWarningText.Visibility = isHttp || isRawDb || AllowInsecureUpdateCheck.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateModePanels()
    {
        var path = (FilePathBox.Text ?? "").Trim();
        var hasUrl = !string.IsNullOrWhiteSpace(UpdateUrlBox.Text);
        var isDb = path.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
        DbModePanel.Visibility = isDb ? Visibility.Visible : Visibility.Collapsed;
        JsonModePanel.Visibility = (!isDb || hasUrl) ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.IsEnabled = !_running && path.Length > 0;
    }

    private void UpdateRemoteButtonState()
    {
        var url = (UpdateUrlBox.Text ?? "").Trim();
        DownloadUpdateButton.IsEnabled = !_running && url.Length > 0;
    }

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        try
        {
            var currentText = FilePathBox.Text;
            var initialDir = await Task.Run(() => ResolveInitialBrowseDirectory(currentText, _programDir));
            if (_closed || _running) return;

            var dialog = new OpenFileDialog
            {
                Title = Strings.Import_DialogTitle,
                Filter = Strings.Import_FileFilter,
                CheckFileExists = true,
                InitialDirectory = initialDir,
            };
            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
                FilePathBox.Text = dialog.FileName;
        }
        catch (Exception ex)
        {
            if (!_closed)
                ImportStatusText.Text = ex.Message;
        }
    }

    private static string ResolveInitialBrowseDirectory(string? currentText, string programDir)
    {
        if (!string.IsNullOrWhiteSpace(currentText))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(currentText.Trim()));
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    return dir;
            }
            catch
            {
                // Fall back to program directory
            }
        }
        try
        {
            return Directory.Exists(programDir) ? programDir : AppContext.BaseDirectory;
        }
        catch
        {
            return AppContext.BaseDirectory;
        }
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (_running || _closed) return;
        var sourcePath = (FilePathBox.Text ?? "").Trim();
        if (sourcePath.Length == 0) return;

        await RunImportTaskAsync(async (progress, ct) =>
        {
            if (sourcePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            {
                var copy = DbCopyRadio.IsChecked == true;
                var validation = await IndexImporter.ImportDatabaseFileAsync(
                    sourcePath,
                    _programDir,
                    copy,
                    _settingsPath,
                    ct);

                var resultingDbPath = copy
                    ? IndexImporter.DefaultDbPath(_programDir)
                    : Path.GetFullPath(sourcePath);

                return (
                    resultingDbPath,
                    Strings.Format(nameof(Strings.Import_SuccessDbFormat), validation.EntryCount));
            }

            var mode = JsonIncrementalRadio.IsChecked == true
                ? IndexImportMode.Incremental
                : IndexImportMode.FullReplace;
            var options = new IndexImportOptions(
                mode,
                MergeSources: MergeSourcesCheck.IsChecked == true,
                VerifyBaseRevision: VerifyBaseRevisionCheck.IsChecked == true);

            var targetDbPath = IndexImporter.DefaultDbPath(_programDir);
            var externalSeed = mode == IndexImportMode.Incremental && _currentIsExternal
                ? _currentDbPath
                : null;

            var result = await IndexImporter.ImportJsonAsync(
                sourcePath,
                targetDbPath,
                options,
                externalSeed,
                progress,
                ct);

            // A3-08: 数据库已成功写入后，清理自定义路径只是 best-effort，失败不得把成功导入误报为失败。
            await Task.Run(() =>
            {
                try { IndexerSettings.SaveCustomDbPath("", _settingsPath); }
                catch (Exception ex) { App.LogIndexDiagnostic("IndexImportWindow", $"SaveCustomDbPath failed: {ex.Message}"); }
            });
            return (
                result.TargetDbPath,
                Strings.Format(
                    nameof(Strings.Import_SuccessJsonFormat),
                    result.TotalEntries,
                    result.UpsertedCount,
                    result.DeletedCount));
        });
    }

    private async void OnDownloadUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_running || _closed) return;
        var url = (UpdateUrlBox.Text ?? "").Trim();
        if (url.Length == 0) return;

        var allowInsecure = AllowInsecureUpdateCheck.IsChecked == true;
        var isPlainHttp = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (isPlainHttp && !allowInsecure)
        {
            ImportStatusText.Text = Strings.Import_Error_InsecureHttpRejected;
            UpdateInsecureUrlWarning();
            return;
        }

        var mode = JsonIncrementalRadio.IsChecked == true
            ? IndexImportMode.Incremental
            : IndexImportMode.FullReplace;
        var mergeSources = MergeSourcesCheck.IsChecked == true;
        var verifyBaseRevision = VerifyBaseRevisionCheck.IsChecked == true;

        // A3-03: 第一个 await 之前不得再有任何异步工作；Sync 入口内由 RunImportTaskAsync 同步置 _running 守卫并禁用按钮。
        // SEC-11: 不持久化明文 http:// 更新地址（除非用户显式勾选允许）；持久化移入任务体内，作为 best-effort。
        await RunImportTaskAsync(async (progress, ct) =>
        {
            if (!isPlainHttp || allowInsecure)
            {
                await Task.Run(() =>
                {
                    try { IndexerSettings.SaveUpdateUrl(url, _settingsPath); }
                    catch (Exception ex) { App.LogIndexDiagnostic("IndexImportWindow", $"SaveUpdateUrl failed: {ex.Message}"); }
                });
            }

            var result = await IndexImporter.DownloadAndApplyUpdateAsync(
                url,
                _programDir,
                _currentDbPath,
                mode,
                mergeSources,
                _settingsPath,
                progress,
                ct,
                verifyBaseRevision: verifyBaseRevision,
                allowInsecureHttp: allowInsecure,
                allowUnverifiedDb: allowInsecure);

            return (
                result.TargetDbPath,
                Strings.Format(
                    nameof(Strings.Import_SuccessJsonFormat),
                    result.TotalEntries,
                    result.UpsertedCount,
                    result.DeletedCount));
        });
    }

    private async Task RunImportTaskAsync(
        Func<IProgress<IndexImportProgress>, CancellationToken, Task<(string DbPath, string Summary)>> work)
    {
        // A3-03: 重入守卫；正在运行的任务绝不复用/Dispose 其 CTS。
        if (_running || _closed) return;

        _running = true;
        var cts = new CancellationTokenSource();
        _cts = cts;
        SetBusyUi(true);
        ImportProgressBar.IsIndeterminate = true;
        ImportProgressBar.Value = 0;

        var progress = new Progress<IndexImportProgress>(p =>
        {
            if (_closed) return;
            if (!string.IsNullOrWhiteSpace(p.Message))
                ImportStatusText.Text = p.Message;
            else if (p.TotalCount is > 0)
            {
                ImportProgressBar.IsIndeterminate = false;
                ImportProgressBar.Value = Math.Min(99d, 100d * p.ProcessedCount / p.TotalCount.Value);
                ImportStatusText.Text = Strings.Format(
                    nameof(Strings.Import_ProgressFormat), p.ProcessedCount, p.TotalCount.Value);
            }
            else
            {
                ImportProgressBar.IsIndeterminate = true;
                ImportStatusText.Text = Strings.Format(
                    nameof(Strings.Import_ProgressCountFormat), p.ProcessedCount);
            }
        });

        try
        {
            var (resultingDbPath, summary) = await work(progress, cts.Token);
            if (_closed) return;

            ImportProgressBar.IsIndeterminate = false;
            ImportProgressBar.Value = 100;
            ImportStatusText.Text = summary;

            ImportedDbPath = resultingDbPath;
            _running = false;
            _onImported?.Invoke(resultingDbPath);
            if (IsVisible)
            {
                try { DialogResult = true; } catch (InvalidOperationException) { /* best-effort: window already closing when setting DialogResult */ }
                Close();
            }
        }
        catch (OperationCanceledException)
        {
            ImportProgressBar.IsIndeterminate = false;
            ImportProgressBar.Value = 0;
            ImportStatusText.Text = Strings.Import_Cancelled;
        }
        catch (Exception ex)
        {
            ImportProgressBar.IsIndeterminate = false;
            ImportProgressBar.Value = 0;
            ImportStatusText.Text = ex.Message;
        }
        finally
        {
            _running = false;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            // 仅在本任务结束后释放自己的 CTS，避免误释放仍在运行的旧 CTS。
            cts.Dispose();
            if (!_closed)
                SetBusyUi(false);
        }
    }

    private void OnCancelOrCloseClick(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: import CTS already disposed */ }
            CancelCloseButton.IsEnabled = false;
            return;
        }
        Close();
    }

    private void SetBusyUi(bool busy)
    {
        FilePathBox.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        UpdateUrlBox.IsEnabled = !busy;
        AllowInsecureUpdateCheck.IsEnabled = !busy;
        DbModePanel.IsEnabled = !busy;
        JsonModePanel.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(FilePathBox.Text);
        DownloadUpdateButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(UpdateUrlBox.Text);
        CancelCloseButton.IsEnabled = true;
        CancelCloseButton.Content = busy ? Strings.Import_CancelButton : Strings.Import_CloseButton;
    }
}

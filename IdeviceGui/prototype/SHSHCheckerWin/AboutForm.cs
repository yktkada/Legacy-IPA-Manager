using System.Globalization;
using IdeviceShared;

namespace SHSHCheckerWin;

internal sealed class AboutForm : Form
{
    private readonly Action<UpdaterStateSnapshot>? _onUpdateStateChanged;
    private readonly Panel _updateBanner;
    private readonly Label _updateAvailableLabel;
    private readonly Button _openReleaseButton;
    private readonly Label _storeManagedLabel;
    private readonly TableLayoutPanel _actionsPanel;
    private readonly Button _checkNowButton;
    private readonly Button _openUpdaterSettingsButton;
    private readonly Label _updateStatusLabel;
    private readonly Label _lastCheckedLabel;

    private readonly List<IDisposable> _ownedResources = new();
    private readonly AboutSyncCoordinator _aboutSync = new();
    private UpdaterStateSnapshot? _latestState;
    private bool _closed;

    public AboutForm(
        UpdaterStateSnapshot? initialState,
        Action<UpdaterStateSnapshot>? onUpdateStateChanged)
    {
        _latestState = initialState;
        _aboutSync.SeedRevision(_latestState?.StateRevision);
        _onUpdateStateChanged = onUpdateStateChanged;

        Text = Strings.Get("K193");
        Icon = AppIcon.Load();
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(440, 0);
        var bodyFont = new Font("Microsoft YaHei UI", 9F);
        _ownedResources.Add(bodyFont);
        Font = bodyFont;

        var root = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(18, 16, 18, 16),
            MinimumSize = new Size(420, 0),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 14),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 54));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var iconBitmap = Icon?.ToBitmap();
        if (iconBitmap is not null)
            _ownedResources.Add(iconBitmap);
        var iconBox = new PictureBox
        {
            Size = new Size(42, 42),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = iconBitmap,
            Margin = new Padding(0, 2, 12, 0),
        };
        header.Controls.Add(iconBox, 0, 0);

        var titleStack = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
        };
        titleStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        titleStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var titleFont = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold);
        _ownedResources.Add(titleFont);
        titleStack.Controls.Add(new Label
        {
            Text = Strings.Get("K173"),
            AutoSize = true,
            Font = titleFont,
            Margin = new Padding(0, 0, 0, 3),
        }, 0, 0);
        titleStack.Controls.Add(new Label
        {
            Text = Strings.Format("K194", UpdaterClient.GetCurrentAppVersion()),
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = Padding.Empty,
        }, 0, 1);
        header.Controls.Add(titleStack, 1, 0);
        root.Controls.Add(header, 0, 0);

        _updateBanner = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(380, 40),
            BackColor = Color.FromArgb(0xE8, 0xF3, 0xFF),
            BorderStyle = BorderStyle.FixedSingle,
            Visible = false,
            Margin = new Padding(0, 0, 0, 12),
            Padding = new Padding(10, 6, 10, 6),
        };
        _openReleaseButton = new Button
        {
            Text = Strings.Get("K203"),
            AutoSize = true,
            MinimumSize = new Size(88, 28),
            Dock = DockStyle.Right,
            UseVisualStyleBackColor = true,
        };
        _openReleaseButton.Click += (_, _) => OpenReleasePage();
        var updateBannerFont = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        _ownedResources.Add(updateBannerFont);
        _updateAvailableLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = updateBannerFont,
            ForeColor = Color.FromArgb(0x0F, 0x4C, 0x81),
        };
        _updateBanner.Controls.Add(_updateAvailableLabel);
        _updateBanner.Controls.Add(_openReleaseButton);
        root.Controls.Add(_updateBanner, 0, 1);

        _storeManagedLabel = new Label
        {
            Text = Strings.Get("K206"),
            AutoSize = true,
            MaximumSize = new Size(390, 0),
            ForeColor = Color.DimGray,
            Visible = false,
            Margin = new Padding(0, 0, 0, 12),
        };
        root.Controls.Add(_storeManagedLabel, 0, 2);

        _actionsPanel = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 0, 0, 14),
        };
        _actionsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _actionsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _actionsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var buttonRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8),
        };
        _checkNowButton = new Button
        {
            Text = Strings.Get("K197"),
            AutoSize = true,
            MinimumSize = new Size(96, 30),
            Padding = new Padding(12, 3, 12, 3),
            Margin = Padding.Empty,
            UseVisualStyleBackColor = true,
        };
        _checkNowButton.Click += async (_, _) => await CheckNowAsync();
        _openUpdaterSettingsButton = new Button
        {
            Text = Strings.Get("K198"),
            AutoSize = true,
            MinimumSize = new Size(96, 30),
            Padding = new Padding(12, 3, 12, 3),
            Margin = new Padding(10, 0, 0, 0),
            UseVisualStyleBackColor = true,
        };
        _openUpdaterSettingsButton.Click += async (_, _) => await OpenUpdaterSettingsAsync();
        buttonRow.Controls.Add(_checkNowButton);
        buttonRow.Controls.Add(_openUpdaterSettingsButton);
        _actionsPanel.Controls.Add(buttonRow, 0, 0);

        _updateStatusLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(390, 0),
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 2, 0, 3),
        };
        _lastCheckedLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(390, 0),
            ForeColor = Color.DimGray,
            Margin = Padding.Empty,
        };
        _actionsPanel.Controls.Add(_updateStatusLabel, 0, 1);
        _actionsPanel.Controls.Add(_lastCheckedLabel, 0, 2);
        root.Controls.Add(_actionsPanel, 0, 3);

        var closeBar = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 4, 0, 0),
        };
        var closeButton = new Button
        {
            Text = Strings.Get("K209"),
            AutoSize = true,
            MinimumSize = new Size(88, 30),
            Padding = new Padding(14, 3, 14, 3),
            Margin = Padding.Empty,
            DialogResult = DialogResult.Cancel,
            UseVisualStyleBackColor = true,
        };
        closeBar.Controls.Add(closeButton);
        root.Controls.Add(closeBar, 0, 4);
        CancelButton = closeButton;

        Controls.Add(root);

        var isStore = UpdaterClient.IsPackagedStoreMode();
        _actionsPanel.Visible = !isStore;
        _storeManagedLabel.Visible = isStore;
        ApplyState(_latestState);

        Shown += (_, _) => _ = RefreshFromDaemonAsync(ignoreThrottle: true);
        Activated += (_, _) => _ = RefreshFromDaemonAsync(ignoreThrottle: false);
        FormClosed += (_, _) =>
        {
            _closed = true;
            _aboutSync.Dispose();
            foreach (var res in _ownedResources)
            {
                res.Dispose();
            }
            _ownedResources.Clear();
        };
    }

    private Task RefreshFromDaemonAsync(bool ignoreThrottle)
    {
        if (_closed || UpdaterClient.IsPackagedStoreMode())
            return Task.CompletedTask;

        return _aboutSync.RunRefreshAsync(RefreshFromDaemonCoreAsync, ignoreThrottle: ignoreThrottle);
    }

    private async Task RefreshFromDaemonCoreAsync()
    {
        if (_closed || IsDisposed || UpdaterClient.IsPackagedStoreMode())
            return;

        try
        {
            var resp = await UpdaterClient.GetStateAsync().ConfigureAwait(true);
            if (_closed || IsDisposed || !resp.Ok || resp.State is null)
                return;
            if (!_aboutSync.TryAcceptRevision(resp.State.StateRevision))
                return;

            _latestState = resp.State;
            _onUpdateStateChanged?.Invoke(resp.State);
            ApplyState(resp.State);
        }
        catch
        {
            // best-effort sync
        }
    }

    private async Task CheckNowAsync()
    {
        if (_closed || IsDisposed)
            return;

        _checkNowButton.Enabled = false;
        _updateStatusLabel.Text = Strings.Get("K199");
        try
        {
            var resp = await UpdaterClient.CheckNowAsync().ConfigureAwait(true);
            if (_closed || IsDisposed)
                return;

            if (!resp.Ok || resp.State is null)
            {
                _updateBanner.Visible = false;
                _updateStatusLabel.Text = Strings.Format("K202", resp.Error ?? "");
                return;
            }
            if (!_aboutSync.TryAcceptRevision(resp.State.StateRevision))
                return;

            _latestState = resp.State;
            _onUpdateStateChanged?.Invoke(resp.State);
            ApplyState(resp.State);
        }
        catch (Exception ex)
        {
            if (!_closed && !IsDisposed)
                _updateStatusLabel.Text = Strings.Format("K202", ex.Message);
        }
        finally
        {
            if (!_closed && !IsDisposed)
                _checkNowButton.Enabled = true;
        }
    }

    private async Task OpenUpdaterSettingsAsync()
    {
        var lang = Strings.ForceEnglish ? "en" : "zh-CN";
        var (ok, err) = await UpdaterClient.TryLaunchSettingsWindowAsync(language: lang).ConfigureAwait(true);
        if (!ok && !_closed && !IsDisposed)
            _updateStatusLabel.Text = Strings.Format("K204", err ?? "");
    }

    private void OpenReleasePage()
    {
        var url = _latestState?.LastResult?.ReleaseUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = _latestState?.Config.Url;
        if (string.IsNullOrWhiteSpace(url))
            url = UpdaterConfig.DefaultUrl;

        _ = OpenReleasePageCoreAsync(url);
    }

    private async Task OpenReleasePageCoreAsync(string url)
    {
        var (ok, err) = await UpdaterClient.TryOpenReleasePageAsync(url, openProgram: null).ConfigureAwait(true);
        if (!ok && !_closed && !IsDisposed && !string.IsNullOrWhiteSpace(err))
            _updateStatusLabel.Text = err;
    }

    private void ApplyState(UpdaterStateSnapshot? state)
    {
        if (UpdaterClient.IsPackagedStoreMode())
        {
            _updateBanner.Visible = false;
            _lastCheckedLabel.Text = "";
            return;
        }

        if (state is null)
        {
            _updateBanner.Visible = false;
            _lastCheckedLabel.Text = "";
            return;
        }

        _lastCheckedLabel.Text = state.LastCheckedUtc is null
            ? ""
            : Strings.Format(
                "K205",
                state.LastCheckedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        var result = state.LastResult;
        if (result is null)
        {
            _updateBanner.Visible = false;
            return;
        }

        if (!result.Ok)
        {
            _updateBanner.Visible = false;
            _updateStatusLabel.Text = Strings.Format("K202", result.ErrorMessage ?? "");
            return;
        }

        if (result.IsUpdateAvailable && !string.IsNullOrWhiteSpace(result.LatestVersion))
        {
            _updateAvailableLabel.Text = Strings.Format("K201", result.LatestVersion);
            _updateBanner.Visible = true;
            _updateStatusLabel.Text = "";
        }
        else
        {
            _updateBanner.Visible = false;
            _updateStatusLabel.Text = Strings.Format("K200", result.CurrentVersion);
        }
    }
}

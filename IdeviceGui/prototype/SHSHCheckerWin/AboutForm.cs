using System.Globalization;

namespace SHSHCheckerWin;

internal sealed class AboutForm : Form
{
    private readonly Action<UpdaterStateSnapshot>? _onUpdateStateChanged;
    private readonly Panel _updateBanner;
    private readonly Label _updateAvailableLabel;
    private readonly Button _openReleaseButton;
    private readonly Label _storeManagedLabel;
    private readonly Panel _actionsPanel;
    private readonly Button _checkNowButton;
    private readonly Button _openUpdaterSettingsButton;
    private readonly Label _updateStatusLabel;
    private readonly Label _lastCheckedLabel;

    private UpdaterStateSnapshot? _latestState;
    private bool _closed;

    public AboutForm(
        UpdaterStateSnapshot? initialState,
        Action<UpdaterStateSnapshot>? onUpdateStateChanged)
    {
        _latestState = initialState;
        _onUpdateStateChanged = onUpdateStateChanged;

        Text = Strings.Get("K193");
        Icon = AppIcon.Load();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(470, 320);
        Font = new Font("Microsoft YaHei UI", 9F);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(16, 14, 16, 14),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 10),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var iconBox = new PictureBox
        {
            Size = new Size(40, 40),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = Icon?.ToBitmap(),
            Margin = new Padding(0, 2, 10, 0),
        };
        header.Controls.Add(iconBox, 0, 0);

        var titleStack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            Dock = DockStyle.Fill,
        };
        titleStack.Controls.Add(new Label
        {
            Text = Strings.Get("K173"),
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 2),
        });
        titleStack.Controls.Add(new Label
        {
            Text = Strings.Format("K194", UpdaterClient.GetCurrentAppVersion()),
            AutoSize = true,
            ForeColor = Color.DimGray,
        });
        header.Controls.Add(titleStack, 1, 0);
        root.Controls.Add(header, 0, 0);

        var descLabel = new Label
        {
            Text = Strings.Get("K195") + Environment.NewLine + Environment.NewLine + Strings.Get("K196"),
            AutoSize = true,
            MaximumSize = new Size(436, 0),
            Margin = new Padding(0, 0, 0, 12),
        };
        root.Controls.Add(descLabel, 0, 1);

        _updateBanner = new Panel
        {
            Dock = DockStyle.Top,
            Height = 38,
            BackColor = Color.FromArgb(0xE8, 0xF3, 0xFF),
            BorderStyle = BorderStyle.FixedSingle,
            Visible = false,
            Margin = new Padding(0, 0, 0, 10),
            Padding = new Padding(8, 5, 8, 5),
        };
        _openReleaseButton = new Button
        {
            Text = Strings.Get("K203"),
            AutoSize = true,
            Dock = DockStyle.Right,
            UseVisualStyleBackColor = true,
        };
        _openReleaseButton.Click += (_, _) => OpenReleasePage();
        _updateAvailableLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            ForeColor = Color.FromArgb(0x0F, 0x4C, 0x81),
        };
        _updateBanner.Controls.Add(_updateAvailableLabel);
        _updateBanner.Controls.Add(_openReleaseButton);
        root.Controls.Add(_updateBanner, 0, 2);

        _storeManagedLabel = new Label
        {
            Text = Strings.Get("K206"),
            AutoSize = true,
            MaximumSize = new Size(436, 0),
            ForeColor = Color.DimGray,
            Visible = false,
            Margin = new Padding(0, 0, 0, 10),
        };
        root.Controls.Add(_storeManagedLabel, 0, 3);

        _actionsPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            Dock = DockStyle.Fill,
        };
        var buttonRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        _checkNowButton = new Button
        {
            Text = Strings.Get("K197"),
            AutoSize = true,
            Padding = new Padding(10, 3, 10, 3),
            UseVisualStyleBackColor = true,
        };
        _checkNowButton.Click += async (_, _) => await CheckNowAsync();
        _openUpdaterSettingsButton = new Button
        {
            Text = Strings.Get("K198"),
            AutoSize = true,
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(8, 0, 0, 0),
            UseVisualStyleBackColor = true,
        };
        _openUpdaterSettingsButton.Click += async (_, _) => await OpenUpdaterSettingsAsync();
        buttonRow.Controls.Add(_checkNowButton);
        buttonRow.Controls.Add(_openUpdaterSettingsButton);
        _actionsPanel.Controls.Add(buttonRow);

        _updateStatusLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(436, 0),
            ForeColor = Color.DimGray,
            Margin = new Padding(0, 2, 0, 2),
        };
        _lastCheckedLabel = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(436, 0),
            ForeColor = Color.DimGray,
        };
        _actionsPanel.Controls.Add(_updateStatusLabel);
        _actionsPanel.Controls.Add(_lastCheckedLabel);
        root.Controls.Add(_actionsPanel, 0, 4);

        var closeBar = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Bottom,
            AutoSize = true,
        };
        var closeButton = new Button
        {
            Text = Strings.Get("K209"),
            AutoSize = true,
            Padding = new Padding(14, 4, 14, 4),
            DialogResult = DialogResult.Cancel,
            UseVisualStyleBackColor = true,
        };
        closeBar.Controls.Add(closeButton);
        root.Controls.Add(closeBar, 0, 5);
        CancelButton = closeButton;

        Controls.Add(root);

        var isStore = UpdaterClient.IsPackagedStoreMode();
        _actionsPanel.Visible = !isStore;
        _storeManagedLabel.Visible = isStore;
        ApplyState(_latestState);

        Shown += (_, _) => _ = RefreshFromDaemonAsync();
        Activated += (_, _) => _ = RefreshFromDaemonAsync();
        FormClosed += (_, _) => _closed = true;
    }

    private async Task RefreshFromDaemonAsync()
    {
        if (_closed || UpdaterClient.IsPackagedStoreMode())
            return;

        try
        {
            var resp = await UpdaterClient.GetStateAsync().ConfigureAwait(true);
            if (_closed || IsDisposed || !resp.Ok || resp.State is null)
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

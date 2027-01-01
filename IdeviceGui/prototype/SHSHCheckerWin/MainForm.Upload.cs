using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SHSHCheckerWin.Core;

namespace SHSHCheckerWin;

/// <summary>
/// 上传区（窗口底部一行）：选本地 shsh 文件 → 自动解析 ECID/机型/iOS 并显示在路径旁 → 上传到爱思服务器。
/// </summary>
public sealed partial class MainForm
{
    private Control BuildUploadPanel()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 2,
            Margin = new Padding(0),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var label = new Label
        {
            Text = Strings.Get("K079"),
            AutoSize = true,
            Margin = new Padding(3, 7, 6, 3),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        grid.Controls.Add(label, 0, 0);

        var fileCell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
        };
        fileCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        fileCell.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _upFileBox.Dock = DockStyle.Fill;
        _upFileBox.PlaceholderText = string.Empty;
        fileCell.Controls.Add(_upFileBox, 0, 0);

        _upBrowseButton.Text = Strings.Get("K080");
        _upBrowseButton.AutoSize = true;
        _upBrowseButton.Margin = new Padding(6, 0, 0, 0);
        fileCell.Controls.Add(_upBrowseButton, 1, 0);

        grid.Controls.Add(fileCell, 1, 0);

        _upButton.Text = Strings.Get("K081");
        _upButton.AutoSize = true;
        _upButton.Enabled = false;
        _upButton.Margin = new Padding(8, 0, 0, 0);
        grid.Controls.Add(_upButton, 2, 0);

        // 解析结果显示在文件路径旁边（单行，超出省略）
        _upStatusLabel.AutoSize = false;
        _upStatusLabel.Dock = DockStyle.Fill;
        _upStatusLabel.AutoEllipsis = true;
        _upStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _upStatusLabel.ForeColor = Color.DimGray;
        _upStatusLabel.Margin = new Padding(10, 8, 3, 0);
        grid.Controls.Add(_upStatusLabel, 4, 0);

        // 底部提示
        var hints = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(3, 2, 3, 0),
        };
        hints.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        hints.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        hints.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var hintModern = new Label
        {
            Text = Strings.Get("K082"),
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0),
        };
        hints.Controls.Add(hintModern, 0, 0);

        var hintLegacy = new Label
        {
            Text = Strings.Get("K083"),
            AutoSize = true,
            ForeColor = Color.DimGray,
            Margin = new Padding(0),
        };
        hints.Controls.Add(hintLegacy, 0, 1);

        var hintKeep = new Label
        {
            Text = Strings.Get("K084"),
            AutoSize = true,
            ForeColor = Color.FromArgb(0xC0, 0x00, 0x00),
            Margin = new Padding(0),
        };
        hints.Controls.Add(hintKeep, 0, 2);

        grid.Controls.Add(hints, 0, 1);
        grid.SetColumnSpan(hints, 5);

        Resize += (_, _) => _upStatusLabel.Invalidate();
        return grid;
    }

    /// <summary>去掉首尾空白与引号（资源管理器「复制为路径」会带引号）。</summary>
    private static string NormalizePath(string? raw) => UploadPathResolver.NormalizePath(raw);

    private void BrowseUploadFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = Strings.Get("K085"),
            Filter = Strings.Get("K086"),
            CheckFileExists = true,
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        SetUploadSelection(dialog.FileNames);
    }

    internal Task InspectUploadSelectionNowForTestAsync() => RefreshUploadSelectionAsync();

    /// <summary>输入框失焦：内容与上次成功解析的不同就重新解析（失败不缓存，允许再试，I-5）；多选摘要串不再反解析。</summary>
    private void OnUploadFileBoxLeave()
    {
        _uploadInputTimer.Stop();
        if (_showingSelectionSummary)
        {
            return;
        }
        _ = ResolveUploadInputAsync(force: false);
    }

    /// <summary>
    /// Enter 在单行 TextBox 里不是输入键，默认会走 Form.ProcessDialogKey 命中 AcceptButton（触发查询）。
    /// 这里优先拦下：输入框有焦点时 Enter = 解析/扫描上传路径（I-1）。
    /// </summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Enter && _upFileBox.Focused && !_busy)
        {
            _uploadInputTimer.Stop();
            if (!_showingSelectionSummary)
            {
                _ = ResolveUploadInputAsync(force: true);
            }
            return true;
        }

        return base.ProcessDialogKey(keyData);
    }

    /// <summary>
    /// 后台解析输入（检查路径/扫描文件夹都可能阻塞，尤其 UNC）：避免 UI 线程卡死（I-3/I-4）。
    /// 支持单文件、带引号路径、多路径、文件夹（含网络共享）。
    /// </summary>
    private async Task ResolveUploadInputAsync(bool force)
    {
        // 注意：这里不能用 NormalizePath 去整串引号，否则 "A";"B" 会被拆坏
        var text = (_upFileBox.Text ?? string.Empty).Trim();

        if (text.Length == 0)
        {
            _uploadResolveToken++;
            _lastResolvedText = string.Empty;
            _uploadFiles.Clear();
            _uploadInfos.Clear();
            _uploadStamps.Clear();
            ResetUploadWatchBackoff();
            SetUploadStatus(string.Empty, Color.DimGray);
            _toolTip.SetToolTip(_upStatusLabel, string.Empty);
            UpdateUploadButton();
            return;
        }

        if (!force && string.Equals(text, _lastResolvedText, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var token = ++_uploadResolveToken;
        SetUploadStatus(Strings.Get("K087"), Color.FromArgb(0x33, 0x33, 0x33));

        List<string> files;
        List<string> problems;
        try
        {
            (files, problems) = await Task.Run(() =>
            {
                var expanded = UploadPathResolver.Expand(text, out var found);
                return (expanded, found);
            });
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed && token == _uploadResolveToken)
            {
                SetUploadStatus(Strings.Get("K088"), Color.Firebrick);
                _toolTip.SetToolTip(_upStatusLabel, ex.Message);
            }

            return;
        }

        if (_closing || IsDisposed || token != _uploadResolveToken)
        {
            return;
        }

        if (files.Count == 0)
        {
            _lastResolvedText = string.Empty; // 失败不缓存，允许重试（I-5）
            _uploadFiles.Clear();
            _uploadInfos.Clear();
            _uploadStamps.Clear();
            SetUploadStatus(problems.Count > 0 ? problems[0] : Strings.Get("K089"), Color.Firebrick);
            _toolTip.SetToolTip(_upStatusLabel, string.Join(Environment.NewLine, problems));
            UpdateUploadButton();
            return;
        }

        _lastResolvedText = text;
        SetUploadSelection(files);
        if (problems.Count > 0)
        {
            _toolTip.SetToolTip(_upStatusLabel, string.Join(Environment.NewLine, problems.Take(10)));
        }
    }

    /// <summary>设置当前选中的文件集合（1 个或多个），并立刻解析。</summary>
    private void SetUploadSelection(IReadOnlyList<string> files)
    {
        _uploadFiles.Clear();
        _uploadFiles.AddRange(files
            .Select(NormalizePath)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase));

        _suppressUploadEvents = true;
        try
        {
            _showingSelectionSummary = _uploadFiles.Count > 1;
            _upFileBox.Text = _uploadFiles.Count switch
            {
                0 => string.Empty,
                1 => _uploadFiles[0],
                _ => Strings.Format("K090", _uploadFiles.Count, Path.GetFileName(_uploadFiles[0])),
            };
        }
        finally
        {
            _suppressUploadEvents = false;
        }

        ResetUploadWatchBackoff();
        _ = RefreshUploadSelectionAsync();
    }

    private bool HasUncUploadPath()
        => _uploadFiles.Any(p => p.StartsWith(@"\\", StringComparison.Ordinal));

    private int BaseUploadWatchIntervalMs()
        => HasUncUploadPath() ? UploadWatchUncMinIntervalMs : UploadWatchBaseIntervalMs;

    private void ResetUploadWatchBackoff()
    {
        _uploadWatchFailureCount = 0;
        if (_closing || IsDisposed)
        {
            return;
        }

        var interval = BaseUploadWatchIntervalMs();
        if (_uploadWatchTimer.Interval != interval)
        {
            _uploadWatchTimer.Interval = interval;
        }
    }

    private void ApplyUploadWatchBackoff()
    {
        if (_uploadWatchFailureCount < UploadWatchBackoffMs.Length)
        {
            _uploadWatchFailureCount++;
        }

        if (_closing || IsDisposed)
        {
            return;
        }

        var nextInterval = Math.Max(BaseUploadWatchIntervalMs(), UploadWatchBackoffMs[_uploadWatchFailureCount - 1]);
        if (_uploadWatchTimer.Interval != nextInterval)
        {
            _uploadWatchTimer.Interval = nextInterval;
        }
    }

    /// <summary>文件指纹：修改时间 + 大小，用来判断缓存是否过期（N-1），同时返回是否发生 IO 错误。</summary>
    private static long TryGetFileStamp(string path, out bool ioFailed)
    {
        ioFailed = false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks ^ info.Length) : 0;
        }
        catch (IOException)
        {
            ioFailed = true;
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            ioFailed = true;
            return 0;
        }
    }

    /// <summary>文件指纹：修改时间 + 大小，用来判断缓存是否过期（N-1）。</summary>
    private static long FileStamp(string path) => TryGetFileStamp(path, out _);

    /// <summary>界面上方选择框里的机型（用于文件名识别不出机型时兜底）。</summary>
    private string? SelectedProductTypeModel()
    {
        if (_productTypeCombo.SelectedItem is ProductTypeChoice { Variant: { } variant })
        {
            return variant.ProductType;
        }

        if (_modelCombo.SelectedItem is DeviceGroup group && group.Variants.Count > 0)
        {
            return group.Variants[0].ProductType;
        }

        return null;
    }

    /// <summary>某个文件是否具备上传条件（缺机型时可用上方选择框兜底）。</summary>
    private bool CanUpload(ShshFileInfo? info)
        => ShshUploadPlanner.TryResolve(info, SelectedProductTypeModel(), out _, out _);

    /// <summary>后台线程解析当前选中的全部文件并计算指纹，再回到 UI 线程刷新状态与按钮（避免 UNC 卡住 UI）。</summary>
    private async Task RefreshUploadSelectionAsync()
    {
        var snapshot = _uploadFiles.ToList();
        var inspectToken = ++_uploadInspectToken;

        if (snapshot.Count == 0)
        {
            _uploadInfos.Clear();
            _uploadStamps.Clear();
            UpdateUploadSummary();
            return;
        }

        List<(ShshFileInfo? Info, long Stamp)> inspected;
        try
        {
            inspected = await Task.Run(() => InspectUploadFilesCore(snapshot));
        }
        catch
        {
            return;
        }

        if (_closing || IsDisposed || inspectToken != _uploadInspectToken || !snapshot.SequenceEqual(_uploadFiles, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        _uploadInfos.Clear();
        _uploadStamps.Clear();
        foreach (var item in inspected)
        {
            _uploadInfos.Add(item.Info);
            _uploadStamps.Add(item.Stamp);
        }

        // 机型优先级：SHSH 文件自带的机型 > 上方选择框。
        // 单文件且文件能识别机型时，把选择框同步过去，避免界面与实际上传参数不一致。
        if (_uploadFiles.Count == 1 && _uploadInfos.Count == 1)
        {
            SyncModelSelectionToFile(_uploadInfos[0]);
        }

        UpdateUploadSummary();
    }

    private static List<(ShshFileInfo? Info, long Stamp)> InspectUploadFilesCore(IReadOnlyList<string> paths)
    {
        var results = new List<(ShshFileInfo? Info, long Stamp)>(paths.Count);
        foreach (var path in paths)
        {
            var stamp = FileStamp(path);
            var info = File.Exists(path) && ShshFileInfo.TryParse(path, out var parsed) ? parsed : null;
            results.Add((info, stamp));
        }

        return results;
    }

    private static (bool Changed, bool Degraded) CheckStampsWithHealth(IReadOnlyList<string> paths, IReadOnlyList<long> cachedStamps)
    {
        if (paths.Count != cachedStamps.Count)
        {
            return (true, false);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var changed = false;
        var hadIoFailure = false;
        for (var i = 0; i < paths.Count; i++)
        {
            var stamp = TryGetFileStamp(paths[i], out var ioFailed);
            if (ioFailed)
            {
                hadIoFailure = true;
            }
            if (stamp != cachedStamps[i])
            {
                changed = true;
            }
        }
        sw.Stop();

        return (changed, hadIoFailure || sw.ElapsedMilliseconds >= UploadWatchSlowThresholdMs);
    }

    private async Task CheckUploadStampsAndRefreshAsync()
    {
        if (_busy || _closing || IsDisposed || _uploadStampChecking || _uploadFiles.Count == 0)
        {
            UpdateUploadButton();
            return;
        }

        _uploadStampChecking = true;
        try
        {
            var files = _uploadFiles.ToList();
            var stamps = _uploadStamps.ToList();
            var inspectToken = _uploadInspectToken;

            var (changed, degraded) = await Task.Run(() => CheckStampsWithHealth(files, stamps));
            if (_closing || IsDisposed || inspectToken != _uploadInspectToken || !files.SequenceEqual(_uploadFiles, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            if (degraded)
            {
                ApplyUploadWatchBackoff();
            }
            else
            {
                ResetUploadWatchBackoff();
            }

            if (changed)
            {
                await RefreshUploadSelectionAsync();
            }
            else
            {
                UpdateUploadButton();
            }
        }
        catch
        {
            ApplyUploadWatchBackoff();
        }
        finally
        {
            _uploadStampChecking = false;
        }
    }

    /// <summary>把上方「机型 / ProductType」同步成 SHSH 文件里的机型（找不到就保持原样）。</summary>
    private void SyncModelSelectionToFile(ShshFileInfo? info)
    {
        if (info is null || string.IsNullOrEmpty(info.ProductType))
        {
            return;
        }

        DeviceGroup? targetGroup = null;
        DeviceModel? targetVariant = null;
        foreach (var item in _modelCombo.Items)
        {
            if (item is not DeviceGroup group)
            {
                continue;
            }

            var variant = group.Variants.FirstOrDefault(v =>
                string.Equals(v.ProductType, info.ProductType, StringComparison.OrdinalIgnoreCase));
            if (variant is null)
            {
                continue;
            }

            targetGroup = group;
            targetVariant = variant;
            break;
        }

        if (targetGroup is null || targetVariant is null
            || (ReferenceEquals(_modelCombo.SelectedItem, targetGroup)
                && _productTypeCombo.SelectedItem is ProductTypeChoice { Variant: { } currentVariant }
                && string.Equals(currentVariant.ProductType, targetVariant.ProductType, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _suppressEvents = true;
        try
        {
            _modelCombo.SelectedItem = targetGroup;
            RebuildProductTypeChoices();
            foreach (var item in _productTypeCombo.Items)
            {
                if (item is ProductTypeChoice { Variant: { } variant }
                    && string.Equals(variant.ProductType, info.ProductType, StringComparison.OrdinalIgnoreCase))
                {
                    _productTypeCombo.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        UpdateModelHint();
    }

    /// <summary>
    /// 只用缓存结果重算状态/tooltip/按钮（不重新读文件）。
    /// 上方机型/ProductType 改变时调用，让“手动选机型兜底”立刻生效。
    /// </summary>
    private void UpdateUploadSummary()
    {
        var problems = new List<string>();
        var ready = 0;
        var manualUsed = new List<string>();

        for (var i = 0; i < _uploadFiles.Count; i++)
        {
            var path = _uploadFiles[i];
            var info = i < _uploadInfos.Count ? _uploadInfos[i] : null;
            if (ShshUploadPlanner.TryResolve(info, SelectedProductTypeModel(), out var planned, out var reason))
            {
                ready++;
                if (info is not null && string.IsNullOrEmpty(info.ProductType))
                {
                    manualUsed.Add($"{Path.GetFileName(path)} → {planned.ProductType}");
                }
            }
            else
            {
                problems.Add(string.Format(Strings.Get("K177"), Path.GetFileName(path), reason));
            }
        }

        if (_uploadFiles.Count == 0)
        {
            SetUploadStatus(string.Empty, Color.DimGray);
            _toolTip.SetToolTip(_upStatusLabel, string.Empty);
        }
        else if (_uploadFiles.Count == 1)
        {
            var info = _uploadInfos[0];
            if (ShshUploadPlanner.TryResolve(info, SelectedProductTypeModel(), out var resolved, out _))
            {
                var manual = string.IsNullOrEmpty(info!.ProductType);
                SetUploadStatus(
                    $"{resolved.ProductType} · {resolved.IosLabel} · ECID {resolved.Ecid}"
                    + (resolved.IsShsh2 ? " · shsh2" : string.Empty)
                    + (manual ? Strings.Format("K091", resolved.ProductType) : string.Empty),
                    manual ? Color.FromArgb(0x8A, 0x6D, 0x00) : Color.DimGray);
            }
            else
            {
                SetUploadStatus(
                    SplitReason(problems[0]),
                    Color.FromArgb(0x8A, 0x6D, 0x00));
            }

            _toolTip.SetToolTip(_upStatusLabel, problems.Count > 0 ? problems[0] : _upStatusLabel.Text);
        }
        else
        {
            SetUploadStatus(
                Strings.Format("K093", _uploadFiles.Count, ready)
                + (problems.Count > 0 ? Strings.Format("K094", problems.Count) : string.Empty)
                + (manualUsed.Count > 0 ? Strings.Format("K095", manualUsed.Count) : string.Empty),
                ready > 0
                    ? (manualUsed.Count > 0 ? Color.FromArgb(0x8A, 0x6D, 0x00) : Color.DimGray)
                    : Color.FromArgb(0x8A, 0x6D, 0x00));
            _toolTip.SetToolTip(
                _upStatusLabel,
                problems.Count == 0
                    ? Strings.Format("K096", _uploadFiles.Count)
                      + (manualUsed.Count > 0
                          ? Environment.NewLine + Strings.Get("K097") + Environment.NewLine
                            + string.Join(Environment.NewLine, manualUsed.Take(10))
                          : string.Empty)
                    : string.Join(Environment.NewLine, problems.Take(15))
                      + (problems.Count > 15 ? Strings.Format("K098", Environment.NewLine, problems.Count - 15) : string.Empty));
        }

        UpdateUploadButton();
    }

    /// <summary>仅基于内存缓存刷新上传/浏览按钮（不做同步磁盘 IO），忙时一并锁住「浏览…」（N-3）。</summary>
    private void UpdateUploadButton()
    {
        if (_busy)
        {
            _upButton.Enabled = false;
            _upBrowseButton.Enabled = false;
            return;
        }

        _upBrowseButton.Enabled = true;
        _upButton.Enabled = _uploadInfos.Any(CanUpload);
    }

    /// <summary>
    /// 输入变化：只重置防抖计时器，不做任何文件系统调用（UNC 的 File.Exists / Directory.Exists 也会阻塞，I-3）。
    /// 450ms 后停在输入框再解析。
    /// </summary>
    private void OnUploadFileChanged()
    {
        if (_suppressUploadEvents)
        {
            return;
        }

        _showingSelectionSummary = false;
        _uploadInputTimer.Stop();
        _uploadInputTimer.Start();
    }

    private static byte[] ReadUploadFileBounded(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > ShshFileInfo.MaxFileSizeBytes)
        {
            throw new InvalidDataException($"File exceeds size limit ({ShshFileInfo.MaxFileSizeBytes} bytes).");
        }

        var capacity = fs.Length is > 0 and <= ShshFileInfo.MaxFileSizeBytes ? (int)fs.Length : 4096;
        using var ms = new MemoryStream(capacity);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                var read = fs.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > ShshFileInfo.MaxFileSizeBytes)
                {
                    throw new InvalidDataException($"File exceeds size limit ({ShshFileInfo.MaxFileSizeBytes} bytes).");
                }

                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        return ms.ToArray();
    }

    private Func<string, Task<byte[]>> _uploadFileReader = static path => Task.Run(() => ReadUploadFileBounded(path));
    private Func<string, string, DialogResult>? _uploadConfirmPrompt;

    /// <summary>上传流程：解析文件元数据（可多个）→ 二次确认（U-5）→ 逐个读取并上传（单文件上传完即释放内存）。</summary>
    private async Task UploadFromPanelAsync()
    {
        if (_busy)
        {
            return;
        }

        // P1-18: 先置忙再异步读盘，防止慢磁盘读取期间重复点击/重入
        SetBusy(true);
        CancellationTokenSource? uploadCts = null;
        var succeeded = 0;
        var failures = new List<string>();
        try
        {
            var jobs = new List<(string Path, ShshFileInfo Info)>();
            var skipped = 0;

            for (var i = 0; i < _uploadFiles.Count; i++)
            {
                if (_closing || IsDisposed)
                {
                    return;
                }

                var path = _uploadFiles[i];
                var info = i < _uploadInfos.Count ? _uploadInfos[i] : null;
                if (!ShshUploadPlanner.TryResolve(info, SelectedProductTypeModel(), out var resolved, out _))
                {
                    skipped++;
                    continue;
                }

                jobs.Add((path, resolved));
            }

            if (_closing || IsDisposed)
            {
                return;
            }

            byte[]? preloadedSingleContent = null;
            if (jobs.Count == 1)
            {
                try
                {
                    var content = await _uploadFileReader(jobs[0].Path);
                    if (_closing || IsDisposed)
                    {
                        return;
                    }

                    if (content.Length > ShshFileInfo.MaxFileSizeBytes)
                    {
                        skipped++;
                        jobs.Clear();
                    }
                    else
                    {
                        preloadedSingleContent = content;
                    }
                }
                catch
                {
                    if (_closing || IsDisposed)
                    {
                        return;
                    }

                    skipped++;
                    jobs.Clear();
                }
            }

            if (jobs.Count == 0)
            {
                SetUploadStatus(Strings.Get("K099"), Color.Firebrick);
                return;
            }

            // U-5: 上传前确认（单个显示元数据；多选显示数量）
            string body;
            if (jobs.Count == 1)
            {
                var only = jobs[0].Info;
                var source = only.IsShsh2 ? Strings.Get("K100") : Strings.Get("K101");
                body = Strings.Format("K102", Environment.NewLine, Environment.NewLine)
                       + string.Format(Strings.Get("K178"), only.Ecid, Environment.NewLine)
                       + Strings.Format("K103", only.ProductType, Environment.NewLine)
                       + Strings.Format("K104", only.IosLabel, Environment.NewLine, Environment.NewLine)
                       + Strings.Format("K105", source);
            }
            else
            {
                body = Strings.Format("K106", jobs.Count)
                       + (skipped > 0 ? Strings.Format("K107", Environment.NewLine, skipped) : string.Empty)
                       + Strings.Format("K108", Environment.NewLine, Environment.NewLine);
            }

            var confirm = _uploadConfirmPrompt is not null
                ? _uploadConfirmPrompt(body, Strings.Get("K109"))
                : MessageBox.Show(this, body, Strings.Get("K109"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (_closing || IsDisposed)
            {
                return;
            }

            if (confirm != DialogResult.OK)
            {
                SetUploadStatus(Strings.Get("K110"), Color.DimGray);
                return;
            }

            _uploadCts?.Cancel();
            uploadCts = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Min(30, Math.Max(2, jobs.Count * 2))));
            _uploadCts = uploadCts;

            for (var i = 0; i < jobs.Count; i++)
            {
                uploadCts.Token.ThrowIfCancellationRequested();
                var job = jobs[i];
                SetUploadStatus(
                    jobs.Count == 1
                        ? Strings.Get("K111")
                        : Strings.Format("K112", i + 1, jobs.Count, Path.GetFileName(job.Path)),
                    Color.FromArgb(0x33, 0x33, 0x33));

                byte[] content;
                if (i == 0 && preloadedSingleContent is not null)
                {
                    content = preloadedSingleContent;
                    preloadedSingleContent = null;
                }
                else
                {
                    try
                    {
                        content = await _uploadFileReader(job.Path);
                        if (_closing || IsDisposed)
                        {
                            return;
                        }

                        if (content.Length > ShshFileInfo.MaxFileSizeBytes)
                        {
                            failures.Add(string.Format(Strings.Get("K179"), Path.GetFileName(job.Path), $"File exceeds size limit ({ShshFileInfo.MaxFileSizeBytes} bytes)."));
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (_closing || IsDisposed)
                        {
                            return;
                        }

                        failures.Add(string.Format(Strings.Get("K179"), Path.GetFileName(job.Path), ex.Message));
                        continue;
                    }
                }

                var result = await _client.UploadShshFileAsync(job.Info, content, uploadCts.Token);
                if (_closing || IsDisposed)
                {
                    return;
                }

                if (result.Success)
                {
                    succeeded++;
                }
                else
                {
                    failures.Add(string.Format(Strings.Get("K179"), Path.GetFileName(job.Path), result.Message));
                }
            }

            if (_closing || IsDisposed)
            {
                return;
            }

            if (failures.Count == 0)
            {
                SetUploadStatus(Strings.Format("K113", succeeded), Color.FromArgb(0x1B, 0x6E, 0x2F));
                _toolTip.SetToolTip(_upStatusLabel, Strings.Format("K114", succeeded) + (skipped > 0 ? Strings.Format("K115", skipped) : string.Empty));
            }
            else
            {
                SetUploadStatus(
                    Strings.Format("K116", succeeded, failures.Count) + (skipped > 0 ? Strings.Format("K117", skipped) : string.Empty),
                    Color.Firebrick);
                _toolTip.SetToolTip(_upStatusLabel, string.Join(Environment.NewLine, failures.Take(15)));
                _rawBox.Text = string.Join(Environment.NewLine, failures);
            }
        }
        catch (OperationCanceledException) when (!_closing && !IsDisposed)
        {
            SetUploadStatus(Strings.Get("K118"), Color.Firebrick);
        }
        catch (OperationCanceledException)
        {
            // 关窗取消，不更新界面
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed)
            {
                SetUploadStatus(Strings.Get("K119"), Color.Firebrick);
                _toolTip.SetToolTip(_upStatusLabel, ex.Message);
            }
        }
        finally
        {
            if (uploadCts is not null)
            {
                if (ReferenceEquals(_uploadCts, uploadCts))
                {
                    _uploadCts = null;
                }

                uploadCts.Dispose();
            }

            SetBusy(false);
        }
    }

    /// <summary>从「文件名：原因」里取原因部分（中文全角冒号与英文半角冒号都支持）。</summary>
    private static string SplitReason(string message)
    {
        var idx = message.IndexOfAny(['：', ':']);
        return idx >= 0 && idx + 1 < message.Length ? message[(idx + 1)..].TrimStart() : Strings.Get("K092");
    }

    private void SetUploadStatus(string text, Color color)
    {
        _upStatusLabel.Text = text;
        _upStatusLabel.ForeColor = color;
    }
}













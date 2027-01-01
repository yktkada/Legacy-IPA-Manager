using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceShared;

namespace IdeviceGui.ViewModels;

/// <summary>
/// 队列里的一条任务（界面侧的状态对象，01 §5 的 QueueItemState）。
/// 领域对象是 QueueService 里的 QueueItem，两者靠 <see cref="Id"/> 对应；
/// 状态变化由 QueueService 经 IProgress&lt;QueueEvent&gt; 投递到 UI 线程后改写本对象。
/// </summary>
internal sealed class JobViewModel : ObservableObject
{
    private QueueStatus _status = QueueStatus.Pending;
    private string? _note;
    private double _percent;
    private double _installPercent;
    private bool _installStarted;
    private QueueProgressVisualState _progressVisual;
    private bool _isExternalJob;
    private string? _externalLabel;
    private string? _externalStatusText;
    private Action? _externalCancel;

    internal bool IsExternalJob => _isExternalJob;

    internal void InvokeExternalCancel() => _externalCancel?.Invoke();

    internal static JobViewModel CreateExternal(string deviceUdid, string deviceName, string bundleId, string label, Action cancelAction)
    {
        var item = new QueueItem
        {
            Udid = deviceUdid,
            Kind = JobKind.Install,
            BundleId = bundleId,
            PackageDisplayName = label,
            Status = QueueStatus.Installing,
            OrderIndex = int.MinValue + 1,
        };
        var vm = new JobViewModel(item, deviceName)
        {
            _isExternalJob = true,
            _externalLabel = label,
            _externalStatusText = "",
            _externalCancel = cancelAction,
        };
        vm.RefreshProgressVisual();
        return vm;
    }

    internal void UpdateExternalProgress(string statusText)
    {
        if (!_isExternalJob) return;
        _externalStatusText = statusText;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Display));
    }

    internal void CompleteExternal(bool ok, bool cancelled, string statusText)
    {
        if (!_isExternalJob) return;
        _externalCancel = null;
        _externalStatusText = statusText;
        Status = cancelled ? QueueStatus.Cancelled : ok ? QueueStatus.Done : QueueStatus.Failed;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Display));
        OnPropertyChanged(nameof(CanCancel));
    }

    public JobViewModel(QueueItem item, string deviceName)
    {
        Id = item.Id;
        Kind = item.Kind;
        FilePath = item.FilePath;
        BundleId = item.BundleId;
        PeakBytes = item.PeakBytes;
        OrderIndex = item.OrderIndex;
        PackageVersion = item.PackageVersion;
        PackageDisplayName = item.PackageDisplayName;
        InstalledBytes = item.ExpectedUncompressedBytes;
        OriginKind = item.PackageOriginText;
        MinOs = item.PackageMinOs;
        DeviceFamily = item.PackageDeviceFamilyText;
        DeviceName = deviceName;
        _status = item.Status;
        if (IsDeployingSpace(_status)) InFlightStartedUtc = DateTimeOffset.UtcNow;
        if (_status == QueueStatus.Done) CompletedUtc = DateTimeOffset.UtcNow;
        _note = item.Note;
        RefreshVisual();
    }

    public Guid Id { get; }
    public JobKind Kind { get; private set; }
    public string? FilePath { get; private set; }
    public string BundleId { get; }
    public string? PackageVersion { get; private set; }
    public string? PackageDisplayName { get; private set; }
    public long? InstalledBytes { get; private set; }
    public string? OriginKind { get; private set; }
    public string? MinOs { get; private set; }
    public string? DeviceFamily { get; private set; }

    private IReadOnlyList<QueueColumn> _displayColumns = QueueColumns.OrderedVisible(QueueColumns.Default);

    /// <summary>队列行当前使用的字段顺序；由 DeviceQueueViewModel 在设置变化时统一下发。</summary>
    public IReadOnlyList<QueueColumn> DisplayColumns
    {
        get => _displayColumns;
        set
        {
            _displayColumns = value;
            OnPropertyChanged(nameof(Display));
        }
    }

    public string PackageVersionText => string.IsNullOrWhiteSpace(PackageVersion) ? "—" : PackageVersion;
    public string DisplayNameText => string.IsNullOrWhiteSpace(PackageDisplayName) ? FileName : PackageDisplayName;
    public string InstalledSizeText => InstalledBytes is > 0 ? QueueService.FormatBytes(InstalledBytes.Value) : "—";
    public string FilePathText => string.IsNullOrWhiteSpace(FilePath) ? "—" : FilePath;
    public string OriginText => string.IsNullOrWhiteSpace(OriginKind) ? "—" : OriginKind;
    public string MinOsText => string.IsNullOrWhiteSpace(MinOs) ? "—" : MinOs;
    public string DeviceFamilyText => string.IsNullOrWhiteSpace(DeviceFamily) ? "—" : DeviceFamily;

    /// <summary>峰值占用（压缩+解压）；仅显示/空间用，队列顺序改由服务端 OrderIndex 决定。</summary>
    public long PeakBytes { get; private set; }

    /// <summary>服务端队列顺序号；DeviceQueueViewModel 从 QueueService 同步后用于界面排序。</summary>
    public int OrderIndex { get; internal set; }

    /// <summary>
    /// 同一条队列表项被复用（2026-11-02：一个包只有一行）：入队/卸载把 Done 行原地改成新任务时调用，
    /// 不能新建行，否则队列里同一个包会出现两条。
    /// </summary>
    internal void UpdateFrom(QueueItem item)
    {
        Kind = item.Kind;
        FilePath = item.FilePath;
        PeakBytes = item.PeakBytes;
        OrderIndex = item.OrderIndex;
        PackageVersion = item.PackageVersion;
        PackageDisplayName = item.PackageDisplayName;
        InstalledBytes = item.ExpectedUncompressedBytes;
        OriginKind = item.PackageOriginText;
        MinOs = item.PackageMinOs;
        DeviceFamily = item.PackageDeviceFamilyText;
        OnPropertyChanged(nameof(PackageVersionText));
        OnPropertyChanged(nameof(DisplayNameText));
        OnPropertyChanged(nameof(InstalledSizeText));
        OnPropertyChanged(nameof(FilePathText));
        OnPropertyChanged(nameof(OriginText));
        OnPropertyChanged(nameof(MinOsText));
        OnPropertyChanged(nameof(DeviceFamilyText));
        Status = item.Status;
        Note = item.Note;
        Percent = item.Percent;
        InstallPercent = item.InstallPercent;
        InstallStarted = item.InstallPercent > 0;   // 重入队时由 QueueService 把 InstallPercent 归零
        RefreshVisual();
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Display));
    }
    public string DeviceName { get; }

    public string FileName => FilePath is null ? BundleId : Path.GetFileName(FilePath);

    /// <summary>进入实际安装/回读段的时间戳（仅 Installing/Readback 开始影响设备空间占用）。</summary>
    internal DateTimeOffset? InFlightStartedUtc { get; set; }

    /// <summary>进入完成态的时间戳（用于判断设备空间快照是否已反映本任务最终占用）。</summary>
    internal DateTimeOffset? CompletedUtc { get; set; }

    private static bool IsDeployingSpace(QueueStatus status) =>
        status is QueueStatus.Installing or QueueStatus.Readback;

    public QueueStatus Status
    {
        get => _status;
        set
        {
            if (!SetProperty(ref _status, value)) return;
            if (IsDeployingSpace(value))
                InFlightStartedUtc ??= DateTimeOffset.UtcNow;
            else
                InFlightStartedUtc = null;
            if (value == QueueStatus.Done)
                CompletedUtc ??= DateTimeOffset.UtcNow;
            else
                CompletedUtc = null;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(DisplayPercentText));
            OnPropertyChanged(nameof(Display));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanCancel));
            RefreshVisual();
        }
    }

    private OperationVisual _visual;

    /// <summary>统一操作颜色状态；队列行 / Tab 块都从这里取。</summary>
    public OperationVisual Visual
    {
        get => _visual;
        private set
        {
            var previous = _visual;
            if (!SetProperty(ref _visual, value)) return;
            OnPropertyChanged(nameof(RowBrush));
            NotifyVisualFlagChanged(previous);
            NotifyVisualFlagChanged(value);
        }
    }

    public bool IsVisualFailed => _visual == OperationVisual.Failed;
    public bool IsVisualUninstallActive => _visual == OperationVisual.UninstallActive;
    public bool IsVisualInstallActive => _visual == OperationVisual.InstallActive;
    public bool IsVisualPaused => _visual == OperationVisual.Paused;
    public bool IsVisualUninstallWaiting => _visual == OperationVisual.UninstallWaiting;
    public bool IsVisualInstallWaiting => _visual == OperationVisual.InstallWaiting;
    public bool IsVisualSucceeded => _visual == OperationVisual.Succeeded;

    private void NotifyVisualFlagChanged(OperationVisual visual)
    {
        switch (visual)
        {
            case OperationVisual.Failed: OnPropertyChanged(nameof(IsVisualFailed)); break;
            case OperationVisual.UninstallActive: OnPropertyChanged(nameof(IsVisualUninstallActive)); break;
            case OperationVisual.InstallActive: OnPropertyChanged(nameof(IsVisualInstallActive)); break;
            case OperationVisual.Paused: OnPropertyChanged(nameof(IsVisualPaused)); break;
            case OperationVisual.UninstallWaiting: OnPropertyChanged(nameof(IsVisualUninstallWaiting)); break;
            case OperationVisual.InstallWaiting: OnPropertyChanged(nameof(IsVisualInstallWaiting)); break;
            case OperationVisual.Succeeded: OnPropertyChanged(nameof(IsVisualSucceeded)); break;
        }
    }

    public System.Windows.Media.Brush RowBrush => _visual.ToBrush();

    public bool HasQueueProgress => _progressVisual.HasProgress;
    public bool IsQueueProgressIndeterminate => _progressVisual.IsIndeterminate;
    public bool IsQueueProgressPaused => _progressVisual.IsPaused;
    public double QueueProgressRatio => _progressVisual.Ratio;

    private void RefreshVisual()
    {
        Visual = OperationVisuals.Resolve(Kind, _status);
        RefreshProgressVisual();
    }

    private void RefreshProgressVisual()
    {
        if (_isExternalJob)
        {
            var extActive = _status == QueueStatus.Installing;
            var extNext = new QueueProgressVisualState(extActive, extActive, false, 0d);
            var extPrev = _progressVisual;
            if (extNext == extPrev) return;
            _progressVisual = extNext;
            if (extNext.HasProgress != extPrev.HasProgress) OnPropertyChanged(nameof(HasQueueProgress));
            if (extNext.IsIndeterminate != extPrev.IsIndeterminate) OnPropertyChanged(nameof(IsQueueProgressIndeterminate));
            if (extNext.IsPaused != extPrev.IsPaused) OnPropertyChanged(nameof(IsQueueProgressPaused));
            return;
        }
        var next = QueueProgressHelper.Resolve(
            isActiveProgressStage: _status == QueueStatus.Installing,
            isPausedStage: _status == QueueStatus.Paused && Kind == JobKind.Install && !_installStarted,
            percent: _installStarted ? 0d : _percent);
        var prev = _progressVisual;
        if (next == prev) return;
        _progressVisual = next;
        if (next.HasProgress != prev.HasProgress) OnPropertyChanged(nameof(HasQueueProgress));
        if (next.IsIndeterminate != prev.IsIndeterminate) OnPropertyChanged(nameof(IsQueueProgressIndeterminate));
        if (next.IsPaused != prev.IsPaused) OnPropertyChanged(nameof(IsQueueProgressPaused));
        if (Math.Abs(next.Ratio - prev.Ratio) > 1e-6) OnPropertyChanged(nameof(QueueProgressRatio));
    }

    public string StatusText => _isExternalJob
        ? (_externalStatusText ?? "")
        : _status == QueueStatus.Installing
            ? !_installStarted
                ? Strings.Queue_Status_Transferring
                : _installPercent <= 15d
                    ? Strings.Queue_Status_Extracting
                    : Strings.Queue_Status_Installing
            : _status.ToText();

    public string? Note
    {
        get => _note;
        set
        {
            if (!SetProperty(ref _note, value)) return;
            OnPropertyChanged(nameof(Display));
        }
    }

    public double Percent
    {
        get => _percent;
        set
        {
            if (!SetProperty(ref _percent, value)) return;
            RefreshProgressVisual();
        }
    }

    /// <summary>
    /// 安装段是否已开始（收到过第一条 `Install: <阶段> (NN%)`，**含 0%**）。
    /// 队列行用于从「传输中」+进度条切到「解压中 / 安装中」+脉冲动画（审查 N9）。
    /// </summary>
    public bool InstallStarted
    {
        get => _installStarted;
        private set
        {
            var prevText = StatusText;
            if (!SetProperty(ref _installStarted, value)) return;
            RefreshProgressVisual();
            if (!string.Equals(prevText, StatusText, StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(Display));
            }
        }
    }

    /// <summary>标记"安装段已开始"（不受百分比是否为 0 影响）。</summary>
    internal void NoteInstallStarted() => InstallStarted = true;

    /// <summary>重入队 / 回到 Pending：清掉安装段标记与百分比。</summary>
    internal void ResetInstallProgress()
    {
        InstallStarted = false;
        InstallPercent = 0;
    }

    /// <summary>
    /// 安装段进度 0–100（来自 CLI 的 `Install: <阶段> (NN%)`）；
    /// 队列行仅用于 `<=15%` 解压中 / `>15%` 安装中分界判定，不再拼数字百分比。
    /// </summary>
    public double InstallPercent
    {
        get => _installPercent;
        set
        {
            var prevText = StatusText;
            if (!SetProperty(ref _installPercent, value)) return;
            if (!string.Equals(prevText, StatusText, StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(Display));
            }
        }
    }

    /// <summary>队列行取消数字百分比显示（2026-12-01 用户定），保留属性兼容格式化调用方。</summary>
    public string DisplayPercentText => "";

    public bool CanRetry => _status.IsRetryable();

    /// <summary>
    /// 能否点「取消选中」（M4-e1）：Pending / 安装前阶段立刻取消；上传中杀进程；安装段 = 装完自动卸载。
    /// T1（2026-11-03）：判定统一走 <see cref="QueueStatusKinds.IsCancellable"/>——它带 `Kind`，
    /// 卸载任务的运行段本来就不能取消（旧手抄列表会误显示为可点）。
    /// </summary>
    public bool CanCancel => _isExternalJob
        ? _externalCancel is not null && _status == QueueStatus.Installing
        : _status.IsCancellable(Kind);

    public string Display => _isExternalJob
        ? string.IsNullOrWhiteSpace(_externalStatusText)
            ? (_externalLabel ?? BundleId)
            : $"{_externalLabel ?? BundleId} · {_externalStatusText}"
        : QueueColumns.Format(this, DisplayColumns);

    // UIA 名称与界面一致（AGENTS §6.3）
    public override string ToString() => Display;
}

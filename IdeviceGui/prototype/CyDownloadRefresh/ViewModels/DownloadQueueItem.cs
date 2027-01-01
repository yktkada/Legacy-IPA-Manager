using System.Globalization;
using System.Threading;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal enum DownloadVisualState
{
    Waiting,
    Active,
    Succeeded,
    Failed,
    Canceled,
}

internal sealed class DownloadQueueItem : ObservableObject, IDisposable
{
    private DownloadVisualState _visualState = DownloadVisualState.Waiting;
    private long _bytesReceived;
    private long? _totalBytes;
    private string _statusText = "";
    private string _errorDetail = "";
    private string? _filePath;
    private bool _fromCache;
    private int _attempts;
    private QueueProgressVisualState _progressVisual;
    private int _disposed;
    private int _inFlight;
    private int _disposePending;
    private int _ctsDisposed;

    public DownloadQueueItem(ResolvedPackage package, long batchId, bool isRootTarget)
    {
        Package = package;
        BatchId = batchId;
        IsRootTarget = isRootTarget;
        _totalBytes = package.Package.Size;
        _statusText = Strings.Queue_State_Waiting;
    }

    public ResolvedPackage Package { get; }
    public long BatchId { get; }
    public bool IsRootTarget { get; }
    public CancellationTokenSource Cancellation { get; } = new();
    internal Action<DownloadVisualState, DownloadVisualState>? StateChanged { get; set; }
    internal bool IsCancellationDisposed => Volatile.Read(ref _ctsDisposed) != 0;

    public string PackageId => Package.PackageId;
    public string DisplayName => string.IsNullOrWhiteSpace(Package.Package.Name) ? Package.PackageId : Package.Package.Name!;
    public string Version => Package.Version;
    public string Repo => Package.Package.Repo;
    public string TitleLine => $"{DisplayName} ({Version})";
    public string SubtitleLine => $"{PackageId}  ·  {Repo}";

    public bool HasQueueProgress => _progressVisual.HasProgress;
    public bool IsQueueProgressIndeterminate => _progressVisual.IsIndeterminate;
    public bool IsQueueProgressPaused => _progressVisual.IsPaused;
    public double QueueProgressRatio => _progressVisual.Ratio;

    public string CompactRightText => _visualState switch
    {
        DownloadVisualState.Active => _totalBytes is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(ProgressPercent)}% · {PackageItemViewModel.FormatBytes(_totalBytes.Value)}")
            : (_bytesReceived > 0 ? PackageItemViewModel.FormatBytes(_bytesReceived) : StatusText),
        DownloadVisualState.Succeeded => _fromCache
            ? Strings.Queue_FromCacheTag
            : (_totalBytes is > 0 ? PackageItemViewModel.FormatBytes(_totalBytes.Value) : StatusText),
        _ => StatusText,
    };

    public string ToolTipText
    {
        get
        {
            var status = string.IsNullOrWhiteSpace(ProgressText)
                ? StatusText
                : $"{StatusText} · {ProgressText}";
            return string.IsNullOrWhiteSpace(_errorDetail)
                ? $"{TitleLine}\n{SubtitleLine}\n{status}"
                : $"{TitleLine}\n{SubtitleLine}\n{status}\n{_errorDetail}";
        }
    }

    public DownloadVisualState VisualState
    {
        get => _visualState;
        set
        {
            var previous = _visualState;
            if (!SetProperty(ref _visualState, value)) return;
            StateChanged?.Invoke(previous, value);
            RefreshProgressVisual();
            OnPropertyChanged(nameof(Visual));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanOpenFolder));
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(CompactRightText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    /// <summary>绑定给 XAML DataTrigger 的字符串/枚举名（与 IdeviceIndex QueueItemStyle 一致）。</summary>
    public string Visual => _visualState switch
    {
        DownloadVisualState.Waiting => "Waiting",
        DownloadVisualState.Active => "Active",
        DownloadVisualState.Succeeded => "Succeeded",
        DownloadVisualState.Failed => "Failed",
        DownloadVisualState.Canceled => "Paused",
        _ => "Waiting",
    };

    public bool CanCancel => _visualState is DownloadVisualState.Waiting or DownloadVisualState.Active;
    public bool CanRetry => _visualState is DownloadVisualState.Failed or DownloadVisualState.Canceled;
    public bool CanOpenFolder => _visualState == DownloadVisualState.Succeeded && !string.IsNullOrWhiteSpace(_filePath);

    public long BytesReceived
    {
        get => _bytesReceived;
        private set => SetProperty(ref _bytesReceived, value);
    }

    public long? TotalBytes
    {
        get => _totalBytes;
        private set => SetProperty(ref _totalBytes, value);
    }

    public double ProgressPercent
    {
        get
        {
            if (_visualState == DownloadVisualState.Succeeded) return 100.0;
            if (_totalBytes is > 0 and var total)
                return Math.Clamp(_bytesReceived * 100.0 / total, 0.0, 100.0);
            return 0.0;
        }
    }

    public string ProgressText
    {
        get
        {
            if (_visualState == DownloadVisualState.Succeeded && _fromCache)
                return Strings.Queue_FromCacheTag;
            var received = PackageItemViewModel.FormatBytes(_bytesReceived);
            if (_totalBytes is > 0 and var total)
                return string.Create(CultureInfo.InvariantCulture, $"{received} / {PackageItemViewModel.FormatBytes(total)}");
            return _bytesReceived > 0 ? received : "";
        }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (!SetProperty(ref _statusText, value)) return;
            OnPropertyChanged(nameof(CompactRightText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public string ErrorDetail
    {
        get => _errorDetail;
        set
        {
            if (!SetProperty(ref _errorDetail, value)) return;
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (SetProperty(ref _filePath, value))
                OnPropertyChanged(nameof(CanOpenFolder));
        }
    }

    public bool FromCache
    {
        get => _fromCache;
        set
        {
            if (!SetProperty(ref _fromCache, value)) return;
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(CompactRightText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public int Attempts
    {
        get => _attempts;
        set => SetProperty(ref _attempts, value);
    }

    public void UpdateProgress(long received, long? total)
    {
        BytesReceived = received;
        if (total is > 0) TotalBytes = total;
        RefreshProgressVisual();
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(CompactRightText));
        OnPropertyChanged(nameof(ToolTipText));
    }

    private void RefreshProgressVisual()
    {
        var percent = _visualState == DownloadVisualState.Active && (_totalBytes is not > 0)
            ? 0d
            : ProgressPercent;
        var next = QueueProgressHelper.Resolve(
            isActiveProgressStage: _visualState == DownloadVisualState.Active,
            isPausedStage: _visualState == DownloadVisualState.Canceled,
            percent: percent);
        var prev = _progressVisual;
        if (next == prev) return;
        _progressVisual = next;
        if (next.HasProgress != prev.HasProgress) OnPropertyChanged(nameof(HasQueueProgress));
        if (next.IsIndeterminate != prev.IsIndeterminate) OnPropertyChanged(nameof(IsQueueProgressIndeterminate));
        if (next.IsPaused != prev.IsPaused) OnPropertyChanged(nameof(IsQueueProgressPaused));
        if (Math.Abs(next.Ratio - prev.Ratio) > 1e-6) OnPropertyChanged(nameof(QueueProgressRatio));
    }

    internal void BeginExecution() => Interlocked.Exchange(ref _inFlight, 1);

    internal void EndExecution()
    {
        if (Interlocked.Exchange(ref _inFlight, 0) == 0) return;
        if (Volatile.Read(ref _disposePending) != 0)
            DisposeCancellationCore();
    }

    public void Cancel()
    {
        if (!CanCancel) return;
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { /* CTS already disposed */ }
        VisualState = DownloadVisualState.Canceled;
        StatusText = Strings.Queue_State_Canceled;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StateChanged = null;
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { /* CTS already disposed */ }
        if (Volatile.Read(ref _inFlight) != 0)
        {
            Volatile.Write(ref _disposePending, 1);
            if (Volatile.Read(ref _inFlight) == 0)
                DisposeCancellationCore();
            return;
        }
        DisposeCancellationCore();
    }

    private void DisposeCancellationCore()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) != 0) return;
        Cancellation.Dispose();
    }
}

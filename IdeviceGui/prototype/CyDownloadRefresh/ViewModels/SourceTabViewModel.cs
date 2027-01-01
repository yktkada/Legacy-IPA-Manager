using System.Globalization;
using System.Windows;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal sealed class SourceTabViewModel : ObservableObject
{
    private bool _enabled;
    private int _packageCount;
    private string _lastFetchText = "";
    private string _lastResult = "";
    private bool _isSyncing;
    private bool _isDisabledGroupCollapsed;

    private SourceTabViewModel()
    {
    }

    public bool IsMerged { get; private init; }
    public bool IsDisabledGroupHeader { get; private init; }
    public RepoRow? Row { get; private set; }
    public string Name { get; private set; } = "";
    public string BaseUrl { get; private set; } = "";
    public string Layout { get; private set; } = "dists";
    public string? Suite { get; private set; }
    public string? Component { get; private set; }
    public int Priority { get; private set; }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!SetProperty(ref _enabled, value)) return;
            OnPropertyChanged(nameof(IsDisabled));
            OnPropertyChanged(nameof(DisplayLine));
            OnPropertyChanged(nameof(CountBadgeText));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public bool IsDisabled => IsDisabledGroupHeader || (!Enabled && !IsMerged);

    public bool IsDisabledGroupCollapsed
    {
        get => _isDisabledGroupCollapsed;
        set
        {
            if (!SetProperty(ref _isDisabledGroupCollapsed, value)) return;
            OnPropertyChanged(nameof(ShowCollapsedChevron));
            OnPropertyChanged(nameof(ShowExpandedChevron));
        }
    }

    public Visibility ShowStatusDot => IsDisabledGroupHeader ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ShowCollapsedChevron => IsDisabledGroupHeader && _isDisabledGroupCollapsed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowExpandedChevron => IsDisabledGroupHeader && !_isDisabledGroupCollapsed ? Visibility.Visible : Visibility.Collapsed;

    public int PackageCount
    {
        get => _packageCount;
        set
        {
            if (!SetProperty(ref _packageCount, value)) return;
            OnPropertyChanged(nameof(DisplayLine));
            OnPropertyChanged(nameof(CountBadgeText));
        }
    }

    public string LastFetchText
    {
        get => _lastFetchText;
        set => SetProperty(ref _lastFetchText, value);
    }

    public string LastResult
    {
        get => _lastResult;
        set
        {
            if (!SetProperty(ref _lastResult, value)) return;
            OnPropertyChanged(nameof(DisplayLine));
        }
    }

    public bool IsSyncing
    {
        get => _isSyncing;
        set
        {
            if (!SetProperty(ref _isSyncing, value)) return;
            OnPropertyChanged(nameof(StatusBadgeText));
        }
    }

    public string DisplayLine => IsMerged
        ? Strings.Browse_AllSources
        : IsDisabledGroupHeader
            ? Strings.Browse_DisabledSourcesGroup
            : Name;

    public string CountBadgeText => IsDisabledGroupHeader
        ? PackageCount.ToString(CultureInfo.InvariantCulture)
        : IsDisabled
            ? (PackageCount > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0} · {1}", Strings.Browse_SourceDisabledBadge, PackageCount)
                : Strings.Browse_SourceDisabledBadge)
            : PackageCount.ToString(CultureInfo.InvariantCulture);

    public string ToolTipText => IsMerged
        ? $"{Strings.Browse_AllSources} ({PackageCount})"
        : IsDisabledGroupHeader
            ? Strings.Browse_DisabledSourcesToolTip
            : $"{Name}\n{BaseUrl}\n{StatusBadgeText} · {PackageCount}";

    public string StatusBadgeText => IsMerged
        ? Strings.Browse_SourceMergedTag
        : IsDisabledGroupHeader
            ? Strings.Browse_DisabledSourcesGroup
            : IsSyncing
                ? Strings.Browse_SourceSyncingTag
                : Enabled
                    ? LastFetchText
                    : Strings.Browse_SourceDisabledTag;

    public RepoDescriptor? ToDescriptor() => Row?.ToDescriptor();

    public static SourceTabViewModel CreateMerged(int totalPackages) => new()
    {
        IsMerged = true,
        Name = "__all__",
        Enabled = true,
        PackageCount = totalPackages,
        LastFetchText = Strings.Browse_AllSources,
    };

    public static SourceTabViewModel CreateDisabledHeader(int disabledCount, bool collapsed) => new()
    {
        IsDisabledGroupHeader = true,
        Name = "__disabled_group__",
        Enabled = false,
        PackageCount = disabledCount,
        _isDisabledGroupCollapsed = collapsed,
        LastFetchText = Strings.Browse_DisabledSourcesGroup,
    };

    public static SourceTabViewModel FromRow(RepoRow row)
    {
        var fetchText = FormatLastFetch(row.LastFetch);
        return new()
        {
            IsMerged = false,
            Row = row,
            Name = row.Name,
            BaseUrl = row.BaseUrl,
            Layout = row.Layout,
            Suite = row.Suite,
            Component = row.Component,
            Priority = row.Priority,
            Enabled = row.Enabled,
            PackageCount = row.PackageCount ?? 0,
            LastFetchText = fetchText,
        };
    }

    public void RefreshLocalized()
    {
        LastFetchText = IsMerged ? Strings.Browse_AllSources : FormatLastFetch(Row?.LastFetch);
        OnPropertyChanged(nameof(DisplayLine));
        OnPropertyChanged(nameof(CountBadgeText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(ToolTipText));
    }

    private static string FormatLastFetch(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return Strings.Browse_NeverFetched;
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return iso;
    }
}

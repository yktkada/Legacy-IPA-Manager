using System.Globalization;
using IdeviceGui.Services;
using IdeviceShared;

namespace IdeviceGui.ViewModels.Backups;

internal sealed class BackupSearchScope : ObservableObject
{
    private bool _isAppName = true;
    private bool _isBundleId = true;
    private bool _isVersion;
    private bool _isSourceDevice = true;
    private bool _isChannel;

    public bool IsAppName { get => _isAppName; set => SetProperty(ref _isAppName, value); }
    public bool IsBundleId { get => _isBundleId; set => SetProperty(ref _isBundleId, value); }
    public bool IsVersion { get => _isVersion; set => SetProperty(ref _isVersion, value); }
    public bool IsSourceDevice { get => _isSourceDevice; set => SetProperty(ref _isSourceDevice, value); }
    public bool IsChannel { get => _isChannel; set => SetProperty(ref _isChannel, value); }

    public bool AnySelected => _isAppName || _isBundleId || _isVersion || _isSourceDevice || _isChannel;

    public bool Matches(AppBackupEntry entry, string query, TextSearchMatchMode mode)
    {
        if (string.IsNullOrEmpty(query)) return true;
        var all = !AnySelected;
        if ((all || _isAppName) && TextSearchMatcher.Matches(entry.AppName, query, mode)) return true;
        if ((all || _isBundleId) && TextSearchMatcher.Matches(entry.BundleId, query, mode)) return true;
        if ((all || _isVersion) && TextSearchMatcher.Matches(entry.VersionDisplay, query, mode)) return true;
        if ((all || _isSourceDevice) && TextSearchMatcher.MatchesAny(mode, query, entry.SourceDeviceDisplay, entry.SourceDeviceModel, entry.SourceIosVersion, entry.SourceUdidShort)) return true;
        if ((all || _isChannel) && TextSearchMatcher.Matches(entry.Channel, query, mode)) return true;
        return false;
    }
}

internal enum BackupFilterColumn
{
    AppName,
    BundleId,
    Version,
    SourceDevice,
    Channel,
    IncludeCaches,
    FilesCount,
    SizeMb,
}

internal sealed class BackupFilterCondition
{
    public BackupFilterColumn Column { get; set; } = BackupFilterColumn.AppName;
    public bool Enabled { get; set; } = true;
    public SharedTextFilterMode TextMode { get; set; } = SharedTextFilterMode.Contains;
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public bool MaxExclusive { get; set; }
    public List<string> Selected { get; set; } = [];

    public bool IsBlank => Column switch
    {
        BackupFilterColumn.AppName or BackupFilterColumn.BundleId or BackupFilterColumn.Version or BackupFilterColumn.SourceDevice =>
            string.IsNullOrWhiteSpace(Text),
        BackupFilterColumn.Channel or BackupFilterColumn.IncludeCaches =>
            Selected.Count == 0,
        BackupFilterColumn.FilesCount or BackupFilterColumn.SizeMb =>
            string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        _ => true,
    };

    public bool Matches(AppBackupEntry entry)
    {
        if (!Enabled || IsBlank) return true;
        return Column switch
        {
            BackupFilterColumn.AppName => FilterValueMatchers.MatchesText(entry.AppName, Text, TextMode),
            BackupFilterColumn.BundleId => FilterValueMatchers.MatchesText(entry.BundleId, Text, TextMode),
            BackupFilterColumn.Version => FilterValueMatchers.MatchesText(entry.VersionDisplay, Text, TextMode),
            BackupFilterColumn.SourceDevice =>
                FilterValueMatchers.MatchesText(entry.SourceDeviceDisplay, Text, TextMode) ||
                FilterValueMatchers.MatchesText(entry.SourceUdidShort, Text, TextMode),
            BackupFilterColumn.Channel =>
                Selected.Any(v => string.Equals(v, entry.Channel, StringComparison.OrdinalIgnoreCase)),
            BackupFilterColumn.IncludeCaches =>
                Selected.Any(v => string.Equals(v, entry.IncludeCaches ? "yes" : "no", StringComparison.OrdinalIgnoreCase)),
            BackupFilterColumn.FilesCount => MatchesIntRange(entry.TotalFiles, Min, Max),
            BackupFilterColumn.SizeMb => FilterValueMatchers.MatchesSizeBytes(entry.TotalBytes, Min, Max, MaxExclusive),
            _ => true,
        };
    }

    private static bool MatchesIntRange(int value, string? minRaw, string? maxRaw)
    {
        if (!string.IsNullOrWhiteSpace(minRaw))
        {
            if (!int.TryParse(minRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minVal) || value < minVal)
                return false;
        }
        if (!string.IsNullOrWhiteSpace(maxRaw))
        {
            if (!int.TryParse(maxRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxVal) || value > maxVal)
                return false;
        }
        return true;
    }

    public BackupFilterCondition Clone() => new()
    {
        Column = Column,
        Enabled = Enabled,
        TextMode = TextMode,
        Text = Text,
        Min = Min,
        Max = Max,
        MaxExclusive = MaxExclusive,
        Selected = [.. Selected],
    };
}

internal sealed class BackupFilterGroup
{
    public SharedFilterJoin Join { get; set; } = SharedFilterJoin.And;
    public List<BackupFilterCondition> Conditions { get; set; } = [];

    public bool Matches(AppBackupEntry entry)
    {
        var hasActive = false;
        var isOr = Join == SharedFilterJoin.Or;
        foreach (var c in Conditions)
        {
            if (!c.Enabled || c.IsBlank) continue;
            hasActive = true;
            var matched = c.Matches(entry);
            if (isOr && matched) return true;
            if (!isOr && !matched) return false;
        }
        return !hasActive || !isOr;
    }

    public BackupFilterGroup Clone() => new()
    {
        Join = Join,
        Conditions = Conditions.Select(c => c.Clone()).ToList(),
    };
}

internal sealed class BackupAdvancedFilterState
{
    public static readonly IReadOnlySet<BackupFilterColumn> QuickFilterColumns = new HashSet<BackupFilterColumn>
    {
        BackupFilterColumn.Channel,
        BackupFilterColumn.IncludeCaches,
        BackupFilterColumn.FilesCount,
        BackupFilterColumn.SizeMb,
    };

    public bool Enabled { get; set; }
    public List<BackupFilterGroup> Groups { get; set; } = [];

    public bool HasDefinedConditions => Groups.Any(g => g.Conditions.Any(c => !c.IsBlank));
    public bool HasAnyActiveCondition() => Groups.Any(g => g.Conditions.Any(c => c.Enabled && !c.IsBlank));
    public bool IsActive => Enabled && HasAnyActiveCondition();

    public bool Matches(AppBackupEntry entry)
    {
        if (!IsActive) return true;
        return Groups.All(g => g.Matches(entry));
    }

    public BackupAdvancedFilterState Clone() => new()
    {
        Enabled = Enabled,
        Groups = Groups.Select(g => g.Clone()).ToList(),
    };

    /// <summary>委托共享层 <see cref="SharedAdvancedFilterState{TColumn}"/> 读写第 0 组快捷筛选，消除重复状态机。</summary>
    public SharedAdvancedFilterState<BackupFilterColumn> ToSharedState() => new()
    {
        Enabled = Enabled,
        GroupJoin = SharedFilterJoin.And,
        Groups = Groups.Select(g => new SharedFilterGroup<BackupFilterColumn>
        {
            Join = g.Join,
            Conditions = g.Conditions.Select(c => new SharedFilterCondition<BackupFilterColumn>
            {
                Column = c.Column,
                Enabled = c.Enabled,
                TextMode = c.TextMode,
                Text = c.Text,
                Min = c.Min,
                Max = c.Max,
                MaxExclusive = c.MaxExclusive,
                Selected = [.. c.Selected],
            }).ToList(),
        }).ToList(),
    };

    public void ApplyFromSharedState(SharedAdvancedFilterState<BackupFilterColumn> shared)
    {
        Enabled = shared.Enabled;
        Groups = shared.Groups.Select(g => new BackupFilterGroup
        {
            Join = g.Join,
            Conditions = g.Conditions.Select(c => new BackupFilterCondition
            {
                Column = c.Column,
                Enabled = c.Enabled,
                TextMode = c.TextMode,
                Text = c.Text,
                Min = c.Min,
                Max = c.Max,
                MaxExclusive = c.MaxExclusive,
                Selected = [.. c.Selected],
            }).ToList(),
        }).ToList();
    }

    public bool IsQuickColumnInOtherGroup(BackupFilterColumn column)
        => ToSharedState().IsQuickColumnInOtherGroup(column);

    public HashSet<string> GetQuickSelected(BackupFilterColumn column)
        => ToSharedState().GetQuickSelected(column, StringComparer.OrdinalIgnoreCase);

    public bool ToggleQuickSelected(BackupFilterColumn column, string value, bool isSelected)
    {
        var shared = ToSharedState();
        if (!shared.ToggleQuickSelected(column, value, isSelected, StringComparer.OrdinalIgnoreCase))
            return false;
        ApplyFromSharedState(shared);
        return true;
    }

    public (string Min, string Max, bool MaxExclusive) GetQuickRange(BackupFilterColumn column)
        => ToSharedState().GetQuickSizeRange(column);

    public bool TrySetQuickSizeRange(BackupFilterColumn column, string? minRaw, string? maxRaw, bool maxExclusive = false)
    {
        var shared = ToSharedState();
        if (!shared.TrySetQuickSizeRange(column, minRaw, maxRaw, maxExclusive))
            return false;
        ApplyFromSharedState(shared);
        return true;
    }

    public bool TrySetQuickIntRange(BackupFilterColumn column, string? minRaw, string? maxRaw)
    {
        var minTrim = (minRaw ?? "").Trim();
        var maxTrim = (maxRaw ?? "").Trim();
        int? minVal = null, maxVal = null;
        if (minTrim.Length > 0)
        {
            if (!int.TryParse(minTrim, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return false;
            minVal = parsed;
            minTrim = parsed.ToString(CultureInfo.InvariantCulture);
        }
        if (maxTrim.Length > 0)
        {
            if (!int.TryParse(maxTrim, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return false;
            maxVal = parsed;
            maxTrim = parsed.ToString(CultureInfo.InvariantCulture);
        }
        if (minVal.HasValue && maxVal.HasValue && minVal.Value > maxVal.Value)
            return false;

        return TrySetQuickSizeRange(column, minTrim, maxTrim, maxExclusive: false);
    }

    public bool HasActiveQuickFilters() => ToSharedState().HasActiveQuickFilters(QuickFilterColumns);

    public void ClearQuickFilters()
    {
        var shared = ToSharedState();
        shared.ClearQuickFilters(QuickFilterColumns);
        ApplyFromSharedState(shared);
    }
}

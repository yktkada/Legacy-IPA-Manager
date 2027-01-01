using IdeviceShared;
namespace CyDownloadRefresh.ViewModels;

internal enum SearchMatchMode
{
    Contains,
    Prefix,
    Exact,
}

internal sealed class BrowseSearchOptions : ObservableObject
{
    private bool _isName = true;
    private bool _isPackageId = true;
    private bool _isSection = true;
    private bool _isAuthor = true;
    private bool _isDescription = true;
    private SearchMatchMode _mode = SearchMatchMode.Contains;

    public event Action? Changed;

    public bool IsName { get => _isName; set => SetField(ref _isName, value); }
    public bool IsPackageId { get => _isPackageId; set => SetField(ref _isPackageId, value); }
    public bool IsSection { get => _isSection; set => SetField(ref _isSection, value); }
    public bool IsAuthor { get => _isAuthor; set => SetField(ref _isAuthor, value); }
    public bool IsDescription { get => _isDescription; set => SetField(ref _isDescription, value); }

    public SearchMatchMode Mode
    {
        get => _mode;
        set
        {
            if (!SetProperty(ref _mode, value)) return;
            Changed?.Invoke();
        }
    }

    internal readonly record struct SearchSnapshot(
        bool IsName,
        bool IsPackageId,
        bool IsSection,
        bool IsAuthor,
        bool IsDescription,
        SearchMatchMode Mode)
    {
        public bool Matches(PackageItemViewModel pkg, string query)
        {
            var anyField = IsName || IsPackageId || IsSection || IsAuthor || IsDescription;
            if (!anyField)
                return SearchMatcher.MatchesAny(Mode, query, pkg.DisplayName, pkg.PackageId, pkg.Section, pkg.Author, pkg.Description);

            if (IsName && SearchMatcher.Matches(Mode, query, pkg.DisplayName)) return true;
            if (IsPackageId && SearchMatcher.Matches(Mode, query, pkg.PackageId)) return true;
            if (IsSection && SearchMatcher.Matches(Mode, query, pkg.Section)) return true;
            if (IsAuthor && SearchMatcher.Matches(Mode, query, pkg.Author)) return true;
            if (IsDescription && SearchMatcher.Matches(Mode, query, pkg.Description)) return true;
            return false;
        }
    }

    public SearchSnapshot CaptureSnapshot() => new(_isName, _isPackageId, _isSection, _isAuthor, _isDescription, _mode);

    public bool Matches(PackageItemViewModel pkg, string query)
        => CaptureSnapshot().Matches(pkg, query);

    private void SetField(ref bool backing, bool value)
    {
        if (!SetProperty(ref backing, value)) return;
        Changed?.Invoke();
    }
}

internal sealed class LibrarySearchOptions : ObservableObject
{
    private bool _isName = true;
    private bool _isPackageId = true;
    private bool _isVersion = true;
    private bool _isRepo = true;
    private bool _isRelativePath;
    private SearchMatchMode _mode = SearchMatchMode.Contains;

    public event Action? Changed;

    public bool IsName { get => _isName; set => SetField(ref _isName, value); }
    public bool IsPackageId { get => _isPackageId; set => SetField(ref _isPackageId, value); }
    public bool IsVersion { get => _isVersion; set => SetField(ref _isVersion, value); }
    public bool IsRepo { get => _isRepo; set => SetField(ref _isRepo, value); }
    public bool IsRelativePath { get => _isRelativePath; set => SetField(ref _isRelativePath, value); }

    public SearchMatchMode Mode
    {
        get => _mode;
        set
        {
            if (!SetProperty(ref _mode, value)) return;
            Changed?.Invoke();
        }
    }

    public bool Matches(string query, string name, string packageId, string version, string repo, string relativePath)
    {
        var anyField = _isName || _isPackageId || _isVersion || _isRepo || _isRelativePath;
        if (!anyField)
            return SearchMatcher.MatchesAny(_mode, query, name, packageId, version, repo, relativePath);

        if (_isName && SearchMatcher.Matches(_mode, query, name)) return true;
        if (_isPackageId && SearchMatcher.Matches(_mode, query, packageId)) return true;
        if (_isVersion && SearchMatcher.Matches(_mode, query, version)) return true;
        if (_isRepo && SearchMatcher.Matches(_mode, query, repo)) return true;
        if (_isRelativePath && SearchMatcher.Matches(_mode, query, relativePath)) return true;
        return false;
    }

    private void SetField(ref bool backing, bool value)
    {
        if (!SetProperty(ref backing, value)) return;
        Changed?.Invoke();
    }
}

internal static class SearchMatcher
{
    public static bool MatchesAny(SearchMatchMode mode, string query, params string?[] fields)
        => TextSearchMatcher.MatchesAny(ToSharedMode(mode), query, fields);

    public static bool Matches(SearchMatchMode mode, string query, string? candidate)
        => TextSearchMatcher.Matches(candidate, query, ToSharedMode(mode));

    private static TextSearchMatchMode ToSharedMode(SearchMatchMode mode) => mode switch
    {
        SearchMatchMode.Prefix => TextSearchMatchMode.Prefix,
        SearchMatchMode.Exact => TextSearchMatchMode.Exact,
        _ => TextSearchMatchMode.Contains,
    };
}

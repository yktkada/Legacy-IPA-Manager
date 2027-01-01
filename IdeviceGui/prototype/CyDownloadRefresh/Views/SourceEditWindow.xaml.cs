using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Resources;

namespace CyDownloadRefresh.Views;

public partial class SourceEditWindow : Window
{
    private readonly RepoDescriptor? _existing;
    private readonly string? _originalName;
    private readonly IReadOnlyList<string> _existingNames;

    internal SourceEditWindow(RepoDescriptor? existing = null, IReadOnlyCollection<string>? existingNames = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        _existing = existing;
        _existingNames = existingNames?.Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? [];

        if (existing is not null)
        {
            _originalName = existing.Name;
            UrlBox.Text = existing.BaseUrl;
            NameBox.Text = existing.Name;
            LayoutCombo.SelectedIndex = existing.Layout == RepoLayout.Flat ? 1 : 0;
            SuiteBox.Text = existing.Suite ?? "stable";
            ComponentBox.Text = existing.Component ?? "main";
            ArchBox.Text = existing.Architecture;
            PriorityBox.Text = existing.Priority.ToString(CultureInfo.InvariantCulture);
            EnabledCheck.IsChecked = existing.Enabled;
        }
        else
        {
            LayoutCombo.SelectedIndex = 1;
            SuiteBox.Text = "stable";
            ComponentBox.Text = "main";
            ArchBox.Text = "iphoneos-arm";
            PriorityBox.Text = "100";
            EnabledCheck.IsChecked = true;
        }

        UpdateFieldsEnablement();
        UpdatePreview();
    }

    public RepoDescriptor? ResultDescriptor { get; private set; }
    public string? OriginalName => _originalName;

    private void OnLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateFieldsEnablement();
        UpdatePreview();
    }

    private void OnPreviewChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void UpdateFieldsEnablement()
    {
        if (SuiteBox is null || ComponentBox is null) return;
        var isDists = LayoutCombo.SelectedIndex == 0;
        SuiteBox.IsEnabled = isDists;
        ComponentBox.IsEnabled = isDists;
    }

    private void UpdatePreview()
    {
        if (PreviewBox is null) return;
        if (!SourceUrl.TryNormalize(UrlBox.Text, out var normalized, out var err))
        {
            PreviewBox.Text = err ?? "";
            return;
        }

        var isDists = LayoutCombo.SelectedIndex == 0;
        var arch = string.IsNullOrWhiteSpace(ArchBox.Text) ? "iphoneos-arm" : ArchBox.Text.Trim();
        var descriptor = new RepoDescriptor
        {
            Name = "preview",
            BaseUrl = normalized,
            Layout = isDists ? RepoLayout.Dists : RepoLayout.Flat,
            Suite = isDists ? SuiteBox.Text.Trim() : null,
            Component = isDists ? ComponentBox.Text.Trim() : null,
            Architecture = arch,
        };

        try
        {
            PreviewBox.Text = string.Join('\n', descriptor.BuildIndexCandidates().Select(c => c.Url).Take(2));
        }
        catch (Exception ex)
        {
            PreviewBox.Text = ex.Message;
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (!SourceUrl.TryNormalize(UrlBox.Text, out var normalizedUrl, out var urlError))
        {
            ErrorText.Text = string.Format(CultureInfo.InvariantCulture, Strings.SourceEdit_InvalidUrlFormat, urlError);
            return;
        }

        var rawName = NameBox.Text.Trim();
        var auto = rawName.Length == 0;
        var derived = auto ? SourceUrl.DeriveName(normalizedUrl) : SourceUrl.SanitizeName(rawName);
        if (string.IsNullOrWhiteSpace(derived))
        {
            ErrorText.Text = Strings.SourceEdit_MissingName;
            return;
        }

        var taken = _existingNames
            .Where(n => !string.Equals(n, _originalName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (auto)
        {
            derived = SourceUrl.MakeUniqueName(derived, taken);
        }
        else if (taken.Contains(derived, StringComparer.OrdinalIgnoreCase) ||
                 string.Equals(derived, "__all__", StringComparison.OrdinalIgnoreCase))
        {
            ErrorText.Text = string.Format(CultureInfo.InvariantCulture, Strings.SourceEdit_DuplicateNameFormat, derived);
            return;
        }

        var isDists = LayoutCombo.SelectedIndex == 0;
        var suite = isDists ? SuiteBox.Text.Trim() : null;
        var component = isDists ? ComponentBox.Text.Trim() : null;
        if (isDists && (string.IsNullOrWhiteSpace(suite) || string.IsNullOrWhiteSpace(component)))
        {
            ErrorText.Text = Strings.SourceEdit_DistsNeedSuiteComponent;
            return;
        }

        if (!int.TryParse(PriorityBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority))
            priority = 100;

        ResultDescriptor = new RepoDescriptor
        {
            Name = derived,
            BaseUrl = normalizedUrl,
            Layout = isDists ? RepoLayout.Dists : RepoLayout.Flat,
            Suite = suite,
            Component = component,
            Architecture = string.IsNullOrWhiteSpace(ArchBox.Text) ? "iphoneos-arm" : ArchBox.Text.Trim(),
            Priority = priority,
            HeaderOverrides = _existing?.HeaderOverrides,
            Enabled = EnabledCheck.IsChecked != false,
        };
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}

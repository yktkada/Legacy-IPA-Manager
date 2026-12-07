using System.Windows;

namespace CyDownloadRefresh.Views;

public partial class GroupNameWindow : Window
{
    private readonly Func<string, string?> _validate;

    public GroupNameWindow(Func<string, string?> validate, string initialName = "")
    {
        _validate = validate;
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        NameBox.Text = initialName;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public string GroupName { get; private set; } = "";

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (_validate(name) is { } err)
        {
            ErrorText.Text = err;
            NameBox.Focus();
            NameBox.SelectAll();
            return;
        }

        GroupName = name;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}

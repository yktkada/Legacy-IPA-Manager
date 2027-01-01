using System.Windows;

namespace IdeviceIndex;

public partial class ConfirmOutsideWriteWindow : Window
{
    public ConfirmOutsideWriteWindow()
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnEnableClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}

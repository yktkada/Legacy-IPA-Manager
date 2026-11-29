using System.Diagnostics;
using System.IO;
using System.Windows;

namespace IdeviceShared;

internal sealed record LicenseDialogOptions(
    string Title,
    string HeaderText,
    string BodyText,
    string ActionButtonText,
    string ActionPath,
    string CloseButtonText,
    string MissingPathFormat);

public partial class LicenseDialogWindow : Window
{
    private readonly string _actionPath;
    private readonly string _missingPathFormat;

    internal LicenseDialogWindow(LicenseDialogOptions options)
    {
#if IDEVICEINDEX
        IdeviceIndex.AppTheme.EnsureForWindow(this);
#else
        IdeviceGui.Views.AppTheme.EnsureForWindow(this);
#endif
        InitializeComponent();

        Title = options.Title;
        HeaderTextBlock.Text = options.HeaderText;
        BodyTextBox.Text = options.BodyText;
        _actionPath = options.ActionPath;
        _missingPathFormat = options.MissingPathFormat;

        if (string.IsNullOrWhiteSpace(options.ActionButtonText) || string.IsNullOrWhiteSpace(options.ActionPath))
        {
            ActionButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ActionButton.Content = options.ActionButtonText;
        }

        CloseButton.Content = options.CloseButtonText;
    }

    internal static void ShowPrimaryLicense(
        Window? owner,
        string title,
        string headerText,
        string fallbackBodyText,
        string actionButtonText,
        string closeButtonText,
        string missingPathFormat)
    {
        var licensePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "LICENSE"));
        var body = File.Exists(licensePath)
            ? TryReadText(licensePath) ?? fallbackBodyText
            : fallbackBodyText;

        var dialog = new LicenseDialogWindow(new LicenseDialogOptions(
            Title: title,
            HeaderText: headerText,
            BodyText: body,
            ActionButtonText: actionButtonText,
            ActionPath: licensePath,
            CloseButtonText: closeButtonText,
            MissingPathFormat: missingPathFormat))
        {
            Owner = owner,
        };
        dialog.ShowDialog();
    }

    internal static void ShowThirdPartyNotices(
        Window? owner,
        string title,
        string headerText,
        string bodyText,
        string actionButtonText,
        string closeButtonText,
        string missingPathFormat)
    {
        var licensesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "LICENSES"));
        var dialog = new LicenseDialogWindow(new LicenseDialogOptions(
            Title: title,
            HeaderText: headerText,
            BodyText: bodyText,
            ActionButtonText: actionButtonText,
            ActionPath: licensesDir,
            CloseButtonText: closeButtonText,
            MissingPathFormat: missingPathFormat))
        {
            Owner = owner,
        };
        dialog.ShowDialog();
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_actionPath)) return;
        if (!File.Exists(_actionPath) && !Directory.Exists(_actionPath))
        {
            StatusTextBlock.Text = string.Format(_missingPathFormat, Path.GetFileName(_actionPath));
            return;
        }

        try
        {
            if (Directory.Exists(_actionPath))
            {
#if IDEVICEINDEX
                const string elevatedSwitch = "--open-folder";
#else
                const string elevatedSwitch = "--reveal-path";
#endif
                var result = await ShellFolderOpener.RevealAsync(_actionPath, elevatedSwitch);
                if (!result.Ok)
                    StatusTextBlock.Text = string.Format(_missingPathFormat, Path.GetFileName(_actionPath));
            }
            else if (string.IsNullOrEmpty(Path.GetExtension(_actionPath)))
            {
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_actionPath}\"")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Environment.SystemDirectory,
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo(_actionPath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(_actionPath) ?? Environment.SystemDirectory,
                });
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = ex.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

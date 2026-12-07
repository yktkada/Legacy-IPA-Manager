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
    string MissingPathFormat,
    string? OpenFileFailedFormat = null,
    string? CopyButtonText = null,
    string? CopiedStatusText = null);

public partial class LicenseDialogWindow : Window
{
    private readonly string _actionPath;
    private readonly string _missingPathFormat;
    private readonly string? _openFileFailedFormat;
    private readonly string? _copiedStatusText;

    internal LicenseDialogWindow(LicenseDialogOptions options)
    {
#if IDEVICEINDEX
        IdeviceIndex.AppTheme.EnsureForWindow(this);
#elif CYDOWNLOADREFRESH
        CyDownloadRefresh.Views.AppTheme.EnsureForWindow(this);
#else
        IdeviceGui.Views.AppTheme.EnsureForWindow(this);
#endif
        InitializeComponent();

        Title = options.Title;
        HeaderTextBlock.Text = options.HeaderText;
        BodyTextBox.Text = options.BodyText;
        _actionPath = options.ActionPath;
        _missingPathFormat = options.MissingPathFormat;
        _openFileFailedFormat = options.OpenFileFailedFormat;
        _copiedStatusText = options.CopiedStatusText;

        if (string.IsNullOrWhiteSpace(options.ActionButtonText) || string.IsNullOrWhiteSpace(options.ActionPath))
        {
            ActionButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ActionButton.Content = options.ActionButtonText;
        }

        if (!string.IsNullOrWhiteSpace(options.CopyButtonText))
        {
            CopyButton.Content = options.CopyButtonText;
            CopyButton.Visibility = Visibility.Visible;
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
        string missingPathFormat,
        string? openFileFailedFormat = null,
        string? copyButtonText = null,
        string? copiedStatusText = null)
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
            MissingPathFormat: missingPathFormat,
            OpenFileFailedFormat: openFileFailedFormat,
            CopyButtonText: copyButtonText,
            CopiedStatusText: copiedStatusText))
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
        string missingPathFormat,
        string? copyButtonText = null,
        string? copiedStatusText = null)
    {
        var licensesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "LICENSES"));
        var dialog = new LicenseDialogWindow(new LicenseDialogOptions(
            Title: title,
            HeaderText: headerText,
            BodyText: bodyText,
            ActionButtonText: actionButtonText,
            ActionPath: licensesDir,
            CloseButtonText: closeButtonText,
            MissingPathFormat: missingPathFormat,
            CopyButtonText: copyButtonText,
            CopiedStatusText: copiedStatusText))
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
#if IDEVICEINDEX || CYDOWNLOADREFRESH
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
                if (!TryOpenExtensionlessWithNotepad(_actionPath, out var openError))
                    StatusTextBlock.Text = FormatOpenFileFailure(_openFileFailedFormat, _actionPath, openError);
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

    internal static string ResolveNotepadExecutable(Func<string, bool>? fileExists = null)
    {
        var systemNotepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        return (fileExists ?? File.Exists)(systemNotepad) ? systemNotepad : "notepad.exe";
    }

    internal static bool TryOpenExtensionlessWithNotepad(
        string filePath,
        out string? errorMessage,
        Func<ProcessStartInfo, Process?>? processStarter = null,
        Func<string, bool>? fileExists = null)
    {
        try
        {
            var startInfo = new ProcessStartInfo(ResolveNotepadExecutable(fileExists), $"\"{filePath}\"")
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.SystemDirectory,
            };
            _ = (processStarter ?? Process.Start)(startInfo);
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    internal static string FormatOpenFileFailure(string? format, string filePath, string? errorMessage)
    {
        var fileName = Path.GetFileName(filePath);
        if (!string.IsNullOrWhiteSpace(format))
            return string.Format(format, fileName, errorMessage ?? "");
        return string.IsNullOrWhiteSpace(errorMessage) ? fileName : $"{fileName}: {errorMessage}";
    }

    internal static bool TryCopyText(
        string? text,
        out string? errorMessage,
        Action<string>? copyAction = null)
    {
        try
        {
            (copyAction ?? Clipboard.SetText)(text ?? "");
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (TryCopyText(BodyTextBox.Text, out var errorMessage))
        {
            if (!string.IsNullOrWhiteSpace(_copiedStatusText))
                StatusTextBlock.Text = _copiedStatusText;
        }
        else if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            StatusTextBlock.Text = errorMessage;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

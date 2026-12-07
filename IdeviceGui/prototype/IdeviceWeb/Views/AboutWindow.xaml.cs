using System.Diagnostics;
using System.Reflection;
using System.Windows;
using IdeviceWeb.Resources;

namespace IdeviceWeb.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var infoVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var versionText = !string.IsNullOrWhiteSpace(infoVersion)
            ? infoVersion.Split('+')[0]
            : Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        VersionText.Text = Strings.Format(nameof(Strings.About_VersionFormat), versionText);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppContext.BaseDirectory,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell open failure on restricted environments.
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

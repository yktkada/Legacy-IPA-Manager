using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using IdeviceWeb.Configuration;
using IdeviceWeb.Security;
using IdeviceWeb.ViewModels;
using IdeviceWeb.Views;
using IdeviceWeb.Web;
using Xunit;
using WebStrings = IdeviceWeb.Resources.Strings;

namespace IdeviceGui.Tests.IdeviceWeb;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class IdeviceWebUiSmokeTests
{
    public static IEnumerable<object[]> ThemeAndCultureCombinations()
    {
        yield return [ThemeConfig.StyleFluent, ThemeConfig.ColorLight, "zh-CN"];
        yield return [ThemeConfig.StyleFluent, ThemeConfig.ColorDark, "en"];
    }

    [Theory]
    [MemberData(nameof(ThemeAndCultureCombinations))]
    public void MainWindow_And_AboutWindow_Render_Cleanly_WithValidStylesAndConverters(
        string style,
        string colorMode,
        string cultureName)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"ui-{style}-{colorMode}-{cultureName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        Exception? captured = null;
        Dispatcher? threadDispatcher = null;
        var thread = new Thread(() =>
        {
            threadDispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                using var cultureScope = WebStrings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
                var cfg = new ThemeConfig(style, colorMode, MicaEnabled: false, ClickSpringEnabled: false).Normalize();
                var prevTheme = AppTheme.SetActiveConfigForTesting(cfg);
                CertManager? certManager = null;
                KestrelServerHost? host = null;
                WebStatusViewModel? vm = null;
                MainWindow? win = null;
                try
                {
                    certManager = new CertManager(Path.Combine(root, "certs"));
                    var security = new LanSecurityService();
                    host = new KestrelServerHost(certManager, security, _ => { });
                    vm = new WebStatusViewModel(
                        new WebSettings(Language: cultureName, ThemeStyle: style, ThemeMode: colorMode),
                        Path.Combine(root, "settings.json"),
                        host,
                        security);

                    win = new MainWindow(vm)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    AppTheme.EnsureForWindow(win, cfg);

                    win.Show();
                    PumpDispatcher(TimeSpan.FromMilliseconds(80));

                    AssertAllButtonsHaveStyle(win, win);
                    Assert.False(string.IsNullOrWhiteSpace(win.Title));
                    Assert.False(string.IsNullOrWhiteSpace(vm.ToggleButtonText));
                    Assert.True(win.Height >= 680, $"MainWindow default height too small: {win.Height}");
                    Assert.True(win.MinHeight >= 600, $"MainWindow min height too small: {win.MinHeight}");

                    var about = new AboutWindow
                    {
                        Owner = win,
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    AppTheme.EnsureForWindow(about, cfg);
                    about.Show();
                    PumpDispatcher(TimeSpan.FromMilliseconds(40));
                    try
                    {
                        AssertAllButtonsHaveStyle(about, about);
                        var bmp = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(about.AboutAppIconImage.Source);
                        Assert.True(bmp.PixelWidth >= 48, $"AboutWindow icon resolution too low: {bmp.PixelWidth}");
                    }
                    finally
                    {
                        about.Close();
                    }
                }
                finally
                {
                    if (win is not null)
                    {
                        win.AllowExit();
                        win.Close();
                    }
                    if (vm is not null)
                    {
                        vm.FlushPendingSettingsAsync().GetAwaiter().GetResult();
                        vm.FlushPendingLogsAsync().GetAwaiter().GetResult();
                    }
                    if (host is not null)
                        host.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    certManager?.Dispose();
                    PumpDispatcher(TimeSpan.FromMilliseconds(40));
                    AppTheme.SetActiveConfigForTesting(prevTheme);
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(30)))
            {
                threadDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
                Assert.Fail("IdeviceWeb STA UI smoke timed out after 30 seconds.");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort temp cleanup */ }
        }

        if (captured is not null)
            throw new Xunit.Sdk.XunitException($"IdeviceWeb STA UI smoke failed: {captured}");
    }

    private static void AssertAllButtonsHaveStyle(FrameworkElement resourceHost, DependencyObject root)
    {
        Assert.IsType<Style>(resourceHost.TryFindResource(typeof(Button)));
        Assert.IsType<Style>(resourceHost.TryFindResource("Theme_SecondaryButtonStyle"));
        Assert.IsType<Style>(resourceHost.TryFindResource("Theme_AccentButtonStyle"));
        var buttons = CollectVisualDescendants<Button>(root);
        Assert.NotEmpty(buttons);
        foreach (var button in buttons)
        {
            Assert.False(
                button.Style is null && button.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue,
                $"Button '{button.Content}' has a local Style binding that resolved to null.");
            Assert.NotNull(button.Template);
        }
    }

    private static List<T> CollectVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                list.Add(match);
            list.AddRange(CollectVisualDescendants<T>(child));
        }
        return list;
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}

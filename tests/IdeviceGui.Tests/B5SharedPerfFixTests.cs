using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>B5-SharedAfcAndTheme：主题叠层 Opacity 切换与 Mica/ClickSpring 单项变更免重载回归。</summary>
[Trait("Category", "Unit")]
public sealed class B5SharedThemeGuardTests
{
    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Fact]
    public void ThemeOverlays_ToggleOpacityInsteadOfVisibility()
    {
        var themesDir = Path.Combine(
            RepoRoot(),
            "IdeviceGui", "prototype", "IdeviceShared.Wpf", "Themes");
        var files = new[]
        {
            "Theme.Fluent.xaml",
            "Theme.Fluent.Deferred.xaml",
        };

        var checkedOverlays = 0;
        foreach (var file in files)
        {
            var doc = XDocument.Load(Path.Combine(themesDir, file));
            foreach (var border in doc.Descendants().Where(e => e.Name.LocalName == "Border"))
            {
                var name = border.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value;
                if (name is not ("StateOverlay" or "HoverOverlay"))
                    continue;

                checkedOverlays++;
                Assert.Null(border.Attribute("Visibility"));
                Assert.Equal("0", border.Attribute("Opacity")?.Value);
                Assert.Equal("False", border.Attribute("IsHitTestVisible")?.Value);
            }

            foreach (var setter in doc.Descendants().Where(e => e.Name.LocalName == "Setter"))
            {
                var target = setter.Attribute("TargetName")?.Value;
                if (target is not ("StateOverlay" or "HoverOverlay"))
                    continue;

                Assert.NotEqual("Visibility", setter.Attribute("Property")?.Value);
                if (setter.Attribute("Property")?.Value == "Opacity")
                    Assert.Equal("1", setter.Attribute("Value")?.Value);
            }
        }

        Assert.True(checkedOverlays >= 17, $"Expected >=17 overlay definitions, got {checkedOverlays}");
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class B5SharedThemeLiveTests
{
    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void ApplyLiveThemeState_OnlyClickSpringOrMicaChange_ReusesDictionariesAndBrushes()
    {
        RunOnSta(() =>
        {
            var cfg = new IdeviceGui.Views.ThemeConfig(
                IdeviceGui.Views.ThemeConfig.StyleFluent,
                IdeviceGui.Views.ThemeConfig.ColorLight,
                MicaEnabled: true,
                ClickSpringEnabled: false);
            var prev = IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(cfg);
            var fired = 0;
            Action handler = () => fired++;
            IdeviceGui.Views.AppTheme.ThemeChanged += handler;
            try
            {
                var dict = new ResourceDictionary();
                Assert.True(IdeviceGui.Views.AppTheme.ApplyLiveCore(dict, Array.Empty<Window>(), cfg));
                Assert.Equal(1, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                var coreRef = dict.MergedDictionaries[0];
                var deferredRef = dict.MergedDictionaries[1];
                var brushBefore = dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey];
                Assert.NotNull(brushBefore);

                // 仅 ClickSpring 变化：广播 ThemeChanged 并更新全局开关，但不重解析字典/重算画刷。
                Assert.True(IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorLight,
                        MicaEnabled: true,
                        ClickSpringEnabled: true)));
                Assert.Equal(2, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                Assert.Same(coreRef, dict.MergedDictionaries[0]);
                Assert.Same(deferredRef, dict.MergedDictionaries[1]);
                Assert.Same(brushBefore, dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]);
                Assert.True(ThemeEffects.IsGlobalClickSpringEnabled);

                // 仅 Mica 变化：同样跳过字典重载。
                Assert.True(IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorLight,
                        MicaEnabled: false,
                        ClickSpringEnabled: true)));
                Assert.Equal(3, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                Assert.Same(coreRef, dict.MergedDictionaries[0]);
                Assert.Same(deferredRef, dict.MergedDictionaries[1]);
                Assert.Same(brushBefore, dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]);

                // 切暗色：视觉主题真实变化，仍重载字典并重算画刷。
                Assert.True(IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorDark,
                        MicaEnabled: false,
                        ClickSpringEnabled: true)));
                Assert.Equal(4, fired);
                Assert.NotSame(coreRef, dict.MergedDictionaries[0]);
                Assert.NotSame(brushBefore, dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]);
            }
            finally
            {
                IdeviceGui.Views.AppTheme.ThemeChanged -= handler;
                IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(prev);
            }
        });
    }
}

[Trait("Category", "Unit")]
public sealed class B5AtomicFileWriterStopRootTests
{
    [Fact]
    public void WriteWithStaging_ReparseStopAtRoot_StillRejectsNestedJunction()
    {
        using var ws = new TestWorkspace("b5-atomic-stop-root");
        var root = Directory.CreateDirectory(ws.Full("out")).FullName;
        var realDir = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        var junctionDir = Path.Combine(root, "junction");
        var (created, _) = TestBoundaryHelpers.TryCreateJunction(junctionDir, realDir);
        if (!created)
            return;

        try
        {
            var target = Path.Combine(junctionDir, "x.dat");
            var staging = target + ".part";
            var invoked = false;

            var ok = AtomicFileWriter.WriteWithStaging(
                target,
                staging,
                s =>
                {
                    invoked = true;
                    s.WriteByte(0x42);
                    return true;
                },
                mode: FileMode.Create,
                reparseStopAtRoot: root);

            Assert.False(ok);
            Assert.False(invoked);
            Assert.False(File.Exists(target));
        }
        finally
        {
            TestBoundaryHelpers.DeleteDirectoryIfExists(junctionDir);
        }
    }

    [Fact]
    public void WriteWithStaging_ReparseStopAtRoot_CommitsNormalPath()
    {
        using var ws = new TestWorkspace("b5-atomic-stop-root-ok");
        var root = Directory.CreateDirectory(ws.Full("out")).FullName;
        var target = Path.Combine(root, "sub", "x.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staging = target + ".part";

        var ok = AtomicFileWriter.WriteWithStaging(
            target,
            staging,
            s =>
            {
                s.Write([1, 2, 3]);
                return true;
            },
            reparseStopAtRoot: ws.Root);

        Assert.True(ok);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
        Assert.False(File.Exists(staging));
    }
}
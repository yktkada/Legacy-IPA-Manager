using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.ViewModels;
using IdeviceGui.Services;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Microsoft.Data.Sqlite;
using Xunit;
using CyAppPaths = CyDownloadRefresh.Infrastructure.AppPaths;
using CyAppTheme = CyDownloadRefresh.Views.AppTheme;
using CyFileLog = CyDownloadRefresh.Infrastructure.FileLog;
using CyStrings = CyDownloadRefresh.Resources.Strings;
using CyThemeConfig = CyDownloadRefresh.Views.ThemeConfig;
using GuiAppPaths = IdeviceGui.Services.AppPaths;
using GuiAppTheme = IdeviceGui.Views.AppTheme;
using GuiThemeConfig = IdeviceGui.Views.ThemeConfig;
using IndexAppTheme = IdeviceIndex.AppTheme;
using IndexThemeConfig = IdeviceIndex.ThemeConfig;

namespace IdeviceGui.Tests.Ui;

/// <summary>
/// Opt-in release screenshot generator using RenderTargetBitmap and realistic large-scale synthetic data:
///   - Legacy IPA Manager (main): 1,000 library rows with generated app icons + active queue
///   - IPA Browser (index):       100,000 SQLite entries with generated PNG icons &amp; descriptions
///   - CyDownload (cydownload):   10,000 APT packages across 4 repositories
/// Set IDEVICEGUI_SCREENSHOT_DIR to an output folder (e.g. assets/screenshots) and run:
///   dotnet test tests/IdeviceGui.Tests/IdeviceGui.Tests.csproj -c Release -- --filter-class "IdeviceGui.Tests.Ui.ReleaseScreenshotGeneratorTests"
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
[Trait("Category", "Integration")]
public sealed class ReleaseScreenshotGeneratorTests
{
    public const string OutputDirEnvVar = "IDEVICEGUI_SCREENSHOT_DIR";

    private const int WindowWidth = 1280;
    private const int WindowHeight = 760;

    private const int MainRowCount = 1_000;
    private const int IndexRowCount = 100_000;
    private const int CyDownloadPackageCount = 10_000;
    private const int IconPaletteSize = 24;

    private static readonly (string LangTag, string CultureName)[] Languages =
    [
        ("zh", "zh-CN"),
        ("en", "en-US"),
    ];

    private static readonly (string ModeTag, string ColorMode)[] Modes =
    [
        ("light", GuiThemeConfig.ColorLight),
        ("dark", GuiThemeConfig.ColorDark),
    ];

    private static readonly (string Name, string BundlePrefix, string Category, string Subgenre, string Dev)[] AppTemplates =
    [
        ("Pocket Arcade", "com.sample.arcade", "Games", "Arcade", "Northstar Studio"),
        ("Classic Maps", "com.sample.maps", "Navigation", "", "MapWorks Lab"),
        ("Retro Weather", "com.sample.weather", "Weather", "", "Skyline Apps"),
        ("NotePad Lite", "com.sample.notes", "Productivity", "", "ClearType Soft"),
        ("SoundPad Mini", "com.sample.soundpad", "Music", "", "AudioCraft"),
        ("Vector Race", "com.sample.race", "Games", "Racing", "Apex Mobile"),
        ("Calc Pro", "com.sample.calc", "Utilities", "", "Numeric Labs"),
        ("PhotoFX", "com.sample.photofx", "Photo & Video", "", "Lens Studio"),
        ("Star Puzzle", "com.sample.puzzle", "Games", "Puzzle", "Grid Games"),
        ("RSS Reader", "com.sample.reader", "News", "", "PaperInk"),
        ("Clock Timer", "com.sample.clock", "Utilities", "", "ChronoDev"),
        ("Sketch Book", "com.sample.sketch", "Graphics", "", "BrushLine"),
        ("File Vault", "com.sample.vault", "Utilities", "", "SafeBox"),
        ("Chess Classic", "com.sample.chess", "Games", "Board", "BoardMaster"),
        ("Podcast Box", "com.sample.podcast", "Entertainment", "", "WaveCast"),
        ("Markdown Pad", "com.sample.mdpad", "Productivity", "", "PlainText Co"),
        ("Unit Convert", "com.sample.units", "Utilities", "", "Metric Tools"),
        ("Space Shooter", "com.sample.space", "Games", "Action", "Orbit Interactive"),
        ("Habit Tracker", "com.sample.habits", "Lifestyle", "", "DailyLoop"),
        ("Transit Guide", "com.sample.transit", "Navigation", "", "MetroLine"),
        ("PDF Viewer", "com.sample.pdf", "Productivity", "", "DocStream"),
        ("Synth Keys", "com.sample.synth", "Music", "", "ToneLab"),
        ("Word Match", "com.sample.words", "Games", "Word", "LexiPlay"),
        ("Compass Plus", "com.sample.compass", "Navigation", "", "FieldGear"),
    ];

    private static readonly (Color Top, Color Bottom, string Glyph)[] IconStyles =
    [
        (Color.FromRgb(0x4F, 0x9D, 0xFF), Color.FromRgb(0x1D, 0x5B, 0xD6), "★"),
        (Color.FromRgb(0x34, 0xC7, 0x59), Color.FromRgb(0x19, 0x87, 0x3D), "◈"),
        (Color.FromRgb(0xFF, 0x9F, 0x0A), Color.FromRgb(0xD9, 0x6B, 0x00), "☀"),
        (Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0xE0, 0x9F, 0x00), "✎"),
        (Color.FromRgb(0xFF, 0x45, 0x3A), Color.FromRgb(0xC0, 0x1F, 0x28), "♪"),
        (Color.FromRgb(0x5E, 0x5C, 0xE6), Color.FromRgb(0x36, 0x34, 0xA3), "▶"),
        (Color.FromRgb(0x64, 0xD2, 0xFF), Color.FromRgb(0x0A, 0x84, 0xC1), "÷"),
        (Color.FromRgb(0xBF, 0x5A, 0xF2), Color.FromRgb(0x7A, 0x24, 0xB8), "◉"),
        (Color.FromRgb(0xFF, 0x64, 0x82), Color.FromRgb(0xC9, 0x2A, 0x52), "◆"),
        (Color.FromRgb(0xFF, 0x8C, 0x42), Color.FromRgb(0xC8, 0x4B, 0x11), "☰"),
        (Color.FromRgb(0x30, 0xB0, 0xC7), Color.FromRgb(0x0E, 0x74, 0x90), "◷"),
        (Color.FromRgb(0x2D, 0xD4, 0xBF), Color.FromRgb(0x0F, 0x76, 0x6E), "✿"),
        (Color.FromRgb(0x60, 0x7D, 0x8B), Color.FromRgb(0x37, 0x47, 0x4F), "▣"),
        (Color.FromRgb(0x8D, 0x6E, 0x63), Color.FromRgb(0x4E, 0x34, 0x2E), "♛"),
        (Color.FromRgb(0xA8, 0x55, 0xF7), Color.FromRgb(0x6B, 0x21, 0xA8), "◎"),
        (Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x1E, 0x40, 0xAF), "¶"),
        (Color.FromRgb(0x10, 0xB9, 0x81), Color.FromRgb(0x04, 0x78, 0x57), "⇄"),
        (Color.FromRgb(0x1E, 0x29, 0x3B), Color.FromRgb(0x0F, 0x17, 0x2A), "▲"),
        (Color.FromRgb(0xEC, 0x48, 0x99), Color.FromRgb(0x9D, 0x17, 0x4D), "✓"),
        (Color.FromRgb(0x06, 0xB6, 0xD4), Color.FromRgb(0x0E, 0x74, 0x90), "⊞"),
        (Color.FromRgb(0xEF, 0x44, 0x44), Color.FromRgb(0x99, 0x1B, 0x1B), "▤"),
        (Color.FromRgb(0x63, 0x66, 0xF1), Color.FromRgb(0x37, 0x30, 0xA3), "≋"),
        (Color.FromRgb(0x84, 0xCC, 0x16), Color.FromRgb(0x3F, 0x62, 0x12), "A"),
        (Color.FromRgb(0x0E, 0xA5, 0xE9), Color.FromRgb(0x03, 0x69, 0xA1), "✦"),
    ];

    [Fact]
    public void Capture_AllReleaseScreenshots_WhenOutputDirConfigured()
    {
        var outDir = Environment.GetEnvironmentVariable(OutputDirEnvVar);
        if (string.IsNullOrWhiteSpace(outDir))
            return;

        Directory.CreateDirectory(outDir);

        foreach (var (langTag, cultureName) in Languages)
        {
            foreach (var (modeTag, colorMode) in Modes)
            {
                CaptureMainWindow(outDir, langTag, cultureName, modeTag, colorMode);
                CaptureIndexWindow(outDir, langTag, cultureName, modeTag, colorMode);
                CaptureCyDownloadWindow(outDir, langTag, cultureName, modeTag, colorMode);
            }
        }
    }

    private static void CaptureMainWindow(string outDir, string langTag, string cultureName, string modeTag, string colorMode)
    {
        using var ws = new TestWorkspace($"shot-main-{langTag}-{modeTag}");
        RunOnSta(() =>
        {
            var prevData = Environment.GetEnvironmentVariable(GuiAppPaths.DataDirectoryEnvVar);
            Environment.SetEnvironmentVariable(GuiAppPaths.DataDirectoryEnvVar, ws.Full("data"));
            try
            {
                using var cultureScope = IdeviceGui.Resources.Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
                var cfg = new GuiThemeConfig(GuiThemeConfig.StyleFluent, colorMode, false, false).Normalize();
                var prevTheme = GuiAppTheme.SetActiveConfigForTesting(cfg);
                try
                {
                    var icons = BuildIconBitmaps();
                    var win = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root)
                    {
                        Width = WindowWidth,
                        Height = WindowHeight,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 60,
                        Top = 40,
                        Topmost = true,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var vm = Assert.IsType<MainViewModel>(win.DataContext);
                    try
                    {
                        GuiAppTheme.EnsureForWindow(win, cfg);
                        win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(220));

                        var rows = BuildSampleLibraryRows(MainRowCount, icons);
                        foreach (var r in rows)
                            r.RefreshThemeAppearance();

                        BindingOperations.ClearBinding(win.LibraryGrid, ItemsControl.ItemsSourceProperty);
                        BindingOperations.ClearBinding(win.LibraryGrid, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                        win.ApplyLibraryColumns(LibraryColumns.DefaultStates);
                        win.LibraryGrid.ItemsSource = rows;
                        win.LibraryGrid.SelectedItem = rows[1];

                        if (win.FindName("LibraryEmptyHintBorder") is UIElement emptyHint)
                            emptyHint.Visibility = Visibility.Collapsed;
                        if (win.FindName("LibraryCount") is TextBlock countText)
                            countText.Text = langTag == "zh" ? $"{MainRowCount:N0} 个包" : $"{MainRowCount:N0} pkgs";

                        var queueBox = win.FindName("QueueList") as ListBox;
                        if (queueBox is not null)
                        {
                            var jobs = new[]
                            {
                                new JobViewModel(
                                    new QueueItem
                                    {
                                        Udid = "demo-device-0001",
                                        Kind = JobKind.Install,
                                        BundleId = "com.sample.arcade.001",
                                        FilePath = Path.Combine(ws.Root, "PocketArcade_1.5.0.ipa"),
                                        ExpectedUncompressedBytes = 39_100_000,
                                    },
                                    "Demo iPhone 4S")
                                {
                                    Status = QueueStatus.Installing,
                                    Percent = 62,
                                },
                                new JobViewModel(
                                    new QueueItem
                                    {
                                        Udid = "demo-device-0001",
                                        Kind = JobKind.Install,
                                        BundleId = "com.sample.maps.002",
                                        FilePath = Path.Combine(ws.Root, "ClassicMaps_2.4.1.ipa"),
                                        ExpectedUncompressedBytes = 52_000_000,
                                    },
                                    "Demo iPhone 4S")
                                {
                                    Status = QueueStatus.Pending,
                                },
                                new JobViewModel(
                                    new QueueItem
                                    {
                                        Udid = "demo-device-0001",
                                        Kind = JobKind.Install,
                                        BundleId = "com.sample.calc.006",
                                        FilePath = Path.Combine(ws.Root, "CalcPro_3.0.2.ipa"),
                                        ExpectedUncompressedBytes = 9_800_000,
                                    },
                                    "Demo iPhone 4S")
                                {
                                    Status = QueueStatus.Done,
                                    Percent = 100,
                                },
                            };
                            BindingOperations.ClearBinding(queueBox, ItemsControl.ItemsSourceProperty);
                            BindingOperations.ClearBinding(queueBox, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                            queueBox.ItemsSource = jobs;
                        }

                        PumpDispatcher(TimeSpan.FromMilliseconds(350));
                        win.UpdateLayout();
                        SaveWindowPng(win, Path.Combine(outDir, $"main-{langTag}-{modeTag}.png"));
                    }
                    finally
                    {
                        CloseWindowAndPump(win);
                        PumpUntilCompleted(vm.ShutdownAsync());
                        vm.DetachAppEvents();
                    }
                }
                finally
                {
                    GuiAppTheme.SetActiveConfigForTesting(prevTheme);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(GuiAppPaths.DataDirectoryEnvVar, prevData);
            }
        });
    }

    private static void CaptureIndexWindow(string outDir, string langTag, string cultureName, string modeTag, string colorMode)
    {
        using var ws = new TestWorkspace($"shot-idx-{langTag}-{modeTag}");
        RunOnSta(() =>
        {
            var icons = BuildIconBitmaps();
            var dbPath = CreateSampleIndexDb(ws, IndexRowCount, icons);

            using var cultureScope = IdeviceIndex.Resources.Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
            var cfg = new IndexThemeConfig(IndexThemeConfig.StyleFluent, colorMode, false, false).Normalize();
            var prevTheme = IndexAppTheme.SetActiveConfigForTesting(cfg);
            try
            {
                var win = new IdeviceIndex.MainWindow(dbPath)
                {
                    Width = WindowWidth,
                    Height = WindowHeight,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 60,
                    Top = 40,
                    Topmost = true,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                try
                {
                    IndexAppTheme.EnsureForWindow(win, cfg);
                    win.Show();
                    PumpDispatcher(TimeSpan.FromMilliseconds(850));

                    if (win.FindName("PathText") is TextBlock pathText)
                        pathText.Text = @"index\index.db";

                    // Ensure visible rows have crisp icons loaded synchronously before capture.
                    if (win.ResultsGrid.Items.Count > 0)
                    {
                        var count = Math.Min(30, win.ResultsGrid.Items.Count);
                        for (var i = 0; i < count; i++)
                        {
                            if (win.ResultsGrid.Items[i] is IdeviceIndex.IndexRow row)
                                row.Icon ??= icons[(i * 5 + 3) % icons.Length];
                        }
                        win.ResultsGrid.SelectedIndex = 0;
                    }

                    PumpDispatcher(TimeSpan.FromMilliseconds(950));
                    win.UpdateLayout();
                    SaveWindowPng(win, Path.Combine(outDir, $"index-{langTag}-{modeTag}.png"));
                }
                finally
                {
                    CloseWindowAndPump(win);
                }
            }
            finally
            {
                IndexAppTheme.SetActiveConfigForTesting(prevTheme);
            }
        });
    }

    private static void CaptureCyDownloadWindow(string outDir, string langTag, string cultureName, string modeTag, string colorMode)
    {
        using var ws = new TestWorkspace($"shot-cyd-{langTag}-{modeTag}");
        var prevData = Environment.GetEnvironmentVariable(CyAppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(CyAppPaths.DataDirectoryEnvVar, ws.Full("cydownload"));
        try
        {
            RunOnSta(() =>
            {
                using var cultureScope = CyStrings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
                var cfg = new CyThemeConfig(CyThemeConfig.StyleFluent, colorMode, false, false).Normalize();
                var prevTheme = CyAppTheme.SetActiveConfigForTesting(cfg);
                try
                {
                    var dbPath = Path.Combine(ws.Root, "cydownload", "archive.db");
                    using var db = ArchiveDatabase.Open(dbPath);
                    var repo = new PackageRepository(db);
                    SeedSampleCyDownloadRepos(db, CyDownloadPackageCount);

                    using var log = new CyFileLog(Path.Combine(ws.Root, "logs", "cydownload.log"));
                    using var vm = new CyDownloadMainViewModel(db, repo, new AppSettings
                    {
                        ThemeStyle = CyThemeConfig.StyleFluent,
                        ColorMode = colorMode,
                        MicaEnabled = false,
                        Language = cultureName,
                    }, log);

                    var win = new CyDownloadRefresh.Views.MainWindow(vm)
                    {
                        Width = WindowWidth,
                        Height = WindowHeight,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 60,
                        Top = 40,
                        Topmost = true,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    try
                    {
                        CyAppTheme.EnsureForWindow(win, cfg);
                        win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(600));
                        win.UpdateLayout();
                        SaveWindowPng(win, Path.Combine(outDir, $"cydownload-{langTag}-{modeTag}.png"));
                    }
                    finally
                    {
                        CloseWindowAndPump(win);
                    }
                }
                finally
                {
                    CyAppTheme.SetActiveConfigForTesting(prevTheme);
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(CyAppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    private static BitmapSource[] BuildIconBitmaps()
    {
        var result = new BitmapSource[IconPaletteSize];
        const int size = 64;
        var typeface = new Typeface(new FontFamily("Segoe UI Symbol, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        for (var i = 0; i < IconPaletteSize; i++)
        {
            var (top, bottom, glyph) = IconStyles[i % IconStyles.Length];
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var bg = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
                dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, size, size), 14, 14);

                var gloss = new LinearGradientBrush(
                    Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
                    new Point(0, 0),
                    new Point(0, 1));
                dc.DrawRoundedRectangle(gloss, null, new Rect(2, 2, size - 4, size * 0.48), 12, 12);

                var ft = new FormattedText(
                    glyph,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    30,
                    Brushes.White,
                    1.0);
                dc.DrawText(ft, new Point((size - ft.Width) / 2.0, (size - ft.Height) / 2.0 - 1));
            }

            var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            result[i] = rtb;
        }
        return result;
    }

    private static LibraryRow[] BuildSampleLibraryRows(int count, BitmapSource[] icons)
    {
        string[] arches = ["armv6", "armv7", "armv6 armv7", "armv7 arm64", "arm64"];
        string[] families = ["3.5\"", "3.5\" Retina", "4\"", "3.5\" + iPad", "4\" + iPad", "iPad Retina"];
        string[] minOsList = ["3.1.3", "4.0", "4.3", "5.0", "5.1.1", "6.0", "7.0", "8.0", "9.0"];
        string[] origins = [PackageOrigin.Original, PackageOrigin.Decrypted, PackageOrigin.Original, PackageOrigin.Resigned, PackageOrigin.Decrypted];
        string[] crypts = ["encrypted", "decrypted", "unencrypted", "decrypted", "encrypted"];

        var rows = new LibraryRow[count];
        for (var i = 0; i < count; i++)
        {
            var tpl = AppTemplates[i % AppTemplates.Length];
            var groupIdx = i / 2; // Pair consecutive items for realistic multi-version grouping
            var isSecondVer = (i % 2) == 1 && i < 20;
            var bundleId = i < 20
                ? $"{AppTemplates[groupIdx % AppTemplates.Length].BundlePrefix}.{groupIdx + 1:D3}"
                : $"{tpl.BundlePrefix}.{i + 1:D4}";
            var name = i < 20
                ? AppTemplates[groupIdx % AppTemplates.Length].Name
                : (i < AppTemplates.Length ? tpl.Name : $"{tpl.Name} {(i / AppTemplates.Length) + 1}");
            var version = isSecondVer ? $"1.{i % 5 + 4}.0" : $"{(i % 4) + 1}.{i % 10}.{i % 3}";
            var fileSize = 2_400_000L + ((long)(i * 73 % 210) * 1_000_000L);
            var appSize = fileSize * 2 + (i % 5) * 1_200_000L;

            var installed = i switch
            {
                0 or 2 or 6 => LibraryInstalledState.Yes,
                1 or 3 => LibraryInstalledState.OtherVersion,
                _ => (i % 11 == 0) ? LibraryInstalledState.Yes : LibraryInstalledState.None,
            };

            rows[i] = new LibraryRow
            {
                Id = i + 1,
                BundleId = bundleId,
                Name = name,
                Version = version,
                MinOs = minOsList[i % minOsList.Length],
                Arch = arches[i % arches.Length],
                DeviceFamilyText = families[i % families.Length],
                OriginKind = origins[i % origins.Length],
                CryptState = crypts[i % crypts.Length],
                FileSize = fileSize,
                AppSize = appSize,
                ExistsFlag = true,
                InstalledState = installed,
                IsMultiSelected = i == 4,
                Icon = icons[i % icons.Length],
                FilePath = $"SampleLibrary\\{name.Replace(' ', '_')}_{version}.ipa",
            };
        }
        return rows;
    }

    private static string CreateSampleIndexDb(TestWorkspace ws, int count, BitmapSource[] icons)
    {
        var dir = ws.Full("index");
        var iconsDir = Path.Combine(dir, "icons");
        Directory.CreateDirectory(iconsDir);

        for (var i = 0; i < icons.Length; i++)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(icons[i]));
            using var fs = File.Create(Path.Combine(iconsDir, $"icon_{i:D2}.png"));
            enc.Save(fs);
        }

        var dbPath = Path.Combine(dir, "index.db");
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = """
                PRAGMA journal_mode = MEMORY;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = MEMORY;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY,
                    bundle_id TEXT NOT NULL,
                    bundle_lower TEXT NOT NULL,
                    title TEXT NOT NULL,
                    version TEXT,
                    min_os TEXT,
                    min_os_num INTEGER,
                    size INTEGER,
                    size_exact INTEGER NOT NULL,
                    device_mask INTEGER NOT NULL,
                    icon TEXT,
                    category TEXT,
                    subgenre TEXT,
                    developer TEXT
                );
                CREATE TABLE sources (
                    id           INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id     TEXT NOT NULL,
                    source_id    TEXT NOT NULL,
                    url          TEXT NOT NULL,
                    page         TEXT,
                    size         INTEGER NOT NULL DEFAULT 0,
                    sha256       TEXT,
                    status       TEXT NOT NULL DEFAULT 'ok',
                    last_checked TEXT
                );
                CREATE TABLE descriptions (
                    entry_id TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    text TEXT NOT NULL
                );
                INSERT INTO meta VALUES ('schema_version', '1');
                INSERT INTO meta VALUES ('entry_count', '100000');
                """;
            pragma.ExecuteNonQuery();
        }

        int[] minOsNums = [30103, 40000, 40300, 50000, 50101, 60000, 70000, 80000, 90000];
        string[] minOsStrs = ["3.1.3", "4.0", "4.3", "5.0", "5.1.1", "6.0", "7.0", "8.0", "9.0"];
        int[] deviceMasks = [1, 2, 3, 7];

        using var tx = conn.BeginTransaction();
        using var insEntry = conn.CreateCommand();
        insEntry.Transaction = tx;
        insEntry.CommandText = "INSERT INTO entries VALUES ($id,$b,$bl,$t,$v,$mo,$mn,$sz,1,$dm,$ic,$cat,$sub,$dev)";
        var pId = insEntry.Parameters.Add("$id", SqliteType.Text);
        var pB = insEntry.Parameters.Add("$b", SqliteType.Text);
        var pBl = insEntry.Parameters.Add("$bl", SqliteType.Text);
        var pT = insEntry.Parameters.Add("$t", SqliteType.Text);
        var pV = insEntry.Parameters.Add("$v", SqliteType.Text);
        var pMo = insEntry.Parameters.Add("$mo", SqliteType.Text);
        var pMn = insEntry.Parameters.Add("$mn", SqliteType.Integer);
        var pSz = insEntry.Parameters.Add("$sz", SqliteType.Integer);
        var pDm = insEntry.Parameters.Add("$dm", SqliteType.Integer);
        var pIc = insEntry.Parameters.Add("$ic", SqliteType.Text);
        var pCat = insEntry.Parameters.Add("$cat", SqliteType.Text);
        var pSub = insEntry.Parameters.Add("$sub", SqliteType.Text);
        var pDev = insEntry.Parameters.Add("$dev", SqliteType.Text);

        using var insSrc = conn.CreateCommand();
        insSrc.Transaction = tx;
        insSrc.CommandText = "INSERT INTO sources (entry_id, source_id, url, page, size, sha256, status, last_checked) VALUES ($id,'archive',$url,'',$sz,NULL,'ok',NULL)";
        var psId = insSrc.Parameters.Add("$id", SqliteType.Text);
        var psUrl = insSrc.Parameters.Add("$url", SqliteType.Text);
        var psSz = insSrc.Parameters.Add("$sz", SqliteType.Integer);

        using var insDesc = conn.CreateCommand();
        insDesc.Transaction = tx;
        insDesc.CommandText = "INSERT INTO descriptions VALUES ($id,$lang,$txt)";
        var pdId = insDesc.Parameters.Add("$id", SqliteType.Text);
        var pdLang = insDesc.Parameters.Add("$lang", SqliteType.Text);
        var pdTxt = insDesc.Parameters.Add("$txt", SqliteType.Text);

        for (var i = 0; i < count; i++)
        {
            var tpl = AppTemplates[i % AppTemplates.Length];
            var suffix = i / AppTemplates.Length + 1;
            var id = $"pkg-{i:D6}";
            var isDup = i < 20 && (i % 2) == 1;
            var baseTpl = i < 20 ? AppTemplates[i / 2] : tpl;
            var bundle = i < 20 ? $"{baseTpl.BundlePrefix}.{(i / 2) + 1:D3}" : $"{tpl.BundlePrefix}.{suffix:D4}";
            var title = i < 20 ? baseTpl.Name : (suffix == 1 ? tpl.Name : $"{tpl.Name} {suffix}");
            var ver = isDup ? "1.5.0" : $"{(i % 4) + 1}.{i % 10}.{i % 3}";
            var osIdx = i % minOsStrs.Length;
            var sz = 1_800_000L + (long)((i * 97) % 180) * 1_000_000L;
            var iconRel = $"icons/icon_{(i * 7 + suffix) % icons.Length:D2}.png";

            pId.Value = id;
            pB.Value = bundle;
            pBl.Value = bundle.ToLowerInvariant();
            pT.Value = title;
            pV.Value = ver;
            pMo.Value = minOsStrs[osIdx];
            pMn.Value = minOsNums[osIdx];
            pSz.Value = sz;
            pDm.Value = deviceMasks[i % deviceMasks.Length];
            pIc.Value = iconRel;
            pCat.Value = baseTpl.Category;
            pSub.Value = baseTpl.Subgenre;
            pDev.Value = baseTpl.Dev;
            insEntry.ExecuteNonQuery();

            psId.Value = id;
            psUrl.Value = $"https://example.invalid/{bundle}-{ver}.ipa";
            psSz.Value = sz;
            insSrc.ExecuteNonQuery();

            if (i < 200 || baseTpl.Name == "Calc Pro" && i < 2_500)
            {
                pdId.Value = id;
                pdLang.Value = "en";
                pdTxt.Value = $"Sample release entry for {title} ({ver}). Packaged with synthetic metadata for legacy iOS compatibility preview.";
                insDesc.ExecuteNonQuery();

                pdLang.Value = "zh-CN";
                pdTxt.Value = $"{title}（{ver}）的合成演示简介，仅用于旧版 iOS 离线索引界面预览，不含真实下载地址。";
                insDesc.ExecuteNonQuery();
            }
        }
        tx.Commit();

        using (var idx = conn.CreateCommand())
        {
            idx.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_entries_bundle_lower ON entries(bundle_lower);
                CREATE INDEX IF NOT EXISTS ix_entries_title ON entries(title);
                CREATE INDEX IF NOT EXISTS ix_sources_entry ON sources(entry_id);
                """;
            idx.ExecuteNonQuery();
        }
        return dbPath;
    }

    private static void SeedSampleCyDownloadRepos(ArchiveDatabase db, int totalPackages)
    {
        var repos = new[]
        {
            ("saurik", "http://apt.saurik.com", "ios/793.00", "main", 1, 1000),
            ("BigBoss", "http://apt.thebigboss.org/repofiles/cydia", "stable", "main", 2, 4500),
            ("ModMyi", "http://apt.modmyi.com", "stable", "main", 3, 2500),
            ("ZodTTD & MacCiti", "http://cydia.zodttd.com/repo/cydia", "stable", "main", 4, 2000),
        };
        var sections = new[] { "Tweaks", "System", "Utilities", "Themes", "Networking", "Development", "Games", "Localization" };
        var minIosVals = new[] { "3.1.3", "4.0", "5.0", "6.0", "7.0", "8.0", "9.0", "" };
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var insRepo = conn.CreateCommand();
            insRepo.Transaction = tx;
            insRepo.CommandText = """
                INSERT OR REPLACE INTO repos
                  (name, base_url, layout, suite, component, priority, headers_json, last_fetch, pkg_count)
                VALUES ($n, $u, 'Dists', $s, $c, $p, NULL, $at, $cnt)
                """;
            var prN = insRepo.Parameters.Add("$n", SqliteType.Text);
            var prU = insRepo.Parameters.Add("$u", SqliteType.Text);
            var prS = insRepo.Parameters.Add("$s", SqliteType.Text);
            var prC = insRepo.Parameters.Add("$c", SqliteType.Text);
            var prP = insRepo.Parameters.Add("$p", SqliteType.Integer);
            var prAt = insRepo.Parameters.Add("$at", SqliteType.Text);
            var prCnt = insRepo.Parameters.Add("$cnt", SqliteType.Integer);

            using var insPkg = conn.CreateCommand();
            insPkg.Transaction = tx;
            insPkg.CommandText = """
                INSERT INTO packages
                  (package_id, name, version, architecture, section, maintainer, author, website, depiction,
                   description, depends, predepends, provides, tags, filename, size, installed_size, md5, sha256, repo, min_ios)
                VALUES
                  ($pid, $name, $ver, 'iphoneos-arm', $sec, $mnt, $auth, NULL, NULL,
                   $desc, $dep, NULL, NULL, NULL, $fn, $sz, $isz, NULL, NULL, $repo, $min)
                """;
            var pPid = insPkg.Parameters.Add("$pid", SqliteType.Text);
            var pName = insPkg.Parameters.Add("$name", SqliteType.Text);
            var pVer = insPkg.Parameters.Add("$ver", SqliteType.Text);
            var pSec = insPkg.Parameters.Add("$sec", SqliteType.Text);
            var pMnt = insPkg.Parameters.Add("$mnt", SqliteType.Text);
            var pAuth = insPkg.Parameters.Add("$auth", SqliteType.Text);
            var pDesc = insPkg.Parameters.Add("$desc", SqliteType.Text);
            var pDep = insPkg.Parameters.Add("$dep", SqliteType.Text);
            var pFn = insPkg.Parameters.Add("$fn", SqliteType.Text);
            var pSz = insPkg.Parameters.Add("$sz", SqliteType.Integer);
            var pIsz = insPkg.Parameters.Add("$isz", SqliteType.Integer);
            var pRepo = insPkg.Parameters.Add("$repo", SqliteType.Text);
            var pMin = insPkg.Parameters.Add("$min", SqliteType.Text);

        string[] cyNames =
        [
            "AFC2 Helper", "AppSync Sample", "Activator Sample", "AirPlay Patch", "Adv-cmds",
            "Battery Monitor", "Brightness Slider", "CallBlock Lite", "ColorKeyboard", "CrashReporter",
            "Curl Tools", "Darwin CC Tools", "Dock Enhancer", "FileManager", "FolderIcons",
            "GZip Utils", "iCleaner Sample", "IconRenamer", "LockInfo Lite", "OpenSSH",
            "PreferenceLoader", "RocketBootstrap", "SSL Patch", "WinterBoard Sample",
        ];

        var seq = 0;
            foreach (var (name, url, suite, comp, priority, count) in repos)
            {
                var actual = Math.Min(count, totalPackages - seq);
                prN.Value = name;
                prU.Value = url;
                prS.Value = suite;
                prC.Value = comp;
                prP.Value = priority;
                prAt.Value = now;
                prCnt.Value = actual;
                insRepo.ExecuteNonQuery();

                for (var i = 0; i < actual; i++)
                {
                    var sec = sections[(seq + i) % sections.Length];
                    var minIos = minIosVals[(seq + i) % minIosVals.Length];
                    var pkgId = (seq == 0 && i == 0) ? "mobilesubstrate"
                        : (seq == 0 && i == 1) ? "openssh"
                        : $"com.example.{name.ToLowerInvariant().Replace(' ', '-').Replace("&", "and")}.pkg{i:D4}";
                    var dispName = (seq == 0 && i == 0) ? "Cydia Substrate"
                        : (seq == 0 && i == 1) ? "OpenSSH"
                        : $"{cyNames[(seq + i) % cyNames.Length]} {(i / cyNames.Length) + 1}";
                    var ver = $"{((i % 3) + 1)}.{i % 10}.{i % 5}";
                    var sz = 18_000L + (long)((i * 31) % 950) * 1_000L;

                    pPid.Value = pkgId;
                    pName.Value = dispName;
                    pVer.Value = ver;
                    pSec.Value = sec;
                    pMnt.Value = "Example Maintainer";
                    pAuth.Value = "Example Author";
                    pDesc.Value = $"Sample {sec.ToLowerInvariant()} package entry for screenshot preview.";
                    pDep.Value = string.IsNullOrEmpty(minIos) ? "mobilesubstrate" : $"mobilesubstrate, firmware (>= {minIos})";
                    pFn.Value = $"debs/{pkgId}_{ver}_iphoneos-arm.deb";
                    pSz.Value = sz;
                    pIsz.Value = Math.Max(4, sz / 320);
                    pRepo.Value = name;
                    pMin.Value = minIos;
                    insPkg.ExecuteNonQuery();
                }
                seq += actual;
            }
            tx.Commit();
            return 0;
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private const int DwmwaExtendedFrameBounds = 9;
    private const uint PwRenderFullContent = 2;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);

    private static void SaveWindowPng(Window window, string outputPath)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"Window {window.GetType().Name} has no HWND.");

        if (!GetWindowRect(hwnd, out var winRect))
            throw new InvalidOperationException("GetWindowRect failed.");

        var hasExt = DwmGetWindowAttribute(
            hwnd,
            DwmwaExtendedFrameBounds,
            out var extRect,
            Marshal.SizeOf<NativeRect>()) == 0 && extRect.Width > 0 && extRect.Height > 0;
        var cropRect = hasExt ? extRect : winRect;

        // First try PrintWindow(PW_RENDERFULLCONTENT) for native DWM titlebar + ClearType client area.
        using var fullBmp = new System.Drawing.Bitmap(Math.Max(1, winRect.Width), Math.Max(1, winRect.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        bool printed;
        using (var g = System.Drawing.Graphics.FromImage(fullBmp))
        {
            var hdc = g.GetHdc();
            try
            {
                printed = PrintWindow(hwnd, hdc, PwRenderFullContent);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        if (printed && !IsMostlyEmptyOrBlack(fullBmp, winRect, cropRect))
        {
            var offsetX = Math.Max(0, cropRect.Left - winRect.Left);
            var offsetY = Math.Max(0, cropRect.Top - winRect.Top);
            var cropW = Math.Clamp(cropRect.Width, 1, fullBmp.Width - offsetX);
            var cropH = Math.Clamp(cropRect.Height, 1, fullBmp.Height - offsetY);
            using var cropped = fullBmp.Clone(
                new System.Drawing.Rectangle(offsetX, offsetY, cropW, cropH),
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            cropped.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
            return;
        }

        // Fallback: direct screen capture over the DWM extended frame bounds.
        using var screenBmp = new System.Drawing.Bitmap(Math.Max(1, cropRect.Width), Math.Max(1, cropRect.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var sg = System.Drawing.Graphics.FromImage(screenBmp))
        {
            sg.CopyFromScreen(cropRect.Left, cropRect.Top, 0, 0, screenBmp.Size, System.Drawing.CopyPixelOperation.SourceCopy);
        }
        screenBmp.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static bool IsMostlyEmptyOrBlack(System.Drawing.Bitmap bmp, NativeRect winRect, NativeRect cropRect)
    {
        var ox = Math.Max(0, cropRect.Left - winRect.Left);
        var oy = Math.Max(0, cropRect.Top - winRect.Top);
        var w = Math.Clamp(cropRect.Width, 1, bmp.Width - ox);
        var h = Math.Clamp(cropRect.Height, 1, bmp.Height - oy);
        var nonBlack = 0;
        var total = 0;
        for (var sy = 0; sy < 12; sy++)
        {
            var y = oy + (h - 1) * sy / 11;
            for (var sx = 0; sx < 12; sx++)
            {
                var x = ox + (w - 1) * sx / 11;
                var px = bmp.GetPixel(x, y);
                total++;
                if (px.A > 0 && (px.R > 8 || px.G > 8 || px.B > 8))
                    nonBlack++;
            }
        }
        return nonBlack < total / 4;
    }

    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { dispatcher.InvokeShutdown(); } catch { }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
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

    private static void CloseWindowAndPump(Window window)
    {
        var isClosed = false;
        var frame = new DispatcherFrame();
        window.Closed += (_, _) =>
        {
            isClosed = true;
            frame.Continue = false;
        };
        window.Close();
        if (isClosed) return;
        var timeout = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            frame.Continue = false;
        };
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
    }

    private static void PumpUntilCompleted(Task task, int timeoutMs = 15_000)
    {
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(timeoutMs),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        _ = task.ContinueWith(
            _ => dispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        timer.Start();
        if (!task.IsCompleted)
            Dispatcher.PushFrame(frame);
        timer.Stop();
        if (!task.IsCompleted)
            throw new TimeoutException($"PumpUntilCompleted timed out after {timeoutMs}ms waiting for task completion.");
        task.GetAwaiter().GetResult();
    }
}

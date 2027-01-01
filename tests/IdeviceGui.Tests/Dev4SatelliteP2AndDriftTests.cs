using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Infrastructure;
using IdeviceIndex;
using IdeviceShared;
using IdeviceWeb;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Security;
using IdeviceWeb.ViewModels;
using IdeviceWeb.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using SHSHCheckerWin.Core;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Dev-4 回归：IdeviceWeb 4 个 P2（降级/主机 IP/持久化/早期日志）与全仓跨组件实现漂移收口。
/// </summary>
[Trait("Category", "Unit")]
public sealed class Dev4SatelliteP2AndDriftTests
{
    // ── A-01: LibraryReadStore 异常上抛与路由 503 降级 ─────────────────────

    [Fact]
    public void LibraryReadStore_CorruptDb_ThrowsSqliteException_AndRouteFallbackReturns503()
    {
        using var ws = new TestWorkspace("dev4-lib-corrupt");
        var dbPath = ws.Full("library.db");
        File.WriteAllText(dbPath, "this is definitely not a sqlite database");
        var iconsDir = ws.Full("icons");
        Directory.CreateDirectory(iconsDir);

        try
        {
            var store = new LibraryReadStore(dbPath, iconsDir);
            Assert.True(store.IsAvailable);

            Assert.Throws<SqliteException>(() => store.QueryPage("demo", "name", desc: false, page: 1, pageSize: 20));
            Assert.Throws<SqliteException>(() => store.GetDetail(1));
            Assert.Throws<SqliteException>(() => store.TryGetDownloadFile(1, out _, out _));
            Assert.Throws<SqliteException>(() => store.TryGetIconPath(1, out _));

            var ctx = new DefaultHttpContext();
            var logs = new List<string>();
            var result = LibraryRoutes.ExecuteWithFallback(
                ctx,
                "/library 坏库",
                logs.Add,
                () =>
                {
                    _ = store.QueryPage("demo", "name", desc: false, page: 1, pageSize: 20);
                    return Results.Ok();
                });

            var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, status.StatusCode);
            Assert.Equal("30", ctx.Response.Headers["Retry-After"].ToString());
            Assert.Single(logs);
            Assert.Contains("/library 坏库", logs[0], StringComparison.Ordinal);
            Assert.Contains("SqliteException", logs[0], StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void LibraryReadStore_OverlongStoredFilePath_DegradesDownloadLookupOnly()
    {
        using var ws = new TestWorkspace("dev4-lib-longpath");
        var root = ws.Full("library");
        Directory.CreateDirectory(root);
        var ipaPath = ws.AddFile("library/demo.ipa", 8);
        var iconsDir = ws.Full("icons");
        Directory.CreateDirectory(iconsDir);
        var dbPath = ws.Full("library.db");

        var overlongPath = @"C:\" + new string('a', 40_000) + ".ipa";
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE ScanRoots (Id INTEGER PRIMARY KEY, Path TEXT NOT NULL, Enabled INTEGER NOT NULL DEFAULT 1);
                    INSERT INTO ScanRoots (Id, Path, Enabled) VALUES (1, @root, 1);
                    CREATE TABLE Packages (
                        Id INTEGER PRIMARY KEY, FilePath TEXT NOT NULL, FileName TEXT NOT NULL,
                        FileSize INTEGER, FileMtimeUtc TEXT, DisplayName TEXT, BundleId TEXT,
                        Version TEXT, Build TEXT, MinOs TEXT, Sdk TEXT, DeviceFamily TEXT,
                        Arch TEXT, OriginKind TEXT, IconKey TEXT, ParseState TEXT NOT NULL, ExistsFlag INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, BundleId, Version, MinOs, ParseState, ExistsFlag)
                    VALUES (1, @ipa, 'demo.ipa', 8, 'Demo', 'com.test.demo', '1.0', '5.0', 'Parsed', 1);
                    INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, BundleId, Version, MinOs, ParseState, ExistsFlag)
                    VALUES (2, @longPath, 'long.ipa', 8, 'Long', 'com.test.long', '1.0', '5.0', 'Parsed', 1);
                    """;
                cmd.Parameters.AddWithValue("@root", root);
                cmd.Parameters.AddWithValue("@ipa", ipaPath);
                cmd.Parameters.AddWithValue("@longPath", overlongPath);
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var store = new LibraryReadStore(dbPath, iconsDir);
            var page = store.QueryPage(null, null, desc: false, page: 1, pageSize: 20);
            Assert.Equal(2, page.TotalCount);
            Assert.Equal(2, page.Items.Count);

            Assert.NotNull(store.GetDetail(2));

            Assert.True(store.TryGetDownloadFile(1, out var validPath, out var validName));
            Assert.Equal(Path.GetFullPath(ipaPath), validPath);
            Assert.Equal("demo.ipa", validName);

            Assert.False(store.TryGetDownloadFile(2, out var longPath, out var longName));
            Assert.Equal(string.Empty, longPath);
            Assert.Equal(string.Empty, longName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void RouteFallbacks_LogAndReturn503WithFriendlyBodyAndRetryAfter()
    {
        var libraryCtx = new DefaultHttpContext();
        var libraryLogs = new List<string>();
        var libraryResult = LibraryRoutes.ExecuteWithFallback(
            libraryCtx,
            "/library 测试",
            libraryLogs.Add,
            () => throw new InvalidOperationException("boom"));
        Assert.Equal("30", libraryCtx.Response.Headers["Retry-After"].ToString());
        var libraryStatus = Assert.IsAssignableFrom<IStatusCodeHttpResult>(libraryResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, libraryStatus.StatusCode);
        Assert.Single(libraryLogs);
        Assert.Contains("/library 测试", libraryLogs[0], StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", libraryLogs[0], StringComparison.Ordinal);
        Assert.Contains("boom", libraryLogs[0], StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(global::IdeviceWeb.Resources.Strings.Web_ServiceUnavailable));

        // 客户端取消不得被降级吞掉（应与 RepoRoutes 对齐，直接向调用方抛出）
        Assert.Throws<OperationCanceledException>(() => LibraryRoutes.ExecuteWithFallback(
            libraryCtx,
            "/library 取消",
            libraryLogs.Add,
            () => throw new OperationCanceledException("client aborted")));
        Assert.Single(libraryLogs);

        var repoCtx = new DefaultHttpContext();
        var repoLogs = new List<string>();
        var repoResult = RepoRoutes.ExecuteWithFallback(
            repoCtx,
            "Release 索引",
            repoLogs.Add,
            () => throw new IOException("disk unavailable"));
        Assert.Equal("30", repoCtx.Response.Headers["Retry-After"].ToString());
        var repoStatus = Assert.IsAssignableFrom<IStatusCodeHttpResult>(repoResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, repoStatus.StatusCode);
        Assert.Single(repoLogs);
        Assert.Contains("Release 索引", repoLogs[0], StringComparison.Ordinal);
        Assert.Contains("disk unavailable", repoLogs[0], StringComparison.Ordinal);

        Assert.Throws<OperationCanceledException>(() => RepoRoutes.ExecuteWithFallback(
            repoCtx,
            "Release 取消",
            repoLogs.Add,
            () => throw new OperationCanceledException("client aborted")));
        Assert.Single(repoLogs);

        var startedLibCtx = new DefaultHttpContext();
        startedLibCtx.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        var startedLibLogs = new List<string>();
        var startedLibResult = LibraryRoutes.ExecuteWithFallback(
            startedLibCtx,
            "/library 已开始响应",
            startedLibLogs.Add,
            () => throw new IOException("mid-stream failure"));
        Assert.Same(Results.Empty, startedLibResult);
        Assert.False(startedLibCtx.Response.Headers.ContainsKey("Retry-After"));
        Assert.Single(startedLibLogs);
        Assert.Contains("/library 已开始响应", startedLibLogs[0], StringComparison.Ordinal);

        var startedRepoCtx = new DefaultHttpContext();
        startedRepoCtx.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        var startedRepoLogs = new List<string>();
        var startedRepoResult = RepoRoutes.ExecuteWithFallback(
            startedRepoCtx,
            "Release 已开始响应",
            startedRepoLogs.Add,
            () => throw new IOException("mid-stream failure"));
        Assert.Same(Results.Empty, startedRepoResult);
        Assert.False(startedRepoCtx.Response.Headers.ContainsKey("Retry-After"));
        Assert.Single(startedRepoLogs);
        Assert.Contains("Release 已开始响应", startedRepoLogs[0], StringComparison.Ordinal);
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    // ── A-02: RepoReadStore 异常上抛与路由 503 降级 ────────────────────────

    [Fact]
    public void RepoReadStore_CorruptDb_ThrowsSqliteException_AndRouteFallbackReturns503()
    {
        using var ws = new TestWorkspace("dev4-repo-corrupt");
        var dbPath = ws.Full("archive.db");
        File.WriteAllText(dbPath, "not a sqlite archive");
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(Path.Combine(poolDir, "objects"));
        var logs = new List<string>();

        try
        {
            var store = new RepoReadStore(dbPath, poolDir, logs.Add);
            Assert.True(store.IsAvailable);

            Assert.Throws<SqliteException>(() => store.QueryPage("demo", 1, 30));
            Assert.Throws<SqliteException>(() => store.TryGetDebFile(1, out _, out _));
            Assert.Throws<SqliteException>(() => store.BuildAptSnapshot());
            Assert.Empty(logs);

            var ctx = new DefaultHttpContext();
            var routeLogs = new List<string>();
            var result = RepoRoutes.ExecuteWithFallback(
                ctx,
                "Packages 索引",
                routeLogs.Add,
                () =>
                {
                    _ = store.BuildAptSnapshot();
                    return Results.Ok();
                });

            var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, status.StatusCode);
            Assert.Equal("30", ctx.Response.Headers["Retry-After"].ToString());
            Assert.Single(routeLogs);
            Assert.Contains("Packages 索引", routeLogs[0], StringComparison.Ordinal);
            Assert.Contains("SqliteException", routeLogs[0], StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ── A-03: WebStatusViewModel 主机 IP / 自动切换不持久化 ────────────────

    [Fact]
    public async Task WebStatusViewModel_StartupRefreshInterfaces_DoesNotPersistPreferredInterface()
    {
        using var ws = new TestWorkspace("dev4-web-refresh");
        using var certManager = new CertManager(ws.Full("certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        var settingsPath = ws.Full("settings.json");

        var vm = new WebStatusViewModel(
            new WebSettings(HttpPort: 18090, HttpsPort: 18443, PreferredInterfaceIp: "10.0.0.1"),
            settingsPath,
            host,
            security);
        try
        {
            await vm.FlushPendingSettingsAsync();
            Assert.NotNull(vm.SelectedInterface);
            Assert.False(File.Exists(settingsPath), "自动刷新网卡不应写入 settings.json");
        }
        finally
        {
            await vm.FlushPendingLogsAsync();
        }
    }

    [Fact]
    public async Task WebStatusViewModel_RefreshInterfaces_ComboBoxResetWritesNull_DoesNotPersistPreferredInterface()
    {
        using var ws = new TestWorkspace("dev4-web-refresh-reset");
        using var certManager = new CertManager(ws.Full("certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        var settingsPath = ws.Full("settings.json");

        var vm = new WebStatusViewModel(
            new WebSettings(HttpPort: 18090, HttpsPort: 18443, PreferredInterfaceIp: "10.0.0.1"),
            settingsPath,
            host,
            security);
        try
        {
            // 模拟 WPF ComboBox TwoWay 绑定：订阅 CollectionChanged，在 Reset 时同步回写 SelectedInterface = null
            var resetObserved = false;
            vm.Interfaces.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Reset) return;
                resetObserved = true;
                vm.SelectedInterface = null;
            };

            vm.RefreshInterfaces();
            await vm.FlushPendingSettingsAsync();

            Assert.True(resetObserved, "Interfaces.Clear() 应触发 Reset 通知");
            Assert.NotNull(vm.SelectedInterface);
            Assert.False(File.Exists(settingsPath), "Reset 回写 null 不得清空 PreferredInterfaceIp 并落盘");
        }
        finally
        {
            await vm.FlushPendingLogsAsync();
        }
    }

    [Fact]
    public async Task WebStatusViewModel_ExplicitInterfaceSelection_PersistsPreferredInterface()
    {
        using var ws = new TestWorkspace("dev4-web-explicit");
        using var certManager = new CertManager(ws.Full("certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        var settingsPath = ws.Full("settings.json");

        var vm = new WebStatusViewModel(new WebSettings(), settingsPath, host, security);
        try
        {
            vm.SelectedInterface = new LanInterfaceInfo("Test NIC", "192.168.77.88", IsPreferredVirtual: false);
            await vm.FlushPendingSettingsAsync();

            Assert.True(File.Exists(settingsPath));
            var saved = WebSettingsStore.Load(settingsPath);
            Assert.Equal("192.168.77.88", saved.PreferredInterfaceIp);
        }
        finally
        {
            await vm.FlushPendingLogsAsync();
        }
    }

    // ── A-04: 启动早期日志缓冲 ─────────────────────────────────────────────

    [Fact]
    public void EarlyLogBuffer_BuffersUntilReplay_AndReplaysOnlyOnce()
    {
        var buffer = new EarlyLogBuffer();
        buffer.Add("first");
        buffer.Add("  ");
        buffer.Add("second");

        var sink = new List<string>();
        buffer.ReplayTo(sink.Add);
        Assert.Equal(new[] { "first", "second" }, sink);

        buffer.ReplayTo(sink.Add);
        Assert.Equal(new[] { "first", "second" }, sink);

        buffer.Add("third");
        buffer.ReplayTo(sink.Add);
        Assert.Equal(new[] { "first", "second", "third" }, sink);
    }

    // ── D-01: 语言解析统一 CurrentUICulture / UiLanguageCore ───────────────

    [Fact]
    public void UiLanguage_Drift_UpdaterAndShshCheckerFollowCurrentUICulture()
    {
        var prevCurrent = CultureInfo.CurrentUICulture;
        var prevDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("en", IdeviceUpdater.Infrastructure.UiLanguage.ResolveCulture("system").Name);
            Assert.Equal("en", SHSHCheckerWin.Strings.ResolveCulture("system").Name);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            Assert.Equal("zh-CN", IdeviceUpdater.Infrastructure.UiLanguage.ResolveCulture("system").Name);
            Assert.Equal("zh-CN", SHSHCheckerWin.Strings.ResolveCulture("system").Name);

            Assert.Equal("en", SHSHCheckerWin.Strings.ResolveCulture("en-US").Name);
            Assert.Equal("zh-CN", SHSHCheckerWin.Strings.ResolveCulture("zh-Hans").Name);
            Assert.Equal("en", IdeviceUpdater.Infrastructure.UiLanguage.ResolveCulture("en").Name);
            Assert.Equal("zh-CN", IdeviceUpdater.Infrastructure.UiLanguage.ResolveCulture("zh-TW").Name);
        }
        finally
        {
            CultureInfo.CurrentUICulture = prevCurrent;
            CultureInfo.DefaultThreadCurrentUICulture = prevDefault;
        }
    }

    // ── D-02: CyDownloadRefresh FileLog 轮转 ───────────────────────────────

    [Fact]
    public void FileLog_RotatesAtMaxBytes_ToSingleBackup()
    {
        using var ws = new TestWorkspace("dev4-filelog");
        var logPath = ws.Full("logs/cydownload.log");
        const long maxBytes = 64 * 1024;
        var payload = new string('A', 1000);

        using (var log = new FileLog(logPath, maxBytes: maxBytes))
        {
            for (var i = 0; i < 120; i++)
                log.Write(LogLevel.Info, $"line-{i:D3} {payload}");
        }

        var backupPath = logPath + ".1";
        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(backupPath));

        var active = new FileInfo(logPath);
        var archived = new FileInfo(backupPath);
        Assert.True(active.Length <= maxBytes, $"active log length {active.Length} exceeded {maxBytes}");
        Assert.True(archived.Length <= maxBytes, $"backup log length {archived.Length} exceeded {maxBytes}");

        var activeText = File.ReadAllText(logPath);
        var archivedText = File.ReadAllText(backupPath);
        Assert.Contains("line-000", archivedText, StringComparison.Ordinal);
        Assert.Contains("line-119", activeText, StringComparison.Ordinal);
    }

    // ── D-06: 非法文件名字符净化收口到 SafeFileName ────────────────────────

    [Fact]
    public void SafeFileName_CollapsedSegmentSanitizers_KeepExistingExportAndDownloadBehavior()
    {
        // Debian 导出命名：非法字符/空白折叠为 '-'/空格，截断到上限，去尾点并回退。
        Assert.Equal("App-Pro-Lite-", SafeFileName.SanitizeDashCollapsedSegment("App:  Pro/Lite*", 48, "fb"));
        Assert.Equal("pkg", SafeFileName.SanitizeDashCollapsedSegment("   ", 48, "pkg"));
        Assert.Equal("abc", SafeFileName.SanitizeDashCollapsedSegment("abc...", 48, "fb"));
        Assert.Equal("AAAA", SafeFileName.SanitizeDashCollapsedSegment(new string('A', 10), 4, "fb"));
        Assert.Equal("1-2.0", SafeFileName.SanitizeDashCollapsedSegment("1:2.0", 40, "0"));

        // IPA 下载命名：非法字符逐个 '_'，空白折叠为单空格，去首尾空格/点。
        Assert.Equal("a_b c", SafeFileName.SanitizeUnderscoreCollapsedSegment("  a:b   c..  "));
        Assert.Equal(string.Empty, SafeFileName.SanitizeUnderscoreCollapsedSegment("   "));

        Assert.Equal(
            "02-App-Pro-Lite-_com.demo.app_1-2.0_apt.saurik.com.deb",
            CyDownloadRefresh.Core.Export.DebExportNaming.BuildFileName(
                "02", "App: Pro/Lite*", "com.demo.app", "1:2.0", "apt.saurik.com"));

        var safeIpa = DownloadPathPolicy.BuildSafeFileName("Bad:/\\*?\"<>|Name", "1.0", "com.demo.app");
        Assert.Equal("Bad_________Name 1.0 (com.demo.app).ipa", safeIpa);
    }

    // ── D-07: HasNonEmptyPlistData 单一实现 + 空 data 单测 ─────────────────

    [Fact]
    public void PlistDataProbe_RejectsEmptyAndSelfClosingData_AndBothClientsShareBehavior()
    {
        var emptyPair = "<plist><dict><key>APTicket</key><data></data></dict></plist>";
        var whitespaceOnly = "<plist><dict><key>APTicket</key><data> \r\n\t </data></dict></plist>";
        var selfClosing = "<plist><dict><key>APTicket</key><data/></dict></plist>";
        var noDataNode = "<plist><dict><key>APTicket</key><string>AAAA</string></dict></plist>";
        var trailingKeyNoData = "<plist><dict><key>Other</key><data>AAAA</data><key>APTicket</key></dict></plist>";
        var valid = "<plist><dict><key>APTicket</key><data>AAAA</data></dict></plist>";

        foreach (var bad in new[] { emptyPair, whitespaceOnly, selfClosing, noDataNode, trailingKeyNoData })
        {
            Assert.False(PlistDataProbe.HasNonEmptyData(bad, "APTicket"));
            Assert.False(CydiaClient.HasNonEmptyPlistData(bad, "APTicket"));
            Assert.False(I4Client.HasNonEmptyPlistData(bad, "APTicket"));
        }

        Assert.True(PlistDataProbe.HasNonEmptyData(valid, "APTicket"));
        Assert.True(CydiaClient.HasNonEmptyPlistData(valid, "APTicket"));
        Assert.True(I4Client.HasNonEmptyPlistData(valid, "APTicket"));

        Assert.False(CydiaClient.HasValidShshTicket("<key>APTicket</key><data/>"));
        Assert.True(CydiaClient.HasValidShshTicket("<key>iBEC</key><data>AA==</data>"));
    }

    // ── D-08: UpdaterClient 帧读写复用 PipeFrameIO ─────────────────────────

    [Fact]
    public async Task UpdaterClient_FrameIo_ReusesPipeFrameIO_AndPreservesStrictErrorSemantics()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = "hello-frame-io"u8.ToArray();

        using var stream = new MemoryStream();
        await IdeviceGui.Services.UpdaterClient.WriteFrameAsync(stream, payload, ct);
        var frame = stream.ToArray();
        Assert.Equal(payload.Length, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(0, 4)));

        stream.Position = 0;
        Assert.Equal(payload, await PipeFrameIO.ReadFrameAsync(stream, IdeviceGui.Services.UpdaterClient.MaxFrameBytes, ct));

        stream.Position = 0;
        Assert.Equal(payload, await IdeviceGui.Services.UpdaterClient.ReadFrameAsync(stream, ct));

        using var empty = new MemoryStream();
        Assert.Null(await IdeviceGui.Services.UpdaterClient.ReadFrameAsync(empty, ct));

        using var partialHeader = new MemoryStream([1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(
            () => IdeviceGui.Services.UpdaterClient.ReadFrameAsync(partialHeader, ct));

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, IdeviceGui.Services.UpdaterClient.MaxFrameBytes + 1);
        using var invalidLength = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => IdeviceGui.Services.UpdaterClient.ReadFrameAsync(invalidLength, ct));

        using var partialBodyStream = new MemoryStream();
        BinaryPrimitives.WriteInt32LittleEndian(header, 10);
        partialBodyStream.Write(header);
        partialBodyStream.Write([1, 2, 3]);
        partialBodyStream.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(
            () => IdeviceGui.Services.UpdaterClient.ReadFrameAsync(partialBodyStream, ct));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => IdeviceGui.Services.UpdaterClient.WriteFrameAsync(
                new MemoryStream(),
                new byte[IdeviceGui.Services.UpdaterClient.MaxFrameBytes + 1],
                ct));
    }

    // ── D-09: MinIosParser 统一 VersionComparers.TryParseDotVersion ────────

    [Fact]
    public void MinIosParser_Parse_HandlesShortAndThreeSegmentVersions()
    {
        Assert.Equal("7", MinIosParser.Parse("firmware (>= 7)"));
        Assert.Equal("7.0", MinIosParser.Parse("firmware (>= 7.0)"));
        Assert.Equal("9.3.5", MinIosParser.Parse("firmware (>= 7.0), cy+os.ios (>= 9.3.5), firmware (>= 8.1)"));
        Assert.Null(MinIosParser.Parse("mobilesubstrate (>= 0.9)"));
        Assert.Null(MinIosParser.Parse(null));

        Assert.True(MinIosParser.IsCompatible("7.0", "7"));
        Assert.True(MinIosParser.IsCompatible("9.3.5", "9.3.5"));
        Assert.False(MinIosParser.IsCompatible("9.3.5", "7.1"));
        Assert.True(MinIosParser.TryParseVersion("5", out var parsed));
        Assert.Equal(new Version(5, 0, 0, 0), parsed);
    }
}

[Trait("Category", "Integration")]
public sealed class WebStatusServerIntegrationTests
{
    [Fact]
    public async Task WebStatusViewModel_NavigationUrl_UsesActiveLanIpWhileRunning()
    {
        using var ws = new TestWorkspace("dev4-web-navid");
        var httpPort = TestBoundaryHelpers.GetFreeTcpPort();
        var httpsPort = TestBoundaryHelpers.GetFreeTcpPort(excludePort: httpPort);
        using var certManager = new CertManager(ws.Full("certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        var vm = new WebStatusViewModel(
            new WebSettings(
                HttpPort: httpPort,
                HttpsPort: httpsPort,
                EnableLibrary: false,
                EnableRepo: false,
                EnableOta: false,
                EnableRemote: false),
            ws.Full("settings.json"),
            host,
            security);
        try
        {
            var started = await vm.ToggleServerAsync();
            Assert.True(started, vm.FeedbackMessage);
            Assert.True(vm.IsRunning);

            var activeIp = host.ActiveLanIp;
            var activePort = host.ActiveHttpPort;
            Assert.Equal($"http://{activeIp}:{activePort}/", vm.NavigationUrl);

            // 运行中切换/刷新界面选中网卡不得改变导航地址主机部分，必须继续取实际监听 IP。
            vm.SelectedInterface = new LanInterfaceInfo("Fake NIC", "10.250.250.250", IsPreferredVirtual: false);
            Assert.Equal($"http://{activeIp}:{activePort}/", vm.NavigationUrl);
            Assert.DoesNotContain("10.250.250.250", vm.NavigationUrl, StringComparison.Ordinal);

            await vm.ToggleServerAsync();
            Assert.False(vm.IsRunning);
        }
        finally
        {
            await vm.FlushPendingSettingsAsync();
            await vm.FlushPendingLogsAsync();
            if (vm.IsRunning)
                await host.StopAsync();
        }
    }
}
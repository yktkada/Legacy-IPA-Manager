using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using CyDownloadRefresh.Core.Index;
using IdeviceIndex;
using IdeviceShared;
using IdeviceWeb.Configuration;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("IdeviceWebL10n")]
[Trait("Category", "Unit")]
public sealed class SatP3AuditCleanupTests
{
    // ── P3-14: IndexerSettings.UpdateCacheLocked keeps ObjectCache and ObjectCacheOrder in sync ──

    [Fact]
    public void P3_14_IndexerSettings_UpdateCacheLocked_CatchRemovesOrderEntryWithoutDuplicates()
    {
        using var ws = new TestWorkspace("sat-p3-14");
        var validPath = ws.Full("valid.json");
        File.WriteAllText(validPath, "{}");

        IndexerSettings.UpdateCacheForTests(validPath, new JsonObject { ["ok"] = true });
        var (cacheAfterInsert, orderAfterInsert) = IndexerSettings.GetCacheCountsForTests();
        Assert.Equal(cacheAfterInsert, orderAfterInsert);

        // 传入非法路径触发 FileInfo 异常，验证 catch 路径不会留下孤立或重复的队列节点
        var invalidPath = Path.Combine(ws.Root, "bad\0name.json");
        IndexerSettings.UpdateCacheForTests(invalidPath, new JsonObject());
        var (cacheAfterBad, orderAfterBad) = IndexerSettings.GetCacheCountsForTests();
        Assert.Equal(cacheAfterBad, orderAfterBad);

        // 再次更新已缓存项不会造成重复入队
        IndexerSettings.UpdateCacheForTests(validPath, new JsonObject { ["ok"] = false });
        var (cacheAfterUpdate, orderAfterUpdate) = IndexerSettings.GetCacheCountsForTests();
        Assert.Equal(cacheAfterInsert, cacheAfterUpdate);
        Assert.Equal(cacheAfterUpdate, orderAfterUpdate);
    }

    // ── P3-15: ScrollIconThrottleState stays in burst mode across continuous fast scrolling ──

    [Fact]
    public void P3_15_ScrollIconThrottleState_ContinuousFastScroll_DoesNotDropOutEvery150ms()
    {
        var state = new IdeviceShared.ScrollIconThrottleState
        {
            LoadIconsWhileDragging = true,
            HighPerformanceScrolling = true,
        };

        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1000));
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1020));
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.SwitchToBurst, state.OnScrollChanged(1040));
        Assert.True(state.IsFastBurst);

        // 持续每 20ms 滚动超过 600ms（4 个 150ms 窗口），期间不得回落到 EnsureNormal
        for (var t = 1060; t <= 1660; t += 20)
        {
            Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureBurst, state.OnScrollChanged(t));
            Assert.True(state.IsFastBurst);
            Assert.True(state.ShouldDefer);
        }

        // 停止滚动超过 150ms 后，下一次滚动才退出 burst 并回到 EnsureNormal
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1900));
        Assert.False(state.IsFastBurst);
    }

    // ── P3-17: PoolStore.SaveFilePinned + LibraryStore.DeleteUnreferencedPool closes GC window ──

    [Fact]
    public void P3_17_DeleteUnreferencedPool_SkipsPinnedObjectUntilLeaseDisposed()
    {
        using var ws = new TestWorkspace("sat-p3-17");
        var dbPath = ws.Full("archive.db");
        var poolDir = Directory.CreateDirectory(ws.Full("pool")).FullName;
        var bytes = "!<arch>\nTEST_DEB_PAYLOAD"u8.ToArray();
        var sha = PoolStore.Sha256OfBytes(bytes);
        var partPath = ws.Full("dl.part");
        File.WriteAllBytes(partPath, bytes);

        using var db = ArchiveDatabase.Open(dbPath);
        var store = new LibraryStore(db);

        var (rel, full, created) = PoolStore.SaveFilePinned(poolDir, sha, partPath, bytes.Length, out var pinLease, TestContext.Current.CancellationToken);
        Assert.True(created);
        Assert.True(File.Exists(full));

        // 模拟存在一条指向同一内容寻址对象的旧未引用记录
        store.UpsertPool([
            new LibraryPoolEntry("com.old.pkg", "1.0", "iphoneos-arm", "repo", rel, bytes.Length, sha, DateTimeOffset.UtcNow.ToString("O")),
        ]);

        try
        {
            // 批末 UpsertPool 尚未落库、pin 仍持有时，清理不得误删实体文件
            var duringPin = store.DeleteUnreferencedPool(poolDir);
            Assert.Equal(1, duringPin.DeletedRows);
            Assert.Equal(0, duringPin.DeletedFiles);
            Assert.True(File.Exists(full));
        }
        finally
        {
            pinLease.Dispose();
        }

        // 释放 pin 后，再次插入未引用记录并清理，文件应被正常回收（证明租约无泄漏）
        store.UpsertPool([
            new LibraryPoolEntry("com.old.pkg", "1.1", "iphoneos-arm", "repo", rel, bytes.Length, sha, DateTimeOffset.UtcNow.ToString("O")),
        ]);
        var afterRelease = store.DeleteUnreferencedPool(poolDir);
        Assert.Equal(1, afterRelease.DeletedRows);
        Assert.Equal(1, afterRelease.DeletedFiles);
        Assert.False(File.Exists(full));
    }

    [Fact]
    public async Task P3_17_PoolStore_ConcurrentMultiStripePinAndDispose_IsThreadSafeAndReclaimsAll()
    {
        using var ws = new TestWorkspace("sat-p3-17-mt");
        var dbPath = ws.Full("archive.db");
        var poolDir = Directory.CreateDirectory(ws.Full("pool")).FullName;
        const int objectCount = 128;
        var paths = new (string Rel, string Full, string Sha, int Len)[objectCount];
        var objDir = Directory.CreateDirectory(Path.Combine(poolDir, PoolStore.ObjectsFolder)).FullName;

        for (var i = 0; i < objectCount; i++)
        {
            var data = System.Text.Encoding.ASCII.GetBytes($"!<arch>\nMT_OBJ_{i:D4}");
            var sha = PoolStore.Sha256OfBytes(data);
            var rel = PoolStore.RelativePathFor(sha);
            var full = Path.Combine(objDir, $"{sha}.deb");
            await File.WriteAllBytesAsync(full, data, TestContext.Current.CancellationToken);
            paths[i] = (rel, full, sha, data.Length);
        }

        // 跨多线程、多分片并发 PinObject + IsObjectPinnedLocked + 双重 Dispose 压测
        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            for (var round = 0; round < 50; round++)
            {
                var idx = (round * 7 + w * 13) % objectCount;
                var full = paths[idx].Full;
                var lease = PoolStore.PinObject(full);
                try
                {
                    var objLock = PoolStore.GetObjectLock(full);
                    lock (objLock)
                    {
                        Assert.True(PoolStore.IsObjectPinnedLocked(full));
                    }
                }
                finally
                {
                    lease.Dispose();
                    // 重复释放必须幂等，不得破坏同路径其他并发租约或计数
                    lease.Dispose();
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        await Task.WhenAll(workers);

        // 全部并发租约释放后，所有对象均应不再处于 pinned 状态且可被正常清理回收
        using var db = ArchiveDatabase.Open(dbPath);
        var store = new LibraryStore(db);
        store.UpsertPool(paths.Select((p, i) =>
            new LibraryPoolEntry($"com.mt.pkg{i}", "1.0", "iphoneos-arm", "repo", p.Rel, p.Len, p.Sha, DateTimeOffset.UtcNow.ToString("O"))).ToList());

        var cleaned = store.DeleteUnreferencedPool(poolDir);
        Assert.Equal(objectCount, cleaned.DeletedRows);
        Assert.Equal(objectCount, cleaned.DeletedFiles);
        Assert.Equal(0, cleaned.FailedFiles);
        Assert.All(paths, p => Assert.False(File.Exists(p.Full)));
    }

    // ── P3-21: LanSecurityService & KestrelServerHost login CSRF hardening + friendly retry ──

    [Fact]
    public void P3_21_LanSecurityService_Validates32HexBindingId_AndProtectsOtherClientTokensFromFlood()
    {
        var sec = new LanSecurityService();
        var validUpper = sec.CreateLoginCsrfBindingId();
        var validLower = validUpper.ToLowerInvariant();

        Assert.True(LanSecurityService.IsValidLoginCsrfBindingId(validUpper));
        Assert.True(LanSecurityService.IsValidLoginCsrfBindingId(validLower));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId(null));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId(""));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId("short"));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId(new string('A', 31)));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId(new string('A', 33)));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId(new string('G', 32)));
        Assert.False(LanSecurityService.IsValidLoginCsrfBindingId($" {validUpper}"));

        Assert.Throws<ArgumentException>(() => sec.CreateLoginCsrfToken("not-32-hex"));

        var now = DateTimeOffset.UtcNow;
        var victimBinding = sec.CreateLoginCsrfBindingId();
        var victimToken = sec.CreateLoginCsrfToken(victimBinding, now, clientIp: "192.168.1.10");

        // 另一未认证客户端从不同 IP 狂刷大量 GET 申请 Token，不应驱逐受害者的活跃 Token
        for (var i = 0; i < LanSecurityService.MaxLoginCsrfEntries + 200; i++)
        {
            var attackerBinding = sec.CreateLoginCsrfBindingId();
            _ = sec.CreateLoginCsrfToken(attackerBinding, now.AddMilliseconds(i), clientIp: "192.168.1.99");
        }

        Assert.True(sec.ValidateLoginCsrfToken(victimToken, victimBinding, now.AddSeconds(10), consume: false));
        Assert.False(sec.ValidateLoginCsrfToken(victimToken, "BAD_BINDING", now.AddSeconds(10), consume: false));

        // IssueLoginCsrfToken 遇到畸形 Cookie 时必须重新签发 32 位 Hex Cookie
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = $"{LanSecurityService.LoginCsrfCookieName}=invalid-cookie-value";
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.10");
        _ = KestrelServerHost.IssueLoginCsrfToken(ctx, sec);
        var setCookie = ctx.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{LanSecurityService.LoginCsrfCookieName}=", setCookie, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid-cookie-value", setCookie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P3_21_LoginWrongPin_DoesNotConsumeCsrfToken_AllowsRetryAndBlocksReplayAfterSuccess()
    {
        using var _culture = global::IdeviceWeb.Resources.Strings.UseCultureScope(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"));
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("sat-p3-21-http");
        var certsDir = Directory.CreateDirectory(ws.Full("certs")).FullName;
        using var certMgr = new CertManager(certsDir);
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certMgr, security, _ => { });

        var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
            host,
            (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: false, EnableOta: false, EnableRemote: false),
            "127.0.0.1",
            ct);
        Assert.True(start.Ok, start.ErrorMessage);

        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}"),
            };

            var bindingId = security.CreateLoginCsrfBindingId();
            var csrf = security.CreateLoginCsrfToken(bindingId, clientIp: "127.0.0.1");

            // 1. 输错 PIN：返回 401 且附带可重试表单，Token 未被消耗
            using var badPinReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin == "000000" ? "111111" : "000000",
                    ["csrf"] = csrf,
                    ["returnUrl"] = "/",
                }),
            };
            var expectedInvalidPin = global::IdeviceWeb.Resources.Strings.Web_Login_InvalidPin;
            badPinReq.Headers.TryAddWithoutValidation("Cookie", $"{LanSecurityService.LoginCsrfCookieName}={bindingId}");
            var badPinResp = await client.SendAsync(badPinReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, badPinResp.StatusCode);
            var badPinBody = await badPinResp.Content.ReadAsStringAsync(ct);
            Assert.Contains(expectedInvalidPin, System.Net.WebUtility.HtmlDecode(badPinBody), StringComparison.Ordinal);
            Assert.Contains($"value=\"{csrf}\"", badPinBody, StringComparison.Ordinal);

            // 2. 用同一 Token 重试正确 PIN：成功 302 登录（不误报 403）
            using var okReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = csrf,
                    ["returnUrl"] = "/",
                }),
            };
            okReq.Headers.TryAddWithoutValidation("Cookie", $"{LanSecurityService.LoginCsrfCookieName}={bindingId}");
            var okResp = await client.SendAsync(okReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, okResp.StatusCode);

            // 3. 登录成功后重放同一 Token：必须被 403 拒绝
            using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = csrf,
                    ["returnUrl"] = "/",
                }),
            };
            replayReq.Headers.TryAddWithoutValidation("Cookie", $"{LanSecurityService.LoginCsrfCookieName}={bindingId}");
            var replayResp = await client.SendAsync(replayReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, replayResp.StatusCode);
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    // ── P3-23: FirewallHelper.ObserveTaskQuietlyAsync observes faulted/cancelled background tasks ──

    [Fact]
    public async Task P3_23_FirewallHelper_ObserveTaskQuietlyAsync_HandlesFaultedAndTimedOutTasks()
    {
        var faulted = Task.FromException(new IOException("pipe broken"));
        await FirewallHelper.ObserveTaskQuietlyAsync(faulted, TimeSpan.FromMilliseconds(200));
        Assert.True(faulted.IsFaulted);

        var tcs = new TaskCompletionSource();
        await FirewallHelper.ObserveTaskQuietlyAsync(tcs.Task, TimeSpan.FromMilliseconds(50));
        // 后续在后台故障也不应产生未观察异常
        tcs.SetException(new InvalidOperationException("late failure"));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(tcs.Task.IsFaulted);
    }

    // ── P3-24 & Anti-drift: LocalPathOverride rejects relative/UNC/device paths consistently ──

    [Fact]
    public void P3_24_LocalPathOverride_RejectsRelativeAndDevicePaths_AndNormalizesAbsoluteLocalPath()
    {
        using var ws = new TestWorkspace("sat-p3-24");
        var absFile = Path.Combine(ws.Root, "sub", "..", "library.db");

        Assert.True(AppPaths.TryValidateDbPathOverride($" \"{absFile}\" ", out var normalized, out var reason));
        Assert.Null(reason);
        Assert.Equal(Path.GetFullPath(absFile), normalized);

        Assert.False(AppPaths.TryValidateDbPathOverride(@"relative\library.db", out _, out var relErr));
        Assert.Contains("Relative", relErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(AppPaths.TryValidateDbPathOverride(@"\\server\share\library.db", out _, out _));
        Assert.False(AppPaths.TryValidateDbPathOverride(@"\\?\GLOBALROOT\Device\LanmanRedirector\x", out _, out _));
        Assert.False(AppPaths.TryValidateDbPathOverride(@"\\.\pipe\something", out _, out _));
        Assert.False(AppPaths.TryValidateDbPathOverride(@"file://server/share/library.db", out _, out _));
        Assert.False(LocalPathOverride.TryNormalizeLocalAbsolutePath("   ", out _, out _));
    }

    [Fact]
    public void P3_24_AllSatellites_RejectRelativeAndDeviceNamespaceEnvOverrides()
    {
        var prevIdxAllow = IndexerSettings.AllowDataDirectoryOverride;
        var prevIdxEnv = Environment.GetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar);
        var prevCyAllow = CyDownloadRefresh.Infrastructure.AppPaths.AllowDataDirectoryOverride;
        var prevCyEnv = Environment.GetEnvironmentVariable(CyDownloadRefresh.Infrastructure.AppPaths.DataDirectoryEnvVar);
        var prevUpdAllow = IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride;
        var prevUpdEnv = Environment.GetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar);

        try
        {
            IndexerSettings.AllowDataDirectoryOverride = true;
            CyDownloadRefresh.Infrastructure.AppPaths.AllowDataDirectoryOverride = true;
            IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride = true;

            foreach (var bad in new[] { @"rel\dir", @"\\server\share", @"\\.\pipe\x", @"file://server/share/x" })
            {
                Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, bad);
                Environment.SetEnvironmentVariable(CyDownloadRefresh.Infrastructure.AppPaths.DataDirectoryEnvVar, bad);
                Environment.SetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar, bad);

                Assert.Null(IndexerSettings.ActiveDataDirectoryOverride);
                Assert.Null(CyDownloadRefresh.Infrastructure.AppPaths.ActiveDataDirectoryOverride);
                Assert.Null(IdeviceUpdater.UpdaterSettings.ActiveDataDirectoryOverride);
            }
        }
        finally
        {
            IndexerSettings.AllowDataDirectoryOverride = prevIdxAllow;
            Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, prevIdxEnv);
            CyDownloadRefresh.Infrastructure.AppPaths.AllowDataDirectoryOverride = prevCyAllow;
            Environment.SetEnvironmentVariable(CyDownloadRefresh.Infrastructure.AppPaths.DataDirectoryEnvVar, prevCyEnv);
            IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride = prevUpdAllow;
            Environment.SetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar, prevUpdEnv);
        }
    }
}

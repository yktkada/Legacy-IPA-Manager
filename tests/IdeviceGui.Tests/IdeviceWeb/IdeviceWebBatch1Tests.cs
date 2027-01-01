using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using IdeviceWeb.Configuration;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Xunit;

namespace IdeviceGui.Tests.IdeviceWeb;

[Collection("IdeviceWebL10n")]
public sealed class IdeviceWebBatch1Tests
{
    [Fact]
    public void PortConflictResolver_ResolvesBusyPorts_AndPreventsHttpHttpsCollision()
    {
        var busy = new HashSet<int> { 8090, 8091, 8443 };
        var result = PortConflictResolver.ResolvePorts(
            desiredHttpPort: 8090,
            needHttps: true,
            desiredHttpsPort: 8443,
            isPortFreeOverride: p => !busy.Contains(p));

        Assert.True(result.Ok);
        Assert.Equal(8092, result.HttpPort);
        Assert.Equal(8444, result.HttpsPort);
        Assert.True(result.HttpPortChanged);
        Assert.True(result.HttpsPortChanged);
        Assert.NotEqual(result.HttpPort, result.HttpsPort);
    }

    [Fact]
    public void PortConflictResolver_RejectsInvalidOrCollidingDesiredPorts()
    {
        var invalid = PortConflictResolver.ResolvePorts(80, false, 8443, isPortFreeOverride: _ => true);
        Assert.False(invalid.Ok);

        var same = PortConflictResolver.ResolvePorts(8090, true, 8090, isPortFreeOverride: _ => true);
        Assert.False(same.Ok);

        var exhausted = PortConflictResolver.ResolvePorts(8090, false, 8443, isPortFreeOverride: _ => false);
        Assert.False(exhausted.Ok);
    }

    [Fact]
    public void LanNetworkDetector_AllowsPrivateAndLoopback_BlocksPublicIps()
    {
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Loopback));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.IPv6Loopback));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("192.168.1.42")));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("10.0.0.5")));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("172.16.10.2")));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("169.254.12.3")));
        Assert.True(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("::ffff:192.168.1.8")));

        Assert.False(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("8.8.8.8")));
        Assert.False(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("1.1.1.1")));
        Assert.False(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("172.32.0.1")));
        Assert.False(LanNetworkDetector.IsAllowedClientIp(IPAddress.Parse("2001:4860:4860::8888")));
        Assert.False(LanNetworkDetector.IsAllowedClientIp(null));
    }

    [Fact]
    public void CertManager_IssuesCaAndDynamicSanLeafCert_AndBuildsMobileConfig()
    {
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"cert-{Guid.NewGuid():N}");
        try
        {
            using var certManager = new CertManager(tempDir);
            var ca1 = certManager.EnsureRootCa();
            var leaf1 = certManager.GetOrCreateServerCertificate(IPAddress.Parse("192.168.1.50"));
            var leaf2 = certManager.GetOrCreateServerCertificate(IPAddress.Parse("192.168.1.99"));
            var ca2 = certManager.EnsureRootCa();

            Assert.Equal(ca1.Thumbprint, ca2.Thumbprint);
            Assert.NotEqual(leaf1.Thumbprint, leaf2.Thumbprint);

            var san1 = leaf1.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains(san1.EnumerateIPAddresses(), ip => ip.Equals(IPAddress.Parse("192.168.1.50")));

            var san2 = leaf2.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains(san2.EnumerateIPAddresses(), ip => ip.Equals(IPAddress.Parse("192.168.1.99")));

            var mobileConfig = certManager.BuildMobileConfigXml("192.168.1.99");
            Assert.Contains("com.apple.security.root", mobileConfig);
            Assert.DoesNotContain("BEGIN PRIVATE KEY", mobileConfig, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LanSecurityService_EnforcesPinLockout_Csrf_OtaTicket_AndHostAllowlist()
    {
        var sec = new LanSecurityService();
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 4; i++)
        {
            var bad = sec.VerifyPin("000000" == sec.CurrentPin ? "999999" : "000000", "192.168.1.20", now);
            Assert.False(bad.Ok);
            Assert.False(bad.LockedOut);
        }

        var fifth = sec.VerifyPin("000000" == sec.CurrentPin ? "999999" : "000000", "192.168.1.20", now);
        Assert.False(fifth.Ok);
        Assert.True(fifth.LockedOut);
        Assert.True(fifth.RetryAfterSeconds >= 30);

        // Correct PIN from same locked IP is blocked until lockout expires.
        var blocked = sec.VerifyPin(sec.CurrentPin, "192.168.1.20", now.AddSeconds(5));
        Assert.False(blocked.Ok);
        Assert.True(blocked.LockedOut);

        // After lockout expires, valid PIN succeeds.
        var ok = sec.VerifyPin(sec.CurrentPin, "192.168.1.20", now.AddSeconds(40));
        Assert.True(ok.Ok);

        var session = sec.CreateSessionToken(now);
        Assert.True(sec.TryValidateSessionToken(session, out var sid, now));
        var csrf = sec.CreateCsrfToken(sid);
        Assert.True(sec.ValidateCsrfToken(sid, csrf));
        Assert.False(sec.ValidateCsrfToken(sid, "tampered"));

        var ticket = sec.CreateOtaTicket(42, "192.168.1.20", now);
        Assert.True(sec.TryValidateOtaTicket(ticket, 42, "192.168.1.20", now.AddMinutes(5)));
        Assert.False(sec.TryValidateOtaTicket(ticket, 99, "192.168.1.20", now.AddMinutes(5)));
        Assert.False(sec.TryValidateOtaTicket(ticket, 42, "192.168.1.21", now.AddMinutes(5)));
        Assert.False(sec.TryValidateOtaTicket(ticket, 42, "192.168.1.20", now.AddMinutes(11)));

        var allowed = new[] { "192.168.1.10" };
        Assert.True(LanSecurityService.IsAllowedHostHeader("192.168.1.10:8090", allowed));
        Assert.True(LanSecurityService.IsAllowedHostHeader("127.0.0.1:8090", allowed));
        Assert.False(LanSecurityService.IsAllowedHostHeader("evil.attacker.com:8090", allowed));

        var oldPin = sec.CurrentPin;
        var newPin = sec.RefreshPin();
        Assert.NotEqual(oldPin, newPin);
        Assert.False(sec.TryValidateSessionToken(session, out _, now));
        Assert.False(sec.TryValidateOtaTicket(ticket, 42, "192.168.1.20", now.AddMinutes(5)));
    }

    [Fact]
    public void BuildNavigationHtml_RespectsFeatureSwitchesAndImplementedFlags()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            var disabledHtml = KestrelServerHost.BuildNavigationHtml(
                "http://127.0.0.1:8090",
                new WebSettings(EnableLibrary: false, EnableRepo: true, EnableRemote: false, EnableOta: false),
                libraryImplemented: true,
                repoImplemented: false,
                remoteImplemented: true);
            Assert.Contains("(Disabled)", disabledHtml);
            Assert.Contains("(Coming Soon)", disabledHtml);
            Assert.DoesNotContain("/library\"", disabledHtml);
            Assert.DoesNotContain("/remote\"", disabledHtml);

            var enabledHtml = KestrelServerHost.BuildNavigationHtml(
                "http://127.0.0.1:8090",
                new WebSettings(EnableLibrary: true, EnableRepo: true, EnableRemote: true, EnableOta: false),
                libraryImplemented: true,
                repoImplemented: true,
                remoteImplemented: true);
            Assert.Contains("http://127.0.0.1:8090/library", enabledHtml);
            Assert.Contains("http://127.0.0.1:8090/repo", enabledHtml);
            Assert.Contains("http://127.0.0.1:8090/remote", enabledHtml);
            Assert.DoesNotContain("<script", enabledHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onclick=", enabledHtml, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public async Task KestrelServerHost_ServesNavigationLanding_ResolvesPortConflict_AndEnforcesSecurity()
    {
        var previousCulture = Strings.Culture;
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"host-{Guid.NewGuid():N}");
        using var certManager = new CertManager(tempDir);
        var security = new LanSecurityService();
        var logs = new List<string>();
        await using var host = new KestrelServerHost(certManager, security, msg => logs.Add(msg));

        // Occupy a free non-ephemeral port so KestrelServerHost must automatically resolve to the next free port.
        using var blocker = StartNonEphemeralBlocker(out var busyPort);

        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            var ct = TestContext.Current.CancellationToken;
            var settings = new WebSettings(HttpPort: busyPort, HttpsPort: busyPort + 20, EnableOta: false);
            var start = await host.StartAsync(settings, "127.0.0.1", ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}")
            };
            var origin = $"http://127.0.0.1:{start.HttpPort}";

            HttpRequestMessage BuildLoginPost(Dictionary<string, string> fields)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "/login")
                {
                    Content = new FormUrlEncodedContent(fields)
                };
                req.Headers.TryAddWithoutValidation("Origin", origin);
                return req;
            }

            string IssueBoundLoginCsrf()
            {
                var bindingId = security.CreateLoginCsrfBindingId();
                cookies.Add(client.BaseAddress, new Cookie(LanSecurityService.LoginCsrfCookieName, bindingId, "/"));
                return security.CreateLoginCsrfToken(bindingId);
            }

            var navResp = await client.GetAsync("/", ct);
            Assert.Equal(HttpStatusCode.OK, navResp.StatusCode);
            var navHtml = await navResp.Content.ReadAsStringAsync(ct);
            Assert.Contains(Strings.Web_Nav_LibraryTitle, navHtml);
            Assert.Contains(Strings.Web_Nav_RepoTitle, navHtml);
            Assert.Contains(Strings.Web_Nav_RemoteTitle, navHtml);
            Assert.Contains(Strings.Web_Nav_ComingSoon, navHtml);
            Assert.True(navHtml.Length < 4096);

            // OTA disabled -> ca.mobileconfig returns 404.
            var caResp = await client.GetAsync("/ca.mobileconfig", ct);
            Assert.Equal(HttpStatusCode.NotFound, caResp.StatusCode);

            // Host header DNS rebinding protection.
            using var rebindReq = new HttpRequestMessage(HttpMethod.Get, "/healthz");
            rebindReq.Headers.Host = "evil.example.com";
            var rebindResp = await client.SendAsync(rebindReq, ct);
            Assert.Equal(HttpStatusCode.BadRequest, rebindResp.StatusCode);

            // Login POST without csrf or with invalid csrf is rejected with 403 Forbidden.
            using var missingCsrfReq = BuildLoginPost(new Dictionary<string, string>
            {
                ["pin"] = security.CurrentPin
            });
            var missingCsrfResp = await client.SendAsync(missingCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, missingCsrfResp.StatusCode);

            using var invalidCsrfReq = BuildLoginPost(new Dictionary<string, string>
            {
                ["pin"] = security.CurrentPin,
                ["csrf"] = "forged-token"
            });
            var invalidCsrfResp = await client.SendAsync(invalidCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, invalidCsrfResp.StatusCode);

            // Login with valid PIN and bound CSRF sets HttpOnly session cookie.
            using var loginReq = BuildLoginPost(new Dictionary<string, string>
            {
                ["pin"] = security.CurrentPin,
                ["csrf"] = IssueBoundLoginCsrf()
            });
            var loginResp = await client.SendAsync(loginReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
            Assert.True(loginResp.Headers.TryGetValues("Set-Cookie", out var setCookies));
            Assert.Contains(setCookies, c => c.Contains(LanSecurityService.SessionCookieName, StringComparison.Ordinal) && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

            // Unsafe returnUrl values (control chars, protocol-relative, encoded //) redirect to /.
            foreach (var badReturn in new[] { "/\t/evil.com", "/\r\n/evil.com", "//evil.com", "/\\evil.com", "/%2F%2Fevil.com" })
            {
                using var badReq = BuildLoginPost(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = IssueBoundLoginCsrf(),
                    ["returnUrl"] = badReturn
                });
                var badResp = await client.SendAsync(badReq, ct);
                Assert.Equal(HttpStatusCode.Redirect, badResp.StatusCode);
                Assert.Equal("/", badResp.Headers.Location?.ToString());
            }

            // Safe local returnUrl is preserved.
            using var okReq = BuildLoginPost(new Dictionary<string, string>
            {
                ["pin"] = security.CurrentPin,
                ["csrf"] = IssueBoundLoginCsrf(),
                ["returnUrl"] = "/library"
            });
            var okResp = await client.SendAsync(okReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, okResp.StatusCode);
            Assert.Equal("/library", okResp.Headers.Location?.ToString());
        }
        finally
        {
            Strings.Culture = previousCulture;
            blocker.Stop();
            await host.StopAsync();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Strings_AllKeysHaveNonEmptyEnglishAndChineseValues()
    {
        var enSet = Strings.ResourceManager.GetResourceSet(CultureInfo.GetCultureInfo("en"), true, true);
        var zhSet = Strings.ResourceManager.GetResourceSet(CultureInfo.GetCultureInfo("zh-CN"), true, true);
        Assert.NotNull(enSet);
        Assert.NotNull(zhSet);

        var enKeys = enSet!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value?.ToString() ?? string.Empty);
        var zhKeys = zhSet!.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value?.ToString() ?? string.Empty);

        Assert.Equal(enKeys.Keys.OrderBy(k => k), zhKeys.Keys.OrderBy(k => k));
        Assert.All(enKeys, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Empty en value for {kv.Key}"));
        Assert.All(zhKeys, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Empty zh-CN value for {kv.Key}"));
    }

    [Fact]
    public void FirewallHelper_HasMatchingAllowRule_DetectsEnglishAndChineseRules()
    {
        var exePath = Path.GetFullPath(@"C:\Tools\IdeviceWeb.exe");
        var enOutput = """
            Rule Name:                            Legacy IPA Manager - LAN Web
            ----------------------------------------------------------------------
            Enabled:                              Yes
            Direction:                            In
            Profiles:                             Private,Public
            Program:                              C:\Tools\IdeviceWeb.exe
            Action:                               Allow
            """;
        Assert.True(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(enOutput, exePath, 18080, 18443));

        var zhOutput = """
            规则名称:                             Legacy IPA Manager - LAN Web
            ----------------------------------------------------------------------
            已启用:                               是
            方向:                                 入
            配置文件:                             专用
            本地端口:                             18080,18443
            操作:                                 允许
            """;
        Assert.True(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(zhOutput, exePath, 18080, 18443));
        Assert.False(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(zhOutput, exePath, 8090, 8443));

        // P3-3: Reject Public-only profile, UDP protocol, and RemoteIP=None.
        var publicOnly = """
            Rule Name:                            Legacy IPA Manager - LAN Web
            Enabled:                              Yes
            Direction:                            In
            Profiles:                             Public
            Protocol:                             TCP
            LocalPort:                            18080
            Action:                               Allow
            """;
        Assert.False(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(publicOnly, null, 18080, null));

        var udpOnly = """
            Rule Name:                            Legacy IPA Manager - LAN Web
            Enabled:                              Yes
            Direction:                            In
            Profiles:                             Private
            Protocol:                             UDP
            LocalPort:                            18080
            Action:                               Allow
            """;
        Assert.False(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(udpOnly, null, 18080, null));

        var remoteNone = """
            Rule Name:                            Legacy IPA Manager - LAN Web
            Enabled:                              Yes
            Direction:                            In
            Profiles:                             Private
            RemoteIP:                             None
            Program:                              C:\Tools\IdeviceWeb.exe
            Action:                               Allow
            """;
        Assert.False(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(remoteNone, exePath, 18080, null));

        // M8-3: Reject Program match when LocalPort does not cover the requested ports.
        var wrongPort = """
            Rule Name:                            Legacy IPA Manager - LAN Web
            Enabled:                              Yes
            Direction:                            In
            Profiles:                             Private
            Protocol:                             TCP
            LocalPort:                            21
            Program:                              C:\Tools\IdeviceWeb.exe
            Action:                               Allow
            """;
        Assert.False(global::IdeviceWeb.Infrastructure.FirewallHelper.HasMatchingAllowRule(wrongPort, exePath, 18080, 18443));
    }

    [Fact]
    public void FirewallHelper_BuildAddRuleArgs_UsesDirectNetshWithPrivateDomainAndLocalSubnet()
    {
        var args = global::IdeviceWeb.Infrastructure.FirewallHelper.BuildAddRuleArgs(null, 8090, 8443);
        Assert.Contains("advfirewall", args);
        Assert.Contains("dir=in", args);
        Assert.Contains("action=allow", args);
        Assert.Contains("protocol=TCP", args);
        Assert.Contains("localport=8090,8443", args);
        Assert.Contains("profile=private,domain", args);
        Assert.Contains("remoteip=localsubnet", args);
        Assert.DoesNotContain("profile=any", args);

        // M8-2: Program-bound rule also restricts protocol and localport.
        var existingExe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrEmpty(existingExe) && existingExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var exeArgs = global::IdeviceWeb.Infrastructure.FirewallHelper.BuildAddRuleArgs(existingExe, 8090, 8443);
            Assert.Contains("protocol=TCP", exeArgs);
            Assert.Contains("localport=8090,8443", exeArgs);
            Assert.Contains(exeArgs, a => a.StartsWith("program=", StringComparison.OrdinalIgnoreCase));
        }

        var delArgs = global::IdeviceWeb.Infrastructure.FirewallHelper.BuildDeleteRuleArgs();
        Assert.Contains("delete", delArgs);
        Assert.Contains(delArgs, a => a.StartsWith("name=", StringComparison.Ordinal));

        var badExe = Path.Combine(Path.GetTempPath(), "bad&name.exe");
        Assert.Throws<ArgumentException>(() =>
            global::IdeviceWeb.Infrastructure.FirewallHelper.BuildAddRuleArgs(badExe, 8090, null));
    }

    private static TcpListener StartNonEphemeralBlocker(out int port)
    {
        for (var i = 0; i < 64; i++)
        {
            var candidate = Random.Shared.Next(20_000, 32_000);
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                port = candidate;
                return listener;
            }
            catch (SocketException)
            {
            }
        }

        var fallback = new TcpListener(IPAddress.Loopback, 0);
        fallback.Start();
        port = ((IPEndPoint)fallback.LocalEndpoint).Port;
        return fallback;
    }

    [Fact]
    public async Task KestrelServerHost_BindsSelectedAddress_NotWildcardAny()
    {
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"bind-{Guid.NewGuid():N}");
        using var certManager = new CertManager(tempDir);
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });

        try
        {
            var ct = TestContext.Current.CancellationToken;
            var settings = new WebSettings(HttpPort: 18590, HttpsPort: 18943, EnableOta: false);
            var start = await host.StartAsync(settings, "127.0.0.2", ct);
            Assert.True(start.Ok, start.ErrorMessage);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var okResp = await client.GetAsync($"http://127.0.0.2:{start.HttpPort}/healthz", ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

            Assert.False(PortConflictResolver.IsTcpPortFree(start.HttpPort, IPAddress.Parse("127.0.0.2")));
            Assert.True(PortConflictResolver.IsTcpPortFree(start.HttpPort, IPAddress.Parse("127.0.0.3")));
        }
        finally
        {
            await host.StopAsync();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

/// <summary>
/// 改写进程级静态属性 <c>IdeviceWeb.Resources.Strings.Culture</c> 的测试必须独占运行，
/// 防止与并行读取本地化文案或渲染 HTTP 页面的测试发生竞态。
/// </summary>
[CollectionDefinition("IdeviceWebL10n", DisableParallelization = true)]
public sealed class IdeviceWebL10nCollectionDefinition;

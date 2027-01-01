using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Pipe;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace IdeviceWeb.Web;

internal sealed record ServerStartResult(
    bool Ok,
    int HttpPort,
    int HttpsPort,
    bool HttpPortChanged,
    bool HttpsPortChanged,
    string? ErrorMessage);

internal sealed class KestrelServerHost : IAsyncDisposable
{
    private readonly CertManager _certManager;
    private readonly LanSecurityService _security;
    private readonly LibraryReadStore? _libraryStore;
    private readonly RepoReadStore? _repoStore;
    private readonly IndexReadStore? _indexStore;
    private readonly IndexPipeClient? _indexPipeClient;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private WebApplication? _app;
    private string _activeLanIp = IPAddress.Loopback.ToString();

    public KestrelServerHost(
        CertManager certManager,
        LanSecurityService security,
        Action<string> log,
        LibraryReadStore? libraryStore = null,
        RepoReadStore? repoStore = null,
        IndexReadStore? indexStore = null,
        IndexPipeClient? indexPipeClient = null)
    {
        _certManager = certManager ?? throw new ArgumentNullException(nameof(certManager));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _libraryStore = libraryStore;
        _repoStore = repoStore;
        _indexStore = indexStore;
        _indexPipeClient = indexPipeClient;
    }

    public bool IsRunning => _app is not null;
    public int ActiveHttpPort { get; private set; }
    public int ActiveHttpsPort { get; private set; }
    public string ActiveLanIp => _activeLanIp;

    public async Task<ServerStartResult> StartAsync(WebSettings settings, string selectedLanIp, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            var lanIpText = string.IsNullOrWhiteSpace(selectedLanIp) ? IPAddress.Loopback.ToString() : selectedLanIp.Trim();
            if (!IPAddress.TryParse(lanIpText, out var parsedLanIp))
                parsedLanIp = IPAddress.Loopback;

            var listenAddresses = IPAddress.IsLoopback(parsedLanIp)
                ? new[] { parsedLanIp }
                : new[] { parsedLanIp, IPAddress.Loopback };

            var resolved = PortConflictResolver.ResolvePorts(
                settings.HttpPort,
                settings.EnableOta,
                settings.HttpsPort,
                parsedLanIp,
                port => listenAddresses.All(addr => PortConflictResolver.IsTcpPortFree(port, addr)));

            if (!resolved.Ok)
            {
                return new ServerStartResult(false, settings.HttpPort, settings.HttpsPort, false, false, resolved.Error);
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = 64;
                options.Limits.MaxRequestBodySize = 64 * 1024;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);

                foreach (var addr in listenAddresses)
                {
                    options.Listen(addr, resolved.HttpPort);

                    if (settings.EnableOta)
                    {
                        options.Listen(addr, resolved.HttpsPort, listenOptions =>
                        {
                            listenOptions.UseHttps(httpsOptions =>
                            {
                                httpsOptions.ServerCertificateSelector = (_, _) =>
                                    _certManager.GetOrCreateServerCertificate(parsedLanIp);
                            });
                        });
                    }
                }
            });

            var app = builder.Build();
            var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                lanIpText,
                parsedLanIp.ToString()
            };

            app.Use(async (context, next) =>
            {
                var remoteIp = context.Connection.RemoteIpAddress;
                if (!LanNetworkDetector.IsAllowedClientIp(remoteIp))
                {
                    _log($"[安全] 已拦截非局域网客户端：{remoteIp}");
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Forbidden: LAN access only.").ConfigureAwait(false);
                    return;
                }

                var host = context.Request.Host.Value;
                if (!LanSecurityService.IsAllowedHostHeader(host, allowedHosts))
                {
                    _log($"[安全] 已拦截非法 Host 头：{host}（来源 {remoteIp}）");
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("Bad Request: Invalid Host.").ConfigureAwait(false);
                    return;
                }

                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                context.Response.Headers["X-Frame-Options"] = "DENY";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

                var reqPath = context.Request.Path.Value ?? "/";
                if (settings.RequirePinForRead && !IsAnonymousReadAllowedPath(reqPath))
                {
                    var sidCookie = context.Request.Cookies[LanSecurityService.SessionCookieName];
                    if (!_security.TryValidateSessionToken(sidCookie, out _))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.ContentType = "text/plain; charset=utf-8";
                        await context.Response.WriteAsync(Strings.Web_Auth_PinRequired).ConfigureAwait(false);
                        return;
                    }
                }

                await next().ConfigureAwait(false);

                var path = reqPath;
                if (!path.StartsWith("/library/icon/", StringComparison.Ordinal))
                {
                    var scheme = context.Request.IsHttps ? "HTTPS" : "HTTP";
                    _log($"[{scheme}] {context.Request.Method} {RedactAccessLogPath(path)} -> {context.Response.StatusCode} ({remoteIp})");
                }
            });

            MapCoreRoutes(app, settings, lanIpText, resolved.HttpPort, resolved.HttpsPort);
            if (_libraryStore is not null && settings.EnableLibrary)
                LibraryRoutes.MapLibraryRoutes(app, _libraryStore, _security, settings, lanIpText, resolved.HttpsPort, _log);
            if (_repoStore is not null && settings.EnableRepo)
                RepoRoutes.MapRepoRoutes(app, _repoStore, lanIpText, resolved.HttpPort, _log);
            if (_indexStore is not null && _indexPipeClient is not null && settings.EnableRemote)
                RemoteRoutes.MapRemoteRoutes(app, _indexStore, _indexPipeClient, _security, _log);

            await app.StartAsync(ct).ConfigureAwait(false);
            _app = app;
            _activeLanIp = lanIpText;
            ActiveHttpPort = resolved.HttpPort;
            ActiveHttpsPort = settings.EnableOta ? resolved.HttpsPort : settings.HttpsPort;

            _log($"[Web] 服务已启动：HTTP :{ActiveHttpPort}" + (settings.EnableOta ? $"，HTTPS :{ActiveHttpsPort}" : string.Empty) + $"（局域网 {lanIpText}）");

            return new ServerStartResult(
                true,
                ActiveHttpPort,
                ActiveHttpsPort,
                resolved.HttpPortChanged,
                resolved.HttpsPortChanged,
                null);
        }
        catch (Exception ex)
        {
            await StopCoreAsync().ConfigureAwait(false);
            _log($"[Web] 启动失败：{ex.Message}");
            return new ServerStartResult(false, settings.HttpPort, settings.HttpsPort, false, false, ex.Message);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        if (_app is null) return;
        var current = _app;
        _app = null;
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await current.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort graceful stop; force dispose below.
        }
        finally
        {
            try
            {
                await current.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort dispose.
            }
            _log("[Web] 服务已停止。");
        }
    }

    private void MapCoreRoutes(WebApplication app, WebSettings settings, string lanIp, int httpPort, int httpsPort)
    {
        app.MapGet("/healthz", (HttpContext ctx) =>
        {
            if (!IsLoopbackRemote(ctx.Connection.RemoteIpAddress))
                return Results.NotFound();

            return Results.Ok(new { ok = true, httpPort, httpsPort = settings.EnableOta ? httpsPort : (int?)null });
        });

        app.MapGet("/", (HttpContext ctx) =>
        {
            var hostHeader = ctx.Request.Host.HasValue ? ctx.Request.Host.Value : $"{lanIp}:{httpPort}";
            var scheme = ctx.Request.IsHttps ? "https" : "http";
            var baseUrl = $"{scheme}://{hostHeader}";
            var sidCookie = ctx.Request.Cookies[LanSecurityService.SessionCookieName];
            var authenticated = _security.TryValidateSessionToken(sidCookie, out _);
            var loginCsrf = authenticated ? null : IssueLoginCsrfToken(ctx, _security);
            var html = BuildNavigationHtml(
                baseUrl,
                settings,
                libraryImplemented: _libraryStore is not null,
                repoImplemented: _repoStore is not null,
                remoteImplemented: _indexStore is not null && _indexPipeClient is not null,
                isAuthenticated: authenticated,
                loginCsrfToken: loginCsrf,
                isPlainHttp: !ctx.Request.IsHttps);
            return Results.Content(html, "text/html; charset=utf-8");
        });

        app.MapGet("/ca.cer", () =>
        {
            if (!settings.EnableOta)
                return Results.NotFound();
            var der = _certManager.ExportPublicCaDer();
            return Results.File(der, "application/x-x509-ca-cert", "LegacyIPAManagerLANRootCA.cer");
        });

        app.MapGet("/ca.mobileconfig", () =>
        {
            if (!settings.EnableOta)
                return Results.NotFound();
            var xml = _certManager.BuildMobileConfigXml(lanIp);
            return Results.File(Encoding.UTF8.GetBytes(xml), "application/x-apple-aspen-config", "LegacyIPAManagerLAN.mobileconfig");
        });

        app.MapPost("/login", async (HttpContext ctx) =>
        {
            if (!IsSameOriginBrowserPost(ctx))
            {
                _log($"[安全] 已拦截跨站 /login POST（来源 {ctx.Connection.RemoteIpAddress}）");
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden: Cross-site login blocked.").ConfigureAwait(false);
                return;
            }

            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
            var loginBindingId = ctx.Request.Cookies[LanSecurityService.LoginCsrfCookieName];
            var loginCsrfToken = form.TryGetValue("csrf", out var loginCsrf) ? loginCsrf.ToString() : null;
            if (!_security.ValidateLoginCsrfToken(loginCsrfToken, loginBindingId, consume: false))
            {
                _log($"[安全] 登录 CSRF 令牌缺失或无效（来源 {ctx.Connection.RemoteIpAddress}）");
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden: Invalid login token.").ConfigureAwait(false);
                return;
            }

            var pin = form["pin"].ToString();
            var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var returnUrl = form["returnUrl"].ToString().Trim();
            var safeRedirect = IsSafeLocalPath(returnUrl) ? returnUrl : "/";
            var result = _security.VerifyPin(pin, clientIp);

            if (result.LockedOut)
            {
                _log($"[安全] 客户端 {clientIp} PIN 错误过多已锁定（{result.RetryAfterSeconds} 秒）");
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ctx.Response.Headers["Retry-After"] = result.RetryAfterSeconds.ToString();
                await ctx.Response.WriteAsync($"Locked out. Retry after {result.RetryAfterSeconds}s.").ConfigureAwait(false);
                return;
            }

            if (!result.Ok)
            {
                _log($"[安全] 客户端 {clientIp} 提交了无效 PIN");
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(BuildInvalidPinHtml(safeRedirect, loginCsrfToken!)).ConfigureAwait(false);
                return;
            }

            if (!_security.ValidateLoginCsrfToken(loginCsrfToken, loginBindingId, consume: true))
            {
                _log($"[安全] 已拦截重放的登录 CSRF 令牌（来源 {ctx.Connection.RemoteIpAddress}）");
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden: Invalid login token.").ConfigureAwait(false);
                return;
            }

            var token = _security.CreateSessionToken();
            ctx.Response.Cookies.Append(LanSecurityService.SessionCookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = ctx.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/"
            });
            ctx.Response.Redirect(safeRedirect);
        });
    }

    internal static bool IsSafeLocalPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
            return false;

        foreach (var ch in path)
        {
            if (char.IsControl(ch) || ch == '\\')
                return false;
        }

        if (path.Length > 1 && path[1] == '/')
            return false;

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (decoded.StartsWith("//", StringComparison.Ordinal) || decoded.StartsWith("/\\", StringComparison.Ordinal))
            return false;

        return Uri.TryCreate(path, UriKind.Relative, out var uri) && !uri.IsAbsoluteUri;
    }

    internal static bool IsLoopbackRemote(IPAddress? remoteIp)
    {
        if (remoteIp is null)
            return false;

        var addr = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        return IPAddress.IsLoopback(addr);
    }

    private static bool IsAnonymousReadAllowedPath(string path)
        => string.Equals(path, "/", StringComparison.Ordinal)
           || string.Equals(path, "/login", StringComparison.Ordinal)
           || string.Equals(path, "/healthz", StringComparison.Ordinal)
           || string.Equals(path, "/ca.cer", StringComparison.Ordinal)
           || string.Equals(path, "/ca.mobileconfig", StringComparison.Ordinal)
           || path.StartsWith("/ota/", StringComparison.Ordinal)
           // Cydia APT clients cannot complete PIN login forms; /repo only serves public archived .deb packages.
           || string.Equals(path, "/repo", StringComparison.Ordinal)
           || path.StartsWith("/repo/", StringComparison.Ordinal);

    internal static string IssueLoginCsrfToken(HttpContext ctx, LanSecurityService security)
    {
        var bindingId = ctx.Request.Cookies[LanSecurityService.LoginCsrfCookieName];
        if (!LanSecurityService.IsValidLoginCsrfBindingId(bindingId))
        {
            bindingId = security.CreateLoginCsrfBindingId();
            ctx.Response.Cookies.Append(LanSecurityService.LoginCsrfCookieName, bindingId, new CookieOptions
            {
                HttpOnly = true,
                Secure = ctx.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                MaxAge = TimeSpan.FromHours(1)
            });
        }
        return security.CreateLoginCsrfToken(bindingId!, clientIp: ctx.Connection.RemoteIpAddress?.ToString());
    }

    private static string BuildInvalidPinHtml(string safeReturnUrl, string loginCsrfToken)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder(640);
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>{enc.Encode(Strings.App_Title)}</title>");
        sb.Append("<style>");
        sb.Append("body{font-family:Helvetica,Arial,sans-serif;margin:14px;background:#fff;color:#111;line-height:1.45}");
        sb.Append("fieldset{border:1px solid #ccc;padding:10px 12px;margin:10px 0}");
        sb.Append("legend{font-weight:bold;padding:0 4px}");
        sb.Append("button.btn{display:inline-block;padding:6px 12px;background:#0969da;color:#fff;border:0;font-size:14px}");
        sb.Append(".err{color:#cf222e;font-weight:bold}");
        sb.Append("</style></head><body>");
        sb.Append($"<fieldset><legend>{enc.Encode(Strings.Web_Nav_PinSectionTitle)}</legend>");
        sb.Append($"<p class=\"err\">{enc.Encode(Strings.Web_Login_InvalidPin)}</p>");
        sb.Append("<form method=\"post\" action=\"/login\">");
        sb.Append($"<input type=\"hidden\" name=\"returnUrl\" value=\"{enc.Encode(safeReturnUrl)}\">");
        sb.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{enc.Encode(loginCsrfToken)}\">");
        sb.Append("<input type=\"password\" name=\"pin\" inputmode=\"numeric\" maxlength=\"6\" style=\"padding:6px;max-width:140px\" required> ");
        sb.Append($"<button class=\"btn\" type=\"submit\">{enc.Encode(Strings.Web_Remote_UnlockBtn)}</button></form>");
        sb.Append($"<p><a href=\"{enc.Encode(safeReturnUrl)}\">{enc.Encode(Strings.Web_Nav_Title)}</a></p>");
        sb.Append("</fieldset></body></html>");
        return sb.ToString();
    }

    internal static bool IsSameOriginBrowserPost(HttpContext ctx)
    {
        var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString().Trim();
        if (string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
            return false;

        var expectedHost = ctx.Request.Host.Value;
        var origin = ctx.Request.Headers.Origin.ToString().Trim();
        if (!string.IsNullOrEmpty(origin))
        {
            if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
                return false;

            var originHost = originUri.IsDefaultPort ? originUri.Host : $"{originUri.Host}:{originUri.Port}";
            return string.Equals(originHost, expectedHost, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(originUri.Authority, expectedHost, StringComparison.OrdinalIgnoreCase);
        }

        var referer = ctx.Request.Headers.Referer.ToString().Trim();
        if (!string.IsNullOrEmpty(referer))
        {
            if (!Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
                return false;

            var refHost = refUri.IsDefaultPort ? refUri.Host : $"{refUri.Host}:{refUri.Port}";
            return string.Equals(refHost, expectedHost, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(refUri.Authority, expectedHost, StringComparison.OrdinalIgnoreCase);
        }

        // iOS 4–10 老 Safari 不发 Sec-Fetch-Site，部分表单提交场景也会省略 Origin/Referer；
        // 三个写端点（/login、/ota/request、/remote/download）在紧随其后均强制校验绑定 CSRF Token。
        return true;
    }

    internal static string RedactAccessLogPath(string path)
    {
        const string prefix = "/ota/";
        if (string.IsNullOrEmpty(path) || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return path;

        var ticketStart = prefix.Length;
        var nextSlash = path.IndexOf('/', ticketStart);
        if (nextSlash < 0)
            return "/ota/***";

        return string.Concat("/ota/***", path.AsSpan(nextSlash));
    }

    internal static string BuildNavigationHtml(
        string baseUrl,
        WebSettings settings,
        bool libraryImplemented = false,
        bool repoImplemented = false,
        bool remoteImplemented = false,
        bool isAuthenticated = true,
        string? loginCsrfToken = null,
        bool isPlainHttp = true)
    {
        var enc = HtmlEncoder.Default;
        var libraryUrl = enc.Encode($"{baseUrl}/library");
        var repoUrl = enc.Encode($"{baseUrl}/repo");
        var remoteUrl = enc.Encode($"{baseUrl}/remote");

        var sb = new StringBuilder(1536);
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>{enc.Encode(Strings.App_Title)}</title>");
        sb.Append("<style>");
        sb.Append("body{font-family:Helvetica,Arial,sans-serif;margin:14px;background:#fff;color:#111;line-height:1.45}");
        sb.Append("fieldset{border:1px solid #ccc;padding:10px 12px;margin:10px 0}");
        sb.Append("legend{font-weight:bold;padding:0 4px}");
        sb.Append("input.url{display:block;width:98%;font-family:monospace;font-size:13px;padding:5px;margin:6px 0;border:1px solid #bbb;background:#f8f8f8}");
        sb.Append("a.btn,button.btn{display:inline-block;padding:6px 12px;background:#0969da;color:#fff;text-decoration:none;font-size:14px;border:0}");
        sb.Append(".muted{color:#555;font-size:13px}");
        sb.Append("</style></head><body>");
        sb.Append($"<h1>{enc.Encode(Strings.Web_Nav_Title)}</h1>");
        sb.Append($"<p class=\"muted\">{enc.Encode(string.Format(Strings.Web_Nav_SubtitleFormat, baseUrl))}</p>");
        if (isPlainHttp)
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Nav_HttpWarning)}</p>");

        if (settings.RequirePinForRead && !isAuthenticated)
        {
            sb.Append($"<fieldset><legend>{enc.Encode(Strings.Web_Nav_PinSectionTitle)}</legend>");
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Nav_ReadProtectedHint)}</p>");
            sb.Append("<form method=\"post\" action=\"/login\">");
            sb.Append("<input type=\"hidden\" name=\"returnUrl\" value=\"/\">");
            if (!string.IsNullOrEmpty(loginCsrfToken))
                sb.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{enc.Encode(loginCsrfToken)}\">");
            sb.Append("<input type=\"password\" name=\"pin\" inputmode=\"numeric\" maxlength=\"6\" style=\"padding:6px;max-width:140px\" required> ");
            sb.Append($"<button class=\"btn\" type=\"submit\">{enc.Encode(Strings.Web_Remote_UnlockBtn)}</button></form></fieldset>");
        }

        AppendNavCard(sb, Strings.Web_Nav_LibraryTitle, libraryUrl, settings.EnableLibrary, libraryImplemented);
        AppendNavCard(sb, Strings.Web_Nav_RepoTitle, repoUrl, settings.EnableRepo, repoImplemented);
        AppendNavCard(sb, Strings.Web_Nav_RemoteTitle, remoteUrl, settings.EnableRemote, remoteImplemented);

        if (settings.EnableOta)
        {
            var caUrl = enc.Encode($"{baseUrl}/ca.mobileconfig");
            sb.Append($"<fieldset><legend>{enc.Encode(Strings.Web_Nav_OtaTitle)}</legend>");
            sb.Append($"<input class=\"url\" type=\"text\" readonly value=\"{caUrl}\">");
            sb.Append($"<a class=\"btn\" href=\"{caUrl}\">{enc.Encode(Strings.Web_Nav_InstallProfile)}</a>");
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Nav_OtaCertTrustHint)}</p></fieldset>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void AppendNavCard(StringBuilder sb, string title, string safeUrl, bool enabled, bool implemented)
    {
        var enc = HtmlEncoder.Default;
        sb.Append($"<fieldset><legend>{enc.Encode(title)}</legend>");
        if (!enabled)
        {
            sb.Append($"<span class=\"muted\">({enc.Encode(Strings.Web_Nav_Disabled)})</span></fieldset>");
            return;
        }
        if (!implemented)
        {
            sb.Append($"<span class=\"muted\">({enc.Encode(Strings.Web_Nav_ComingSoon)})</span></fieldset>");
            return;
        }
        sb.Append($"<input class=\"url\" type=\"text\" readonly value=\"{safeUrl}\">");
        sb.Append($"<a class=\"btn\" href=\"{safeUrl}\">{enc.Encode(Strings.Web_Nav_Open)}</a>");
        sb.Append("</fieldset>");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}

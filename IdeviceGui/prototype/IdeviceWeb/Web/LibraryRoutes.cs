using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Xml.Linq;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdeviceWeb.Web;

internal static class LibraryRoutes
{
    private const int DefaultPageSize = 20;

    public static void MapLibraryRoutes(
        WebApplication app,
        LibraryReadStore store,
        LanSecurityService security,
        WebSettings settings,
        string lanIp,
        int httpsPort,
        Action<string> log)
    {
        app.MapGet("/library", (HttpContext ctx) => ExecuteWithFallback(ctx, "/library 列表页", log, () =>
        {
            var q = ctx.Request.Query["q"].ToString();
            var sort = ctx.Request.Query["sort"].ToString();
            var dir = ctx.Request.Query["dir"].ToString();
            var desc = string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase);
            _ = int.TryParse(ctx.Request.Query["page"].ToString(), out var page);
            if (page <= 0) page = 1;

            var pageResult = store.QueryPage(q, sort, desc, page, DefaultPageSize);
            var itmsBaseUrl = ResolveItmsBaseUrl(ctx, settings, lanIp, httpsPort);
            var html = BuildListHtml(store.IsAvailable, pageResult, q, sort, desc, itmsBaseUrl, settings.EnableOta, settings.RequirePinForRead);
            return Results.Content(html, "text/html; charset=utf-8");
        }));

        app.MapGet("/library/{id:long}", (long id, HttpContext ctx) => ExecuteWithFallback(ctx, $"/library/{id} 详情页", log, () =>
        {
            var detail = store.GetDetail(id);
            if (detail is null)
                return Results.NotFound();

            var sidCookie = ctx.Request.Cookies[LanSecurityService.SessionCookieName];
            var authenticated = security.TryValidateSessionToken(sidCookie, out var sessionId);
            var csrf = authenticated ? security.CreateCsrfToken(sessionId) : null;
            var loginCsrf = authenticated ? null : KestrelServerHost.IssueLoginCsrfToken(ctx, security);
            var itmsBaseUrl = ResolveItmsBaseUrl(ctx, settings, lanIp, httpsPort);
            var html = BuildDetailHtml(detail, settings.EnableOta, settings.RequirePinForRead, authenticated, csrf, loginCsrf, itmsBaseUrl);
            return Results.Content(html, "text/html; charset=utf-8");
        }));

        IResult ServeLibraryIcon(long id, HttpContext ctx)
            => ExecuteWithFallback(ctx, $"/library/icon/{id}", log, () =>
            {
                if (!store.TryGetIconPath(id, out var iconPath))
                    return Results.NotFound();

                ctx.Response.Headers["Cache-Control"] = "public, max-age=3600";
                return Results.File(iconPath, "image/png");
            });

        app.MapMethods("/library/icon/{id:long}", ["GET", "HEAD"], ServeLibraryIcon);
        app.MapMethods("/library/icon/{id:long}.png", ["GET", "HEAD"], ServeLibraryIcon);

        IResult ServeLibraryIpa(long id, HttpContext ctx)
        {
            return ExecuteWithFallback(ctx, $"/library/download/{id}", log, () =>
            {
                if (!store.TryGetDownloadFile(id, out var filePath, out var downloadName))
                    return Results.NotFound();

                return Results.File(filePath, "application/octet-stream", downloadName, enableRangeProcessing: true);
            });
        }

        app.MapMethods("/library/download/{id:long}", ["GET", "HEAD"], ServeLibraryIpa);
        app.MapMethods("/library/download/{id:long}.ipa", ["GET", "HEAD"], ServeLibraryIpa);

        app.MapMethods("/library/manifest/{id:long}.plist", ["GET", "HEAD"], (long id, HttpContext ctx) =>
            ExecuteWithFallback(ctx, $"/library/manifest/{id}.plist", log, () =>
            {
                var detail = store.GetDetail(id);
                if (detail is null || !store.TryGetDownloadFile(id, out _, out _))
                    return Results.NotFound();

                var baseUrl = ResolveRequestBaseUrl(ctx, lanIp);
                var ipaUrl = $"{baseUrl}/library/download/{id}.ipa";
                var displayImageUrl = detail.HasIcon ? $"{baseUrl}/library/icon/{id}.png" : null;
                var plistXml = BuildManifestPlistXml(detail, ipaUrl, displayImageUrl);
                log($"[Manifest] #{id} ipaUrl={ipaUrl} -> {ctx.Connection.RemoteIpAddress}");
                return Results.Content(plistXml, "text/xml; charset=utf-8");
            }));

        app.MapPost("/ota/request", async (HttpContext ctx) =>
        {
            try
            {
                if (!settings.EnableOta)
                    return Results.NotFound();

                if (!KestrelServerHost.IsSameOriginBrowserPost(ctx))
                {
                    log($"[安全] 已拦截跨站 /ota/request POST（来源 {ctx.Connection.RemoteIpAddress}）");
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var sidCookie = ctx.Request.Cookies[LanSecurityService.SessionCookieName];
                if (!security.TryValidateSessionToken(sidCookie, out var sessionId))
                    return Results.Unauthorized();

                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
                var csrf = form["csrf"].ToString();
                if (!security.ValidateCsrfToken(sessionId, csrf))
                {
                    log($"[安全] OTA CSRF 校验失败（来源 {ctx.Connection.RemoteIpAddress}）");
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!long.TryParse(form["packageId"].ToString(), out var packageId) || packageId <= 0)
                    return Results.BadRequest();

                var detail = store.GetDetail(packageId);
                if (detail is null || !store.TryGetDownloadFile(packageId, out _, out _))
                    return Results.NotFound();

                var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var ticket = security.CreateOtaTicket(packageId, clientIp);
                var otaBaseUrl = ResolveHttpsBaseUrl(ctx, lanIp, httpsPort);
                var manifestUrl = $"{otaBaseUrl}/ota/{ticket}/manifest.plist";
                var itmsUrl = $"itms-services://?action=download-manifest&url={Uri.EscapeDataString(manifestUrl)}";
                log($"[OTA] 已为包 #{packageId} 签发安装票据（来源 {clientIp}）");

                var html = BuildOtaReadyHtml(detail, itmsUrl);
                return Results.Content(html, "text/html; charset=utf-8");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return HandleFallbackException(ctx, "Library", "/ota/request", log, ex);
            }
        });

        app.MapMethods("/ota/{ticket}/manifest.plist", ["GET", "HEAD"], (string ticket, HttpContext ctx) =>
            ExecuteWithFallback(ctx, "/ota manifest.plist", log, () =>
            {
                if (!settings.EnableOta)
                    return Results.NotFound();

                var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                if (!LanSecurityService.TryParseOtaTicketPackageId(ticket, out var packageId)
                    || !security.TryValidateOtaTicket(ticket, packageId, clientIp))
                {
                    log($"[安全] 无效的 OTA manifest 票据（来源 {clientIp}）");
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var detail = store.GetDetail(packageId);
                if (detail is null || !store.TryGetDownloadFile(packageId, out _, out _))
                    return Results.NotFound();

                var otaBaseUrl = ResolveHttpsBaseUrl(ctx, lanIp, httpsPort);
                var ipaUrl = $"{otaBaseUrl}/ota/{ticket}/app.ipa";
                var displayImageUrl = !settings.RequirePinForRead && detail.HasIcon ? $"{otaBaseUrl}/library/icon/{packageId}.png" : null;
                var plistXml = BuildManifestPlistXml(detail, ipaUrl, displayImageUrl);
                return Results.Content(plistXml, "application/xml; charset=utf-8");
            }));

        app.MapMethods("/ota/{ticket}/app.ipa", ["GET", "HEAD"], (string ticket, HttpContext ctx) =>
            ExecuteWithFallback(ctx, "/ota app.ipa", log, () =>
            {
                if (!settings.EnableOta)
                    return Results.NotFound();

                var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                if (!LanSecurityService.TryParseOtaTicketPackageId(ticket, out var packageId)
                    || !security.TryValidateOtaTicket(ticket, packageId, clientIp))
                {
                    log($"[安全] 无效的 OTA 下载票据（来源 {clientIp}）");
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!store.TryGetDownloadFile(packageId, out var filePath, out var downloadName))
                    return Results.NotFound();

                return Results.File(filePath, "application/octet-stream", downloadName, enableRangeProcessing: true);
            }));
    }

    internal static IResult ExecuteWithFallback(HttpContext ctx, string operation, Action<string> log, Func<IResult> action)
        => ExecuteWithFallbackCore(ctx, "Library", operation, log, action);

    internal static IResult ExecuteWithFallbackCore(HttpContext ctx, string scope, string operation, Action<string> log, Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HandleFallbackException(ctx, scope, operation, log, ex);
        }
    }

    private static IResult HandleFallbackException(HttpContext ctx, string scope, string operation, Action<string> log, Exception ex)
    {
        log($"[{scope}] {operation} 失败，降级返回 503：{ex.GetType().Name}: {ex.Message}");
        if (ctx.Response.HasStarted)
            return Results.Empty;

        ctx.Response.Headers.RetryAfter = "30";
        return CreateServiceUnavailableResult();
    }

    internal static IResult CreateServiceUnavailableResult()
        => Results.Text(Strings.Web_ServiceUnavailable, "text/plain; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);

    internal static string BuildManifestPlistXml(LibraryItemDetail detail, string ipaUrl, string? displayImageUrl = null)
    {
        var bundleId = string.IsNullOrWhiteSpace(detail.BundleId) ? $"local.ipa.{detail.Id}" : detail.BundleId;
        var version = string.IsNullOrWhiteSpace(detail.Version) ? "1.0" : detail.Version;
        var title = string.IsNullOrWhiteSpace(detail.DisplayName) ? detail.FileName : detail.DisplayName;

        var assets = new XElement("array",
            new XElement("dict",
                new XElement("key", "kind"),
                new XElement("string", "software-package"),
                new XElement("key", "url"),
                new XElement("string", ipaUrl)));

        if (!string.IsNullOrWhiteSpace(displayImageUrl))
        {
            assets.Add(new XElement("dict",
                new XElement("key", "kind"),
                new XElement("string", "display-image"),
                new XElement("key", "needs-shine"),
                new XElement("false"),
                new XElement("key", "url"),
                new XElement("string", displayImageUrl)));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist",
                new XAttribute("version", "1.0"),
                new XElement("dict",
                    new XElement("key", "items"),
                    new XElement("array",
                        new XElement("dict",
                            new XElement("key", "assets"),
                            assets,
                            new XElement("key", "metadata"),
                            new XElement("dict",
                                new XElement("key", "bundle-identifier"),
                                new XElement("string", bundleId),
                                new XElement("key", "bundle-version"),
                                new XElement("string", version),
                                new XElement("key", "kind"),
                                new XElement("string", "software"),
                                new XElement("key", "title"),
                                new XElement("string", title)))))));

        using var writer = new Utf8StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    private static string ResolveRequestBaseUrl(HttpContext ctx, string lanIp)
    {
        var scheme = ctx.Request.IsHttps ? "https" : "http";
        var host = ctx.Request.Host.HasValue ? ctx.Request.Host.Value : lanIp;
        return $"{scheme}://{host}";
    }

    internal static string ResolveHttpsBaseUrl(HttpContext ctx, string lanIp, int httpsPort)
    {
        var hostOnly = ctx.Request.Host.HasValue && !string.IsNullOrWhiteSpace(ctx.Request.Host.Host)
            ? ctx.Request.Host.Host
            : lanIp;
        if (hostOnly.Contains(':') && !hostOnly.StartsWith('['))
            hostOnly = $"[{hostOnly}]";
        return $"https://{hostOnly}:{httpsPort}";
    }

    private static string ResolveItmsBaseUrl(HttpContext ctx, WebSettings settings, string lanIp, int httpsPort)
    {
        if (settings.EnableOta || ctx.Request.IsHttps)
            return ResolveHttpsBaseUrl(ctx, lanIp, httpsPort);

        return ResolveRequestBaseUrl(ctx, lanIp);
    }

    private static string BuildItmsUrl(string baseUrl, long packageId)
    {
        var manifestUrl = $"{baseUrl}/library/manifest/{packageId}.plist";
        return $"itms-services://?action=download-manifest&url={Uri.EscapeDataString(manifestUrl)}";
    }

    private static string BuildListHtml(
        bool isAvailable,
        LibraryPageResult pageResult,
        string query,
        string sort,
        bool desc,
        string itmsBaseUrl,
        bool enableOta,
        bool requirePinForRead)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder(4096);
        AppendHeader(sb, Strings.Web_Lib_Title);

        sb.Append($"<div class=\"top\"><a class=\"btn btn-sec\" href=\"/\">{enc.Encode(Strings.Web_Lib_Home)}</a> ");
        if (enableOta)
            sb.Append($"<a class=\"btn btn-sec\" href=\"/ca.mobileconfig\">{enc.Encode(Strings.Web_Nav_InstallProfile)}</a> ");
        sb.Append($"<strong>{enc.Encode(Strings.Web_Lib_Title)}</strong></div>");
        if (enableOta)
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Nav_OtaCertTrustHint)} · {enc.Encode(Strings.Web_Lib_OtaSignHint)}</p>");
        else
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_ItmsHttpNote)}</p>");

        if (!isAvailable)
        {
            sb.Append($"<div class=\"card\">{enc.Encode(Strings.Web_Lib_DbMissing)}</div>");
            sb.Append("</body></html>");
            return sb.ToString();
        }

        sb.Append("<form method=\"get\" action=\"/library\" class=\"card\">");
        sb.Append($"<input type=\"text\" name=\"q\" value=\"{enc.Encode(query)}\" placeholder=\"{enc.Encode(Strings.Web_Lib_SearchPlaceholder)}\" class=\"inp\">");
        sb.Append($"<input type=\"hidden\" name=\"sort\" value=\"{enc.Encode(sort)}\">");
        if (desc) sb.Append("<input type=\"hidden\" name=\"dir\" value=\"desc\">");
        sb.Append($"<button class=\"btn\" type=\"submit\">{enc.Encode(Strings.Web_Lib_Search)}</button> ");
        if (!string.IsNullOrWhiteSpace(query))
            sb.Append($"<a class=\"btn btn-sec\" href=\"/library\">{enc.Encode(Strings.Web_Lib_Clear)}</a>");
        sb.Append("</form>");

        sb.Append("<div class=\"muted\" style=\"margin:6px 0\">");
        sb.Append(enc.Encode(Strings.Web_Lib_SortBy)).Append(' ');
        AppendSortLink(sb, "name", Strings.Web_Lib_SortName, query, sort, desc);
        AppendSortLink(sb, "size", Strings.Web_Lib_Size, query, sort, desc);
        AppendSortLink(sb, "minos", Strings.Web_Lib_MinOs, query, sort, desc);
        AppendSortLink(sb, "mtime", Strings.Web_Lib_SortMtime, query, sort, desc);
        sb.Append("</div>");

        var summary = string.Format(CultureInfo.CurrentUICulture, Strings.Web_Lib_SummaryFormat, pageResult.TotalCount, pageResult.Page, pageResult.TotalPages);
        sb.Append($"<p class=\"muted\">{enc.Encode(summary)}</p>");

        if (pageResult.Items.Count == 0)
        {
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_Empty)}</p>");
        }
        else
        {
            sb.Append("<table>");
            foreach (var item in pageResult.Items)
            {
                sb.Append("<tr><td class=\"icocell\">");
                if (item.HasIcon)
                    sb.Append($"<img src=\"/library/icon/{item.Id}\" width=\"40\" height=\"40\" alt=\"\">");
                sb.Append("</td><td>");
                sb.Append($"<div><strong><a href=\"/library/{item.Id}\">{enc.Encode(item.DisplayName)}</a></strong></div>");
                sb.Append($"<div class=\"muted\">{enc.Encode(item.BundleId)} · {enc.Encode(item.Version)} · {enc.Encode(FormatSize(item.FileSize))}");
                if (!string.IsNullOrWhiteSpace(item.MinOs))
                    sb.Append($" · iOS {enc.Encode(item.MinOs)}+");
                sb.Append("</div>");
                sb.Append($"<div class=\"acts\"><a class=\"btn btn-sec\" href=\"/library/{item.Id}\">{enc.Encode(Strings.Web_Lib_Details)}</a> ");
                if (enableOta && !requirePinForRead)
                    sb.Append($"<a class=\"btn\" href=\"{enc.Encode(BuildItmsUrl(itmsBaseUrl, item.Id))}\">{enc.Encode(Strings.Web_Lib_ItmsInstall)}</a> ");
                sb.Append($"<a class=\"btn btn-sec\" href=\"/library/download/{item.Id}\">{enc.Encode(Strings.Web_Lib_DownloadIpa)}</a></div>");
                sb.Append("</td></tr>");
            }
            sb.Append("</table>");
        }

        if (pageResult.TotalPages > 1)
        {
            sb.Append("<div class=\"pager\">");
            if (pageResult.Page > 1)
                sb.Append($"<a class=\"btn btn-sec\" href=\"{enc.Encode(BuildPageUrl(query, sort, desc, pageResult.Page - 1))}\">{enc.Encode(Strings.Web_Lib_Prev)}</a>");
            if (pageResult.Page < pageResult.TotalPages)
                sb.Append($"<a class=\"btn btn-sec\" href=\"{enc.Encode(BuildPageUrl(query, sort, desc, pageResult.Page + 1))}\">{enc.Encode(Strings.Web_Lib_Next)}</a>");
            sb.Append("</div>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string BuildDetailHtml(LibraryItemDetail detail, bool enableOta, bool requirePinForRead, bool authenticated, string? csrf, string? loginCsrf, string itmsBaseUrl)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder(2048);
        AppendHeader(sb, detail.DisplayName);

        sb.Append($"<div class=\"top\"><a class=\"btn btn-sec\" href=\"/library\">{enc.Encode(Strings.Web_Lib_BackToList)}</a></div>");
        sb.Append("<div class=\"card\">");
        if (detail.HasIcon)
            sb.Append($"<img class=\"ico\" src=\"/library/icon/{detail.Id}\" width=\"56\" height=\"56\" alt=\"\" style=\"margin-bottom:8px\">");
        sb.Append($"<h2>{enc.Encode(detail.DisplayName)}</h2>");
        AppendMetaRow(sb, Strings.Web_Lib_BundleId, detail.BundleId);
        AppendMetaRow(sb, Strings.Web_Lib_Version, string.IsNullOrWhiteSpace(detail.Build) ? detail.Version : $"{detail.Version} ({detail.Build})");
        AppendMetaRow(sb, Strings.Web_Lib_MinOs, detail.MinOs);
        AppendMetaRow(sb, Strings.Web_Lib_Arch, detail.Arch);
        AppendMetaRow(sb, Strings.Web_Lib_Size, FormatSize(detail.FileSize));
        AppendMetaRow(sb, Strings.Web_Lib_File, detail.FileName);
        AppendMetaRow(sb, Strings.Web_Lib_Origin, detail.OriginKind);
        sb.Append("<p>");
        if (enableOta && !requirePinForRead)
            sb.Append($"<a class=\"btn\" href=\"{enc.Encode(BuildItmsUrl(itmsBaseUrl, detail.Id))}\">{enc.Encode(Strings.Web_Lib_ItmsInstall)}</a> ");
        sb.Append($"<a class=\"btn btn-sec\" href=\"/library/download/{detail.Id}\">{enc.Encode(Strings.Web_Lib_DownloadIpa)}</a></p>");
        if (enableOta)
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_OtaSignHint)}</p>");
        else
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_ItmsHttpNote)}</p>");
        sb.Append("</div>");

        if (enableOta)
        {
            sb.Append($"<div class=\"card\"><h3>{enc.Encode(Strings.Web_Lib_OtaSection)}</h3>");
            sb.Append($"<p><a class=\"btn btn-sec\" href=\"/ca.mobileconfig\">{enc.Encode(Strings.Web_Nav_InstallProfile)}</a></p>");
            sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Nav_OtaCertTrustHint)}</p>");
            if (!authenticated)
            {
                sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_OtaPinPrompt)}</p>");
                sb.Append("<form method=\"post\" action=\"/login\">");
                sb.Append($"<input type=\"hidden\" name=\"returnUrl\" value=\"/library/{detail.Id}\">");
                if (!string.IsNullOrEmpty(loginCsrf))
                    sb.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{enc.Encode(loginCsrf)}\">");
                sb.Append("<input type=\"password\" name=\"pin\" inputmode=\"numeric\" maxlength=\"6\" class=\"inp\" style=\"max-width:160px\" required> ");
                sb.Append($"<button class=\"btn\" type=\"submit\">{enc.Encode(Strings.Web_Lib_OtaLoginBtn)}</button></form>");
            }
            else
            {
                sb.Append("<form method=\"post\" action=\"/ota/request\">");
                sb.Append($"<input type=\"hidden\" name=\"packageId\" value=\"{detail.Id}\">");
                sb.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{enc.Encode(csrf ?? string.Empty)}\">");
                sb.Append($"<button class=\"btn\" type=\"submit\">{enc.Encode(Strings.Web_Lib_OtaGenerateBtn)}</button></form>");
            }
            sb.Append("</div>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string BuildOtaReadyHtml(LibraryItemDetail detail, string itmsUrl)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder(1024);
        AppendHeader(sb, Strings.Web_Lib_OtaReadyTitle);
        sb.Append($"<div class=\"card\"><h2>{enc.Encode(detail.DisplayName)}</h2>");
        sb.Append($"<p class=\"muted\">{enc.Encode(Strings.Web_Lib_OtaHint)}</p>");
        sb.Append($"<p><a class=\"btn\" href=\"{enc.Encode(itmsUrl)}\">{enc.Encode(Strings.Web_Lib_OtaInstallNow)}</a> ");
        sb.Append($"<a class=\"btn btn-sec\" href=\"/library/{detail.Id}\">{enc.Encode(Strings.Web_Lib_BackToList)}</a></p>");
        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, string title)
    {
        var enc = HtmlEncoder.Default;
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>{enc.Encode(title)}</title>");
        sb.Append("<style>");
        sb.Append("body{font-family:Helvetica,Arial,sans-serif;margin:14px;background:#fff;color:#111;line-height:1.45}");
        sb.Append(".card{border:1px solid #ccc;padding:10px 12px;margin:8px 0}");
        sb.Append("table{width:100%;border-collapse:collapse}td{padding:8px 4px;border-bottom:1px solid #e5e5e5;vertical-align:top}");
        sb.Append("td.icocell{width:46px;padding-right:8px}img{vertical-align:middle}.acts{margin-top:4px}");
        sb.Append(".inp{padding:6px 8px;border:1px solid #bbb;font-size:14px;width:65%;max-width:260px}");
        sb.Append(".btn{display:inline-block;padding:5px 10px;margin:2px 4px 2px 0;background:#0969da;color:#fff;text-decoration:none;font-size:13px;border:0}");
        sb.Append(".btn-sec{background:#eee;color:#111;border:1px solid #ccc}.muted{color:#555;font-size:12px}");
        sb.Append(".top,.pager{margin:8px 0}");
        sb.Append("</style></head><body>");
    }

    private static void AppendMetaRow(StringBuilder sb, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var enc = HtmlEncoder.Default;
        sb.Append($"<div class=\"muted\"><strong>{enc.Encode(label)}:</strong> {enc.Encode(value)}</div>");
    }

    private static void AppendSortLink(StringBuilder sb, string key, string label, string q, string currentSort, bool desc)
    {
        var isCurrent = string.Equals(key, string.IsNullOrWhiteSpace(currentSort) ? "name" : currentSort, StringComparison.OrdinalIgnoreCase);
        var nextDesc = isCurrent && !desc;
        var url = BuildPageUrl(q, key, nextDesc, 1);
        var marker = isCurrent ? (desc ? " ↓" : " ↑") : "";
        sb.Append($"<a class=\"btn btn-sec\" href=\"{HtmlEncoder.Default.Encode(url)}\">{HtmlEncoder.Default.Encode(label + marker)}</a>");
    }

    private static string BuildPageUrl(string q, string sort, bool desc, int page)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(q))
            parts.Add("q=" + Uri.EscapeDataString(q));
        if (!string.IsNullOrWhiteSpace(sort))
            parts.Add("sort=" + Uri.EscapeDataString(sort));
        if (desc)
            parts.Add("dir=desc");
        if (page > 1)
            parts.Add("page=" + page.ToString(CultureInfo.InvariantCulture));
        return parts.Count == 0 ? "/library" : "/library?" + string.Join('&', parts);
    }

    private static string FormatSize(long bytes)
        => bytes <= 0 ? "0 B" : IdeviceShared.ByteSizeFormatter.FormatFixed1Gb2(bytes);

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}

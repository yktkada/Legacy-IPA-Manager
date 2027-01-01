using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using IdeviceWeb.Data;
using IdeviceWeb.Pipe;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdeviceWeb.Web;

internal static class RemoteRoutes
{
    public static void MapRemoteRoutes(
        WebApplication app,
        IndexReadStore store,
        IndexPipeClient pipeClient,
        LanSecurityService security,
        Action<string> log)
    {
        app.MapGet("/remote", (HttpContext ctx) => HandleList(ctx, store));
        app.MapGet("/remote/{id}", (HttpContext ctx, string id) => HandleDetail(ctx, store, security, id));
        app.MapPost("/remote/download", async Task<IResult> (HttpContext ctx) =>
            await HandleDownloadAsync(ctx, store, pipeClient, security, log).ConfigureAwait(false));
    }

    private static IResult HandleList(HttpContext ctx, IndexReadStore store)
    {
        var q = ctx.Request.Query["q"].ToString();
        var sort = ctx.Request.Query["sort"].ToString();
        var desc = string.Equals(ctx.Request.Query["dir"], "desc", StringComparison.OrdinalIgnoreCase);
        _ = int.TryParse(ctx.Request.Query["page"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var page);
        if (page <= 0) page = 1;

        var result = store.QueryPage(q, sort, desc, page, pageSize: 30);
        return Results.Content(BuildListHtml(result, q, sort, desc), "text/html; charset=utf-8");
    }

    private static IResult HandleDetail(HttpContext ctx, IndexReadStore store, LanSecurityService security, string id)
    {
        var detail = store.GetDetail(id);
        if (detail is null)
            return Results.NotFound();

        var sessionCookie = ctx.Request.Cookies[LanSecurityService.SessionCookieName];
        var isAuthed = security.TryValidateSessionToken(sessionCookie, out var sessionId);
        var csrfToken = isAuthed ? security.CreateCsrfToken(sessionId) : null;
        var loginCsrf = isAuthed ? null : KestrelServerHost.IssueLoginCsrfToken(ctx, security);

        return Results.Content(BuildDetailHtml(detail, isAuthed, csrfToken, loginCsrf, feedback: null, isError: false), "text/html; charset=utf-8");
    }

    private static async Task<IResult> HandleDownloadAsync(
        HttpContext ctx,
        IndexReadStore store,
        IndexPipeClient pipeClient,
        LanSecurityService security,
        Action<string> log)
    {
        if (!KestrelServerHost.IsSameOriginBrowserPost(ctx))
        {
            log($"[安全] 已拦截跨站 /remote/download POST（来源 {ctx.Connection.RemoteIpAddress}）");
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var sessionCookie = ctx.Request.Cookies[LanSecurityService.SessionCookieName];
        if (!security.TryValidateSessionToken(sessionCookie, out var sessionId))
            return Results.Unauthorized();

        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var csrf = form["csrf"].ToString();
        if (!security.ValidateCsrfToken(sessionId, csrf))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var entryId = form["entryId"].ToString();
        var detail = store.GetDetail(entryId);
        if (detail is null)
            return Results.NotFound();

        IndexEnqueueResult result;
        try
        {
            result = await pipeClient.EnqueueAsync(detail.Id, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[Remote] 管道通信异常 id={detail.Id}：{ex.Message}");
            result = new IndexEnqueueResult(false, false, "pipe_io_error");
        }
        var nextCsrf = security.CreateCsrfToken(sessionId);

        if (!result.Ok)
        {
            var errText = MapPipeError(result.Error);
            log($"[Remote] 推送下载失败 id={detail.Id} err={result.Error}（来源 {ctx.Connection.RemoteIpAddress}）");
            ctx.Response.StatusCode = string.Equals(result.Error, "pipe_io_error", StringComparison.Ordinal)
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status200OK;
            return Results.Content(BuildDetailHtml(detail, true, nextCsrf, null, errText, isError: true), "text/html; charset=utf-8");
        }

        var okText = result.Enqueued
            ? Strings.Format(nameof(Strings.Web_Remote_EnqueuedFormat), detail.Title)
            : Strings.Format(nameof(Strings.Web_Remote_AlreadyQueuedFormat), detail.Title);
        log($"[Remote] 已加入下载队列 id={detail.Id}（{detail.Title}），来源 {ctx.Connection.RemoteIpAddress}");
        return Results.Content(BuildDetailHtml(detail, true, nextCsrf, null, okText, isError: false), "text/html; charset=utf-8");
    }

    private static string MapPipeError(string? code) => code switch
    {
        "index_not_running" => Strings.Web_Remote_ErrIndexNotRunning,
        "index_timeout" => Strings.Web_Remote_ErrIndexTimeout,
        "aria2_not_ready" => Strings.Web_Remote_ErrAria2NotReady,
        _ => Strings.Format(nameof(Strings.Web_Remote_ErrPipeFailedFormat), code ?? "unknown"),
    };

    private static string BuildListHtml(RemotePageResult result, string query, string sort, bool desc)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>
            """);
        sb.Append(enc.Encode(Strings.Web_Remote_Title));
        sb.Append("""
              </title>
              <style>
                body { font-family: Helvetica, Arial, sans-serif; margin: 14px; background: #fff; color: #111; line-height: 1.45; }
                .wrap { max-width: 760px; margin: 0 auto; }
                h1 { font-size: 20px; margin: 8px 0; }
                form { margin: 10px 0; }
                input[type=text] { width: 65%; max-width: 320px; padding: 6px 8px; border: 1px solid #bbb; font-size: 14px; }
                button { padding: 6px 12px; background: #0969da; color: #fff; border: 0; font-size: 14px; }
                .meta { font-size: 12.5px; color: #555; margin: 8px 0; }
                ul { list-style: none; padding: 0; margin: 0; }
                li { border-bottom: 1px solid #e5e5e5; padding: 10px 0; }
                .name { font-size: 15px; font-weight: bold; }
                .sub { font-size: 12.5px; color: #555; margin-top: 2px; }
                .pager { margin-top: 12px; }
                .pager a { display: inline-block; padding: 6px 12px; border: 1px solid #ccc; background: #f4f4f4; text-decoration: none; color: #111; font-size: 13px; margin-right: 8px; }
              </style>
            </head>
            <body>
              <div class="wrap">
                <p><a href="/">
            """);
        sb.Append(enc.Encode(Strings.Web_Lib_Home));
        sb.Append("</a></p><h1>");
        sb.Append(enc.Encode(Strings.Web_Remote_Title));
        sb.Append("</h1>");

        if (!result.DbAvailable)
        {
            sb.Append("<p class=\"meta\">").Append(enc.Encode(Strings.Web_Remote_DbMissing)).Append("</p></div></body></html>");
            return sb.ToString();
        }

        sb.Append("<form method=\"get\" action=\"/remote\">");
        sb.Append("<input type=\"text\" name=\"q\" value=\"").Append(enc.Encode(query)).Append("\" placeholder=\"")
          .Append(enc.Encode(Strings.Web_Lib_SearchPlaceholder)).Append("\"> ");
        sb.Append("<button type=\"submit\">").Append(enc.Encode(Strings.Web_Lib_Search)).Append("</button>");
        sb.Append("</form>");

        var summary = Strings.Format(nameof(Strings.Web_Lib_SummaryFormat), result.TotalCount, result.Page, result.TotalPages);
        sb.Append("<div class=\"meta\">").Append(enc.Encode(summary)).Append("</div>");

        if (result.Items.Count == 0)
        {
            sb.Append("<p class=\"meta\">").Append(enc.Encode(Strings.Web_Remote_Empty)).Append("</p>");
        }
        else
        {
            sb.Append("<ul>");
            foreach (var item in result.Items)
            {
                sb.Append("<li><div class=\"name\"><a href=\"/remote/").Append(Uri.EscapeDataString(item.Id)).Append("\">")
                  .Append(enc.Encode(item.Title)).Append("</a></div>");
                sb.Append("<div class=\"sub\">")
                  .Append(enc.Encode(item.BundleId))
                  .Append(" · v").Append(enc.Encode(item.Version))
                  .Append(" · iOS ").Append(enc.Encode(string.IsNullOrWhiteSpace(item.MinOs) ? "-" : item.MinOs))
                  .Append(" · ").Append(enc.Encode(FormatBytes(item.Size)))
                  .Append(" · ").Append(enc.Encode(Strings.Format(nameof(Strings.Web_Remote_SourcesCountFormat), item.SourceCount)))
                  .Append("</div></li>");
            }
            sb.Append("</ul>");
        }

        var dir = desc ? "desc" : "asc";
        sb.Append("<div class=\"pager\">");
        if (result.Page > 1)
            sb.Append("<a href=\"/remote?q=").Append(Uri.EscapeDataString(query)).Append("&sort=").Append(Uri.EscapeDataString(sort)).Append("&dir=").Append(dir).Append("&page=").Append((result.Page - 1).ToString(CultureInfo.InvariantCulture)).Append("\">").Append(enc.Encode(Strings.Web_Lib_Prev)).Append("</a>");
        else
            sb.Append("<span></span>");
        if (result.Page < result.TotalPages)
            sb.Append("<a href=\"/remote?q=").Append(Uri.EscapeDataString(query)).Append("&sort=").Append(Uri.EscapeDataString(sort)).Append("&dir=").Append(dir).Append("&page=").Append((result.Page + 1).ToString(CultureInfo.InvariantCulture)).Append("\">").Append(enc.Encode(Strings.Web_Lib_Next)).Append("</a>");
        sb.Append("</div></div></body></html>");

        return sb.ToString();
    }

    private static string BuildDetailHtml(
        RemoteEntryDetail detail,
        bool isAuthed,
        string? csrfToken,
        string? loginCsrfToken,
        string? feedback,
        bool isError)
    {
        var enc = HtmlEncoder.Default;
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>
            """);
        sb.Append(enc.Encode(detail.Title));
        sb.Append("""
              </title>
              <style>
                body { font-family: Helvetica, Arial, sans-serif; margin: 14px; background: #fff; color: #111; line-height: 1.45; }
                .wrap { max-width: 680px; margin: 0 auto; }
                .back { display: inline-block; margin-bottom: 10px; color: #0969da; text-decoration: none; font-size: 14px; }
                .box { border: 1px solid #ccc; padding: 12px; margin-bottom: 12px; }
                h1 { font-size: 20px; margin: 0 0 8px 0; }
                .kv { font-size: 13.5px; line-height: 1.65; color: #333; }
                .kv b { color: #111; }
                .btn { display: inline-block; padding: 8px 14px; text-decoration: none; font-size: 14px; font-weight: bold; border: 0; background: #1a7f37; color: #fff; }
                .pin-form input[type=password] { padding: 6px 8px; border: 1px solid #bbb; font-size: 15px; width: 130px; margin-right: 6px; }
                .pin-form button { padding: 6px 12px; background: #0969da; color: #fff; border: 0; font-size: 14px; }
                .msg-ok { padding: 8px 10px; background: #dafbe1; color: #116329; margin-bottom: 10px; font-size: 13.5px; }
                .msg-err { padding: 8px 10px; background: #ffebe9; color: #cf222e; margin-bottom: 10px; font-size: 13.5px; }
                .desc { font-size: 13px; color: #555; white-space: pre-wrap; margin-top: 8px; }
              </style>
            </head>
            <body>
              <div class="wrap">
                <a class="back" href="/remote">← 
            """);
        sb.Append(enc.Encode(Strings.Web_Remote_BackToList));
        sb.Append("</a><div class=\"box\"><h1>").Append(enc.Encode(detail.Title)).Append("</h1><div class=\"kv\">");
        AppendKv(sb, enc, Strings.Web_Lib_BundleId, detail.BundleId);
        AppendKv(sb, enc, Strings.Web_Lib_Version, detail.Version);
        AppendKv(sb, enc, Strings.Web_Lib_MinOs, string.IsNullOrWhiteSpace(detail.MinOs) ? "-" : detail.MinOs);
        AppendKv(sb, enc, Strings.Web_Lib_Size, FormatBytes(detail.Size));
        AppendKv(sb, enc, Strings.Web_Remote_Category, string.IsNullOrWhiteSpace(detail.Category) ? "-" : detail.Category);
        AppendKv(sb, enc, Strings.Web_Remote_Sources, detail.SourceCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("</div>");
        if (!string.IsNullOrWhiteSpace(detail.Description))
            sb.Append("<div class=\"desc\">").Append(enc.Encode(detail.Description)).Append("</div>");
        sb.Append("</div>");

        sb.Append("<div class=\"box\">");
        sb.Append("<h2 style=\"font-size:16px;margin:0 0 8px 0;\">").Append(enc.Encode(Strings.Web_Remote_DownloadSection)).Append("</h2>");

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            sb.Append("<div class=\"").Append(isError ? "msg-err" : "msg-ok").Append("\">")
              .Append(enc.Encode(feedback)).Append("</div>");
        }

        if (!isAuthed)
        {
            sb.Append("<div style=\"font-size:13px;color:#57606a;margin-bottom:8px;\">")
              .Append(enc.Encode(Strings.Web_Remote_PinPrompt)).Append("</div>");
            sb.Append("<form class=\"pin-form\" method=\"post\" action=\"/login\">");
            sb.Append("<input type=\"hidden\" name=\"returnUrl\" value=\"").Append(enc.Encode($"/remote/{Uri.EscapeDataString(detail.Id)}")).Append("\" />");
            if (!string.IsNullOrEmpty(loginCsrfToken))
                sb.Append("<input type=\"hidden\" name=\"csrf\" value=\"").Append(enc.Encode(loginCsrfToken)).Append("\" />");
            sb.Append("<input type=\"password\" name=\"pin\" inputmode=\"numeric\" maxlength=\"6\" placeholder=\"PIN\" required />");
            sb.Append("<button type=\"submit\">").Append(enc.Encode(Strings.Web_Remote_UnlockBtn)).Append("</button>");
            sb.Append("</form>");
        }
        else
        {
            sb.Append("<form method=\"post\" action=\"/remote/download\">");
            sb.Append("<input type=\"hidden\" name=\"entryId\" value=\"").Append(enc.Encode(detail.Id)).Append("\" />");
            sb.Append("<input type=\"hidden\" name=\"csrf\" value=\"").Append(enc.Encode(csrfToken ?? string.Empty)).Append("\" />");
            sb.Append("<button class=\"btn\" type=\"submit\">").Append(enc.Encode(Strings.Web_Remote_SendToPcBtn)).Append("</button>");
            sb.Append("</form>");
        }

        sb.Append("</div></div></body></html>");
        return sb.ToString();
    }

    private static void AppendKv(StringBuilder sb, HtmlEncoder enc, string key, string value)
    {
        sb.Append("<div><b>").Append(enc.Encode(key)).Append(":</b> ").Append(enc.Encode(value)).Append("</div>");
    }

    private static string FormatBytes(long bytes)
        => bytes <= 0 ? "-" : IdeviceShared.ByteSizeFormatter.FormatUpToMb(bytes);
}

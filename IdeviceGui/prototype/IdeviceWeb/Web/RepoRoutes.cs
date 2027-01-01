using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using IdeviceWeb.Data;
using IdeviceWeb.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdeviceWeb.Web;

internal static class RepoRoutes
{
    public static void MapRepoRoutes(
        WebApplication app,
        RepoReadStore store,
        string lanIp,
        int httpPort,
        Action<string> log)
    {
        app.MapGet("/repo", (HttpContext ctx) =>
            ExecuteWithFallback(ctx, "浏览页", log, () => HandleRepoBrowse(ctx, store, lanIp, httpPort)));

        app.MapGet("/repo/Release", (HttpContext ctx) =>
            ExecuteWithFallback(ctx, "Release 索引", log, () =>
            {
                var snap = store.BuildAptSnapshot();
                if (TryMatchETag(ctx, snap.ReleaseETag))
                    return Results.StatusCode(StatusCodes.Status304NotModified);
                ctx.Response.Headers.ETag = snap.ReleaseETag;
                return Results.Text(snap.ReleaseText, "text/plain; charset=utf-8");
            }));

        app.MapGet("/repo/Packages", (HttpContext ctx) =>
            ExecuteWithFallback(ctx, "Packages 索引", log, () =>
            {
                var snap = store.BuildAptSnapshot();
                if (TryMatchETag(ctx, snap.PackagesETag))
                    return Results.StatusCode(StatusCodes.Status304NotModified);
                ctx.Response.Headers.ETag = snap.PackagesETag;
                return Results.Bytes(snap.PackagesBytes, "text/plain; charset=utf-8");
            }));

        app.MapGet("/repo/Packages.gz", (HttpContext ctx) =>
            ExecuteWithFallback(ctx, "Packages.gz 索引", log, () =>
            {
                var snap = store.BuildAptSnapshot();
                if (TryMatchETag(ctx, snap.ETag))
                    return Results.StatusCode(StatusCodes.Status304NotModified);
                ctx.Response.Headers.ETag = snap.ETag;
                return Results.Bytes(snap.PackagesGzipBytes, "application/x-gzip");
            }));

        app.MapGet("/repo/debs/{id:long}.deb", (HttpContext ctx, long id) =>
            ExecuteWithFallback(ctx, $"下载 deb #{id}", log, () =>
            {
                if (!store.TryGetDebFile(id, out var fullPath, out var fileName))
                    return Results.NotFound();

                log($"[Repo] 下载 deb id={id}（{fileName}）-> {ctx.Connection.RemoteIpAddress}");
                return Results.File(fullPath, "application/vnd.debian.binary-package", fileName, enableRangeProcessing: true);
            }));
    }

    internal static IResult ExecuteWithFallback(HttpContext ctx, string operation, Action<string> log, Func<IResult> action)
        => LibraryRoutes.ExecuteWithFallbackCore(ctx, "Repo", operation, log, action);

    private static IResult HandleRepoBrowse(HttpContext ctx, RepoReadStore store, string lanIp, int httpPort)
    {
        var q = ctx.Request.Query["q"].ToString();
        _ = int.TryParse(ctx.Request.Query["page"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var page);
        if (page <= 0) page = 1;

        var result = store.QueryPage(q, page, pageSize: 30);
        var host = string.IsNullOrWhiteSpace(ctx.Request.Host.Value) ? $"{lanIp}:{httpPort}" : ctx.Request.Host.Value;
        var repoUrl = $"http://{host}/repo";
        var html = BuildRepoHtml(result, q, repoUrl);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static string BuildRepoHtml(RepoPageResult result, string query, string repoUrl)
    {
        var enc = HtmlEncoder.Default;
        var cydiaAddUrl = "cydia://url/https://cydia.saurik.com/api/share#?source=" + Uri.EscapeDataString(repoUrl);

        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>
            """);
        sb.Append(enc.Encode(Strings.Web_Repo_Title));
        sb.Append("""
              </title>
              <style>
                body { font-family: Helvetica, Arial, sans-serif; margin: 14px; background: #fff; color: #111; line-height: 1.45; }
                .wrap { max-width: 760px; margin: 0 auto; }
                h1 { font-size: 20px; margin: 8px 0; }
                fieldset { border: 1px solid #ccc; padding: 10px 12px; margin: 10px 0; }
                .urlbox { width: 98%; font-family: monospace; font-size: 13px; padding: 5px; border: 1px solid #bbb; background: #f8f8f8; margin: 6px 0; }
                .btn { display: inline-block; padding: 6px 12px; background: #0969da; color: #fff; text-decoration: none; font-size: 13px; margin-right: 6px; }
                .btn-alt { display: inline-block; padding: 6px 12px; background: #eee; color: #111; border: 1px solid #ccc; text-decoration: none; font-size: 13px; margin-right: 6px; }
                form { margin: 10px 0; }
                input[type=text].q { width: 65%; max-width: 320px; padding: 6px 8px; border: 1px solid #bbb; font-size: 14px; }
                button { padding: 6px 12px; background: #0969da; color: #fff; border: 0; font-size: 14px; }
                .meta { font-size: 12.5px; color: #555; margin: 8px 0; }
                ul { list-style: none; padding: 0; margin: 0; }
                li { border-bottom: 1px solid #e5e5e5; padding: 10px 0; }
                .name { font-size: 15px; font-weight: bold; }
                .sub { font-size: 12.5px; color: #555; margin: 2px 0 6px 0; }
                .pager { margin-top: 12px; }
              </style>
            </head>
            <body>
              <div class="wrap">
                <p><a href="/">
            """);
        sb.Append(enc.Encode(Strings.Web_Lib_Home));
        sb.Append("</a></p><h1>");
        sb.Append(enc.Encode(Strings.Web_Repo_Title));
        sb.Append("</h1>");

        sb.Append("<fieldset>");
        sb.Append("<div class=\"meta\">").Append(enc.Encode(Strings.Web_Repo_SourceHint)).Append("</div>");
        sb.Append("<input class=\"urlbox\" type=\"text\" readonly value=\"").Append(enc.Encode(repoUrl)).Append("\">");
        sb.Append("<div><a class=\"btn\" href=\"").Append(enc.Encode(cydiaAddUrl)).Append("\">").Append(enc.Encode(Strings.Web_Repo_AddToCydia)).Append("</a>");
        sb.Append("<a class=\"btn-alt\" href=\"/repo/Packages\">Packages</a></div>");
        sb.Append("</fieldset>");

        if (!result.DbAvailable)
        {
            sb.Append("<p class=\"meta\">").Append(enc.Encode(Strings.Web_Repo_DbMissing)).Append("</p></div></body></html>");
            return sb.ToString();
        }

        sb.Append("<form method=\"get\" action=\"/repo\">");
        sb.Append("<input class=\"q\" type=\"text\" name=\"q\" value=\"").Append(enc.Encode(query)).Append("\" placeholder=\"")
          .Append(enc.Encode(Strings.Web_Repo_SearchPlaceholder)).Append("\"> ");
        sb.Append("<button type=\"submit\">").Append(enc.Encode(Strings.Web_Lib_Search)).Append("</button>");
        sb.Append("</form>");

        var summary = Strings.Format(nameof(Strings.Web_Repo_SummaryFormat), result.TotalCount, result.Page, result.TotalPages);
        sb.Append("<div class=\"meta\">").Append(enc.Encode(summary)).Append("</div>");

        if (result.Items.Count == 0)
        {
            sb.Append("<p class=\"meta\">").Append(enc.Encode(Strings.Web_Repo_Empty)).Append("</p>");
        }
        else
        {
            sb.Append("<ul>");
            foreach (var item in result.Items)
            {
                sb.Append("<li>");
                sb.Append("<div class=\"name\">").Append(enc.Encode(item.DisplayName)).Append("</div>");
                sb.Append("<div class=\"sub\">")
                  .Append(enc.Encode(item.PackageId))
                  .Append(" · v").Append(enc.Encode(item.Version))
                  .Append(" · ").Append(enc.Encode(item.Architecture))
                  .Append(" · ").Append(enc.Encode(FormatBytes(item.Bytes)))
                  .Append("</div>");
                if (!string.IsNullOrWhiteSpace(item.Description))
                    sb.Append("<div class=\"sub\">").Append(enc.Encode(item.Description)).Append("</div>");
                sb.Append("<a class=\"btn\" href=\"/repo/debs/").Append(item.RowId.ToString(CultureInfo.InvariantCulture)).Append(".deb\">")
                  .Append(enc.Encode(Strings.Web_Repo_DownloadDeb)).Append("</a>");
                sb.Append("</li>");
            }
            sb.Append("</ul>");
        }

        sb.Append("<div class=\"pager\">");
        if (result.Page > 1)
            sb.Append("<a class=\"btn-alt\" href=\"/repo?q=").Append(Uri.EscapeDataString(query)).Append("&page=").Append((result.Page - 1).ToString(CultureInfo.InvariantCulture)).Append("\">").Append(enc.Encode(Strings.Web_Lib_Prev)).Append("</a>");
        else
            sb.Append("<span></span>");
        if (result.Page < result.TotalPages)
            sb.Append("<a class=\"btn-alt\" href=\"/repo?q=").Append(Uri.EscapeDataString(query)).Append("&page=").Append((result.Page + 1).ToString(CultureInfo.InvariantCulture)).Append("\">").Append(enc.Encode(Strings.Web_Lib_Next)).Append("</a>");
        sb.Append("</div></div></body></html>");

        return sb.ToString();
    }

    internal static bool TryMatchETag(HttpContext ctx, string etag)
    {
        var headers = ctx.Request.Headers.IfNoneMatch;
        if (headers.Count == 0 || string.IsNullOrWhiteSpace(etag))
            return false;

        var target = StripWeakPrefix(etag.Trim());
        for (var h = 0; h < headers.Count; h++)
        {
            var raw = headers[h];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var span = raw.AsSpan();
            var start = 0;
            var inQuotes = false;
            for (var i = 0; i <= span.Length; i++)
            {
                if (i < span.Length && span[i] == '"' && (i == 0 || span[i - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (i == span.Length || (!inQuotes && span[i] == ','))
                {
                    var token = span[start..i].Trim();
                    start = i + 1;
                    if (token.IsEmpty)
                        continue;
                    if (token.Equals("*", StringComparison.Ordinal))
                        return true;
                    if (StripWeakPrefix(token).Equals(target, StringComparison.Ordinal))
                        return true;
                }
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripWeakPrefix(ReadOnlySpan<char> tag)
        => tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..].TrimStart() : tag;

    private static string FormatBytes(long bytes)
        => IdeviceShared.ByteSizeFormatter.FormatUpToMb(bytes);
}

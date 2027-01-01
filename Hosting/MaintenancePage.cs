using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Wnginx;

internal sealed record MaintenanceNotice(string Message, DateTimeOffset Start, DateTimeOffset End, string Reason);

internal static class MaintenancePage
{
    private const string Message = "应用维护中，暂停服务";

    public static async Task ServeAsync(HttpContext context, string title, RouteMaintenance window,
        DateTimeOffset now, bool page)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        response.Headers.RetryAfter = Math.Ceiling((window.End - now).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        response.ContentType = page ? "text/html; charset=utf-8" : "application/json; charset=utf-8";
        var body = page ? Encoding.UTF8.GetBytes(Render(title, window)) :
            JsonSerializer.SerializeToUtf8Bytes(new MaintenanceNotice(Message, window.Start, window.End, window.Reason),
                AppJson.Default.MaintenanceNotice);
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static string Time(DateTimeOffset instant)
    {
        var local = instant.ToLocalTime();
        return FormattableString.Invariant(
            $"""<time datetime="{local:O}">{local:yyyy-MM-dd HH:mm:ss} <small>UTC{local:zzz}</small></time>""");
    }

    private static string Render(string title, RouteMaintenance window) => $$"""
        <!doctype html>
        <html lang="zh-CN"><head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{Message}} · {{WebUtility.HtmlEncode(title)}}</title>
        <style>
        * { box-sizing: border-box }
        body { margin: 0; padding: 24px 16px; min-height: 100vh; min-height: 100dvh; display: grid;
          grid-template-columns: minmax(0,1fr); place-items: center; background: #f5f7f8; color: #162e30;
          font: 16px/1.6 "Segoe UI","Microsoft YaHei UI",sans-serif }
        main { width: min(100%,660px); background: white; padding: clamp(20px,5vw,40px);
          border: 1px solid #dfe6e8; border-radius: 18px; overflow-wrap: anywhere }
        header,nav,.range { display: flex; align-items: center; gap: 12px }
        header { color: #53686c; font-weight: 600 }
        svg { flex: none; color: #89500e; background: #fff1d6; border-radius: 12px; padding: 10px }
        h1 { font-size: clamp(21px,5vw,30px); line-height: 1.4; margin: 20px 0 26px }
        dl { margin: 0 }
        dt,small { color: #607278; font-size: 14px }
        dd { margin: 5px 0 20px; white-space: pre-wrap }
        .range { flex-wrap: wrap; white-space: normal; gap: 4px 12px; font-variant-numeric: tabular-nums }
        time { font-weight: 600 }
        small { font-weight: 400; font-size: 12px }
        nav { margin-top: 28px; padding-top: 22px; border-top: 1px solid #e6eded; gap: 22px; flex-wrap: wrap }
        a { color: #11695c; font-size: 14px; font-weight: 600; text-decoration: none }
        a:first-child { background: #11695c; color: white; padding: 10px 18px; border-radius: 9px }
        a:hover { text-decoration: underline }
        @media (max-width: 620px) { .range { align-items: flex-start; flex-direction: column } }
        </style></head><body>
        <main>
          <header><svg width="46" height="46" viewBox="0 0 24 24" fill="none" stroke="currentColor"
            stroke-width="2" stroke-linecap="round" aria-hidden="true"><circle cx="12" cy="12" r="9.5"/>
            <path d="M9.5 9v6m5-6v6"/></svg>{{WebUtility.HtmlEncode(title)}}</header>
          <h1>{{Message}}</h1>
          <dl>
            <dt>维护时间</dt>
            <dd class="range">{{Time(window.Start)}}<small>至</small>{{Time(window.End)}}</dd>
            <dt>维护原因</dt>
            <dd>{{WebUtility.HtmlEncode(window.Reason)}}</dd>
          </dl>
          <nav><a href="">重新访问</a><a href="/_wnginx/">返回应用中心</a></nav>
        </main></body></html>
        """;
}

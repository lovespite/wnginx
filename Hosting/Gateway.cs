using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Forwarder;

namespace Wnginx;

internal sealed class Gateway(Services services, ProcessManager processes, IHttpForwarder forwarder,
    TrafficStore traffic, NoticeStore notices, News news) : IDisposable
{
    private readonly Dashboard _dashboard = new(services, traffic, notices, news);
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private static readonly ForwarderRequestConfig Options = new() { ActivityTimeout = TimeSpan.FromMinutes(5) };

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        int query = target.IndexOf('?');
        var raw = query < 0 ? target : target[..query];
        var path = request.Path.Value ?? "";
        if (!ValidPath(raw) || !path.StartsWith('/') || path.Any(char.IsControl) || target.Contains('#'))
        {
            response.StatusCode = 400;
            return;
        }

        var routes = services.Routes;
        // Previously saved root mounts retain their old entry point. The dedicated
        // dashboard URL remains available even when such a mount is active.
        if (Dashboard.IsReserved(path) || (path == "/" && !routes.Any(m => m.Depth == 0 && m.Enabled)))
        {
            await _dashboard.ServeAsync(context, path);
            return;
        }
        foreach (var mount in routes)
        {
            if (!mount.Matches(path)) continue;
            var config = mount.Config;
            if (!mount.Enabled || (config.Managed && processes.Status(config.Id).State != "running"))
            {
                response.StatusCode = 503;
                return;
            }
            var exact = mount.Depth > 0 && path == config.Prefix;
            if (exact && !config.Redirect && (config.Kind == "static" || config.RedirectSlash))
            {
                response.Redirect(config.Prefix + "/" + request.QueryString.ToUriComponent(),
                    permanent: true, preserveMethod: true);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                if (config.Kind == "static")
                {
                    var suffix = mount.Depth == 0 ? request.Path : new PathString(path[config.Prefix.Length..]);
                    await StaticSite.ServeAsync(context, config.Entry, suffix, config.Spa);
                }
                else
                {
                    // Match on Kestrel's decoded path, then slice the original target by segment.
                    // This preserves query order, '+' and escapes such as %23 and %3F.
                    var upstreamTarget = target;
                    var strip = config.Redirect || config.StripPrefix;
                    if (strip && exact)
                        upstreamTarget = "/" + request.QueryString.ToUriComponent();
                    else if (strip && mount.Depth > 0)
                    {
                        int offset = 0;
                        for (int i = 0; i < mount.Depth; ++i)
                        {
                            offset = raw.IndexOf('/', offset + 1);
                            if (offset < 0) { response.StatusCode = 400; return; }
                        }
                        upstreamTarget = target[offset..];
                    }
                    if (config.Redirect)
                    {
                        // Use the actual local interface, not a client-supplied Host or forwarded header.
                        // A LAN client must never be redirected to its own localhost.
                        var local = context.Connection.LocalIpAddress!;
                        var host = IPAddress.IsLoopback(local) &&
                            request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                            ? "localhost" : local.ToString();
                        response.Headers.CacheControl = "no-store";
                        response.Redirect($"http://{host}:{config.Port}{upstreamTarget}",
                            permanent: false, preserveMethod: true);
                        if (IsPageView(request, config.Prefix)) traffic.Visit(config.Id);
                        return;
                    }
                    var transformer = new ProxyTransform(mount, upstreamTarget);
                    var error = await forwarder.SendAsync(context, mount.Destination, _client, Options, transformer,
                        context.RequestAborted);
                    if (error != ForwarderError.None)
                    {
                        processes.Log(config.Id, $"转发失败 {error}");
                        return;
                    }
                }
                if ((response.StatusCode is >= 200 and < 300 or 304) && IsPageView(request, config.Prefix))
                    traffic.Visit(config.Id);
            }
            finally
            {
                processes.Log(config.Id, $"{request.Method} {raw} → {response.StatusCode} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)");
            }
            return;
        }
        response.StatusCode = 404;
    }

    // Page views are distinct from raw request volume. Avoid inflating a visit with
    // favicon, API, script, prefetch or thumbnail requests from the same page.
    private static bool IsPageView(HttpRequest request, string prefix)
    {
        if (!HttpMethods.IsGet(request.Method) ||
            request.Headers["Sec-Purpose"].ToString().Contains("prefetch", StringComparison.OrdinalIgnoreCase) ||
            request.Headers["Purpose"] == "prefetch") return false;
        if (request.Headers.TryGetValue("Sec-Fetch-Dest", out var destination))
            return destination == "document";
        if (request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) && mode != "navigate") return false;
        var path = request.Path.Value!;
        return path == prefix || path == prefix + "/" ||
            request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    // Reject path syntax that different layers might interpret differently.
    // Kestrel may already have removed dot segments from Request.Path.
    private static bool ValidPath(string raw)
    {
        if (!raw.StartsWith('/') || raw.Contains("//") || raw.Contains('\\')) return false;
        foreach (var part in raw.Split('/'))
        {
            int dots = 0;
            for (int i = 0; i < part.Length; ++i)
            {
                char ch = part[i];
                if (ch == '%')
                {
                    if (i + 2 >= part.Length || !Uri.IsHexDigit(part[i + 1]) || !Uri.IsHexDigit(part[i + 2])) return false;
                    ch = (char)(Uri.FromHex(part[i + 1]) * 16 + Uri.FromHex(part[i + 2]));
                    i += 2;
                    if (ch is '/' or '\\' or '\0') return false;
                }
                dots = ch == '.' && dots >= 0 ? dots + 1 : -1;
            }
            if (dots is 1 or 2) return false;
        }
        return true;
    }

    public void Dispose() => _client.Dispose();
}

internal sealed class ProxyTransform(Mount mount, string target) : HttpTransformer
{
    public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage proxy,
        string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(context, proxy, destinationPrefix, cancellationToken);
        proxy.RequestUri = new Uri(destinationPrefix + target, UriKind.Absolute);
        var headers = proxy.Headers;
        headers.Host = null;
        headers.Remove("Forwarded");
        headers.Remove("X-Real-IP");
        foreach (string key in headers.Select(p => p.Key).Where(k =>
            k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase)).ToArray())
            headers.Remove(key);
        if (context.Connection.RemoteIpAddress is { } ip)
            headers.TryAddWithoutValidation("X-Forwarded-For", ip.ToString());
        headers.TryAddWithoutValidation("X-Forwarded-Host", context.Request.Host.Value);
        headers.TryAddWithoutValidation("X-Forwarded-Proto", context.Request.Scheme);
        if (mount.Config.StripPrefix && mount.Depth > 0)
            headers.TryAddWithoutValidation("X-Forwarded-Prefix", mount.Config.Prefix);
    }

    public override async ValueTask<bool> TransformResponseAsync(HttpContext context, HttpResponseMessage? upstream,
        CancellationToken cancellationToken)
    {
        var relay = await base.TransformResponseAsync(context, upstream, cancellationToken);
        var headers = context.Response.Headers;
        if (mount.Config.RewriteLocation && headers.Location.Count == 1 &&
            headers.Location[0] is { Length: > 0 } location)
        {
            // An absolute URL back to this backend has no meaning on a remote browser.
            // Never rewrite third-party URLs, network-path references or a relative "next".
            if (!location.StartsWith('/'))
            {
                if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
                    !uri.IsLoopback || uri.Port != mount.Config.Port || uri.UserInfo.Length > 0) return relay;
                location = uri.PathAndQuery + uri.Fragment;
            }
            if (location.StartsWith("//") || location.Contains('\\')) return relay;
            var path = location.Split('?', '#')[0];
            if (mount.Config.StripPrefix && !mount.Matches(path)) location = mount.Config.Prefix + location;
            headers.Location = location;
        }
        return relay;
    }
}

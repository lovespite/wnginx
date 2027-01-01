using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Forwarder;

namespace Wnginx;

internal sealed class Gateway(Services services, ProcessManager processes, IHttpForwarder forwarder,
    TrafficStore traffic, NoticeStore notices, News news, DashboardAuth auth) : IDisposable
{
    private readonly Dashboard _dashboard = new(services, traffic, notices, news, auth);
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        // HttpClient otherwise restricts request header values to ASCII.
        // Only opt in the configured identity header, never other app headers.
        RequestHeaderEncodingSelector = static (key, message) =>
            message.Options.TryGetValue(ProxyTransform.IdentityHeader, out var name) &&
            key.Equals(name, StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8 : null,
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

        // Consume only Wnginx credentials. An explicit bad or ambiguous key must
        // never fall back to a browser session or reach an anonymous upstream.
        StoredApiKey? apiKey = null;
        var bearer = ApiCredential(request.Headers.Authorization, bearer: true);
        var alternate = ApiCredential(request.Headers["X-API-Key"], bearer: false);
        if ((bearer ?? alternate) is { } credential)
        {
            response.Headers.CacheControl = "no-store";
            if ((bearer != null && alternate != null) || services.LookupApiKey(credential) is not { } stored)
            {
                response.StatusCode = 401;
                return;
            }
            request.Headers.Remove(bearer != null ? "Authorization" : "X-API-Key");
            apiKey = stored;
        }

        var routes = services.Routes;
        // Previously saved root mounts retain their old entry point. The dedicated
        // dashboard URL remains available even when such a mount is active.
        if (Dashboard.IsReserved(path) || (path == "/" && !routes.Any(m => m.Depth == 0 && m.Enabled)))
        {
            if (apiKey != null) { response.StatusCode = 403; return; }
            await _dashboard.ServeAsync(context, path);
            return;
        }
        foreach (var mount in routes)
        {
            if (!mount.Matches(path)) continue;
            var config = mount.Config;
            if (apiKey != null && !apiKey.Allows(config, path))
            {
                response.StatusCode = 403;
                return;
            }
            // Check the winning route before any login, slash or direct-port redirect.
            // Evaluate on each request so both time boundaries work without a timer.
            if (config.Maintenance is { } maintenance)
            {
                var now = DateTimeOffset.UtcNow;
                if (maintenance.IsActive(now))
                {
                    // HEAD describes the same representation as GET. A form POST
                    // can also be a browser navigation rather than an API call.
                    var page = apiKey == null && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                        ? WantsPage(request, config.Prefix, navigation: true)
                        : request.Headers["Sec-Fetch-Dest"] == "document");
                    await MaintenancePage.ServeAsync(context, config.DisplayTitle, maintenance, now, page);
                    return;
                }
            }
            if (!mount.Enabled || (config.Managed && processes.Status(config.Id).State != "running"))
            {
                response.StatusCode = 503;
                return;
            }
            var exact = mount.Depth > 0 && path == config.Prefix;
            var addSlash = exact && !config.Redirect && (config.Kind == "static" || config.RedirectSlash);
            string? identityHeaderValue = null;
            var showIdentityQuery = false;
            if (config.RequireIdentity)
            {
                response.Headers.CacheControl = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                var page = apiKey == null && IsPageView(request, config.Prefix, navigation: true);
                // '/' cannot occur in a dashboard account name. Never let an
                // application credential impersonate the browser's signed-in user.
                var name = apiKey == null ? auth.User(request) : "api-key/" + apiKey.Info.Id;
                if (name == null)
                {
                    if (page) response.Redirect("/_wnginx/?login=" + Uri.EscapeDataString(target));
                    else response.StatusCode = 401;
                    return;
                }
                var value = config.IdentityEncoding == "base64"
                    ? Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) : name;
                if (config.IdentityTransport == "header") identityHeaderValue = value;
                else
                {
                    var identityQuery = IdentityQuery(request.QueryString, config.IdentityParam, value);
                    // Direct-port redirects already have a final Location below.
                    showIdentityQuery = !config.Redirect && page && request.QueryString.Value != identityQuery;
                    request.QueryString = new QueryString(identityQuery);
                    target = raw + identityQuery;
                }
            }
            if (addSlash || showIdentityQuery)
            {
                response.Redirect((addSlash ? config.Prefix + "/" : raw) + request.QueryString.ToUriComponent(),
                    permanent: !config.RequireIdentity, preserveMethod: true);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                if (config.Kind == "static")
                {
                    var suffix = mount.Depth == 0 ? request.Path : new PathString(path[config.Prefix.Length..]);
                    await StaticSite.ServeAsync(context, config.Entry, suffix, config.Spa, config.DirectoryBrowsing,
                        preferHtm: config.PreferHtm);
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
                    var transformer = new ProxyTransform(mount, upstreamTarget, identityHeaderValue, apiKey != null);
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

    // null means an unrelated header, "" means multiple credentials. A proxy
    // may have combined duplicate header fields into a comma-separated list.
    private static string? ApiCredential(StringValues values, bool bearer)
    {
        foreach (var value in values)
        {
            if (value == null || !value.Contains(StoredApiKey.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var part in value.Split(','))
            {
                var token = part.AsSpan().Trim();
                if (bearer)
                {
                    if (token.Length <= 7 || token[6] is not (' ' or '\t') ||
                        !token[..6].Equals("Bearer", StringComparison.OrdinalIgnoreCase)) continue;
                    token = token[7..].TrimStart();
                }
                if (token.StartsWith(StoredApiKey.Prefix, StringComparison.OrdinalIgnoreCase))
                    return values.Count == 1 && part.Length == value.Length ? token.ToString() : "";
            }
        }
        return null;
    }

    // Replace all supplied copies, including encoded names, but leave every
    // unrelated query component in its original order and byte representation.
    private static string IdentityQuery(QueryString query, string parameter, string value)
    {
        var result = new StringBuilder("?");
        if (query.Value is { Length: > 1 } raw)
        {
            foreach (var pair in raw[1..].Split('&'))
            {
                var separator = pair.IndexOf('=');
                var key = WebUtility.UrlDecode(separator < 0 ? pair : pair[..separator]);
                if (!string.Equals(key, parameter, StringComparison.OrdinalIgnoreCase))
                    result.Append(pair).Append('&');
            }
        }
        return result.Append(parameter).Append('=').Append(Uri.EscapeDataString(value)).ToString();
    }

    // Page views are distinct from raw request volume. Avoid inflating a visit with
    // favicon, API, script, prefetch or thumbnail requests from the same page.
    private static bool IsPageView(HttpRequest request, string prefix, bool navigation = false) =>
        HttpMethods.IsGet(request.Method) && WantsPage(request, prefix, navigation);

    private static bool WantsPage(HttpRequest request, string prefix, bool navigation)
    {
        if (request.Headers["Sec-Purpose"].ToString().Contains("prefetch", StringComparison.OrdinalIgnoreCase) ||
            request.Headers["Purpose"] == "prefetch") return false;
        if (request.Headers.TryGetValue("Sec-Fetch-Dest", out var destination))
            return destination == "document";
        if (request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode))
        {
            if (mode != "navigate") return false;
            if (navigation) return true;
        }
        var html = request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
        // A bare entry GET is counted for traffic statistics, but an explicit
        // non-HTML client must receive 401 instead of a login page.
        if (navigation && request.Headers.Accept.Count > 0) return html;
        var path = request.Path.Value!;
        return path == prefix || path == prefix + "/" || html;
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

internal sealed class ProxyTransform(Mount mount, string target, string? identityHeaderValue, bool usingApiKey) : HttpTransformer
{
    public static readonly HttpRequestOptionsKey<string> IdentityHeader = new("Wnginx.IdentityHeader");

    public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage proxy,
        string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(context, proxy, destinationPrefix, cancellationToken);
        proxy.RequestUri = new Uri(destinationPrefix + target, UriKind.Absolute);
        var headers = proxy.Headers;
        // A gateway cookie must not be forwarded to any upstream, including
        // public mounts. Keep the app's own cookies intact.
        if (headers.TryGetValues("Cookie", out var cookies))
        {
            var parts = cookies.SelectMany(value => value.Split(';', StringSplitOptions.TrimEntries)).ToArray();
            var kept = parts.Where(p => !p.StartsWith(IdentitySessions.CookiePrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (kept.Length != parts.Length)
            {
                headers.Remove("Cookie");
                if (kept.Length != 0) headers.TryAddWithoutValidation("Cookie", string.Join("; ", kept));
            }
        }
        headers.Host = null;
        headers.Remove("Forwarded");
        headers.Remove("X-Real-IP");
        // CGI-style backends may map both X-User and X_User to HTTP_X_USER.
        var identityKey = identityHeaderValue == null ? null : mount.Config.IdentityParam.Replace('_', '-');
        foreach (string key in headers.Select(p => p.Key).Where(k =>
            k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
            (identityKey != null && k.Replace('_', '-').Equals(identityKey, StringComparison.OrdinalIgnoreCase))).ToArray())
            headers.Remove(key);
        if (context.Connection.RemoteIpAddress is { } ip)
            headers.TryAddWithoutValidation("X-Forwarded-For", ip.ToString());
        headers.TryAddWithoutValidation("X-Forwarded-Host", context.Request.Host.Value);
        headers.TryAddWithoutValidation("X-Forwarded-Proto", context.Request.Scheme);
        if (mount.Config.StripPrefix && mount.Depth > 0)
            headers.TryAddWithoutValidation("X-Forwarded-Prefix", mount.Config.Prefix);
        if (identityHeaderValue != null)
        {
            var name = mount.Config.IdentityParam;
            headers.Add(name, identityHeaderValue);
            proxy.Options.Set(IdentityHeader, name);
        }
    }

    public override async ValueTask<bool> TransformResponseAsync(HttpContext context, HttpResponseMessage? upstream,
        CancellationToken cancellationToken)
    {
        var relay = await base.TransformResponseAsync(context, upstream, cancellationToken);
        var headers = context.Response.Headers;
        if (mount.Config.RequireIdentity || usingApiKey)
        {
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
        }
        if (headers.SetCookie.Count > 0)
            headers.SetCookie = headers.SetCookie.Where(value => value != null &&
                !value.TrimStart().StartsWith(IdentitySessions.CookiePrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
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

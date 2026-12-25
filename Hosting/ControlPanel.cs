using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace Wnginx;

internal sealed class ControlPanel(Settings settings, Services services, LoginTask login, byte[] credential,
    NoticeStore notices, News news, bool allowRemoteAdmin)
{
    private static readonly Dictionary<string, WebAsset> Assets = new(StringComparer.Ordinal)
    {
        ["/"] = new("Panel/index.html", "text/html; charset=utf-8"),
        ["/news-preview.html"] = new("Panel/news-preview.html", "text/html; charset=utf-8"),
        ["/app.css"] = new("Panel/app.css", "text/css; charset=utf-8"),
        ["/app.js"] = new("Panel/app.js", "text/javascript; charset=utf-8")
    };

    public static byte[] LoadCredential(string directory, bool reset, bool background)
    {
        var path = Path.Join(directory, "admin.sha256");
        if (reset || !File.Exists(path))
        {
            if (background) throw new InvalidOperationException("首次启动需要在终端设置管理凭证。");
            var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(18));
            var digest = SHA256.HashData(Encoding.ASCII.GetBytes("admin:" + password));
            File.WriteAllBytes(path, digest);
            Console.WriteLine($"Basic Auth   admin / {password}");
            Console.WriteLine("请保存随机密码，仅此次显示。停止程序后可使用 --reset-password 重置。");
            return digest;
        }
        var saved = File.ReadAllBytes(path);
        if (saved.Length != 32) throw new InvalidDataException("凭证文件损坏，请使用 --reset-password。");
        return saved;
    }

    private bool Authenticate(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var auth) ||
            !auth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) || auth.Parameter is not { Length: <= 256 } value)
            return false;
        Span<byte> decoded = stackalloc byte[192];
        return Convert.TryFromBase64String(value, decoded, out var count) &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(decoded[..count]), credential);
    }

    private bool AllowsConnection(HttpContext context)
    {
        var host = context.Request.Host;
        if ((host.Port ?? 80) != settings.AdminPort || context.Connection.RemoteIpAddress is not { } remote)
            return false;
        if (IPAddress.IsLoopback(remote) && host.Host is "127.0.0.1" or "localhost")
            return true;
        // Remote access accepts only the address that received this connection, never an arbitrary Host.
        return allowRemoteAdmin && host.Host == context.Connection.LocalIpAddress?.ToString();
    }

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (!AllowsConnection(context))
        {
            response.StatusCode = 403;
            return;
        }
        if (!Authenticate(request))
        {
            response.StatusCode = 401;
            response.Headers.WWWAuthenticate = "Basic realm=\"Wnginx\", charset=\"UTF-8\"";
            return;
        }
        var path = request.Path.Value ?? "";
        if (path.StartsWith(CardImages.Prefix, StringComparison.Ordinal))
        {
            await services.ServeImageAsync(context, path, includeStopped: true);
            return;
        }
        if (path.StartsWith("/_wnginx/art/", StringComparison.Ordinal))
        {
            await Dashboard.ServePresetAsync(context, path);
            return;
        }
        if (Assets.TryGetValue(path, out var asset))
        {
            if (path == "/news-preview.html")
            {
                // Only this static wrapper can host the sandboxed draft. Resolve its assets on the gateway.
                var host = settings.Address;
                if (host == "0.0.0.0" && context.Connection.LocalIpAddress is { } local)
                    host = IPAddress.IsLoopback(local) ? "127.0.0.1" : local.ToString();
                response.Headers.ContentSecurityPolicy = $"{News.ContentPolicy}; frame-src 'self'; frame-ancestors 'self'; " +
                    $"base-uri about: http://{host}:{settings.Port}{News.Prefix}";
            }
            await asset.ServeAsync(context);
            return;
        }

        try
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
                // One byte of HTML can take six bytes when JSON-escaped.
                feature.MaxRequestBodySize = path is "/api/news/upload" or "/api/news/edit"
                    ? 6 * News.MaxBytes + 4096 : 1536 * 1024;
            await ApiAsync(context, path);
        }
        catch (Exception e) when (!response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            response.StatusCode = e switch
            {
                KeyNotFoundException => 404,
                BadHttpRequestException bad => bad.StatusCode,
                JsonException or ArgumentException => 400,
                InvalidOperationException => 409,
                _ => 500
            };
            await response.WriteAsJsonAsync(new ApiError(e.Message, e is ApplyException), AppJson.Default.ApiError,
                null, context.RequestAborted);
        }
    }

    private async Task ApiAsync(HttpContext context, string path)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        string[] parts = path.Split('/');
        var isAction = parts is ["", "api", "services", _, _];
        var notice = path switch
        {
            "/api/notice" => notices.Fixed,
            "/api/notice/popup" => notices.Popup,
            _ => null
        };
        if (HttpMethods.IsGet(request.Method))
        {
            if (path == "/api/state")
                await response.WriteAsJsonAsync(new PanelState(settings.Listen, allowRemoteAdmin, login.Enabled, services.Views()),
                    AppJson.Default.PanelState, null, ct);
            else if (notice != null)
                await response.WriteAsJsonAsync(notice.Current, AppJson.Default.Notice, null, ct);
            else if (path == "/api/news")
            {
                if (request.Query.TryGetValue("name", out var name))
                {
                    if (name.Count != 1) throw new ArgumentException("请选择一个新闻文件。");
                    await response.WriteAsJsonAsync(news.Read(name.ToString()), AppJson.Default.NewsPage, null, ct);
                }
                else await response.WriteAsJsonAsync(news.Listing(), AppJson.Default.NewsListing, null, ct);
            }
            else if (isAction && parts[4] == "logs")
                await response.WriteAsJsonAsync(services.Logs(parts[3]), AppJson.Default.LogView, null, ct);
            else response.StatusCode = 404;
            return;
        }
        if (!HttpMethods.IsPost(request.Method)) { response.StatusCode = 405; return; }
        // Basic credentials are ambient in browsers. Do not allow cross-origin forms or CORS preflights.
        if (request.Headers["X-Wnginx"] != "1" || !request.HasJsonContentType() ||
            (request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://{request.Host}"))
        {
            response.StatusCode = 403;
            return;
        }
        if (path == "/api/services") services.Save(await ReadAsync(request, AppJson.Default.ServiceConfig));
        else if (path is "/api/news/upload" or "/api/news/edit")
            news.Save(await ReadAsync(request, AppJson.Default.NewsPage), upload: path == "/api/news/upload");
        else if (path == "/api/news/delete")
            news.Delete((await ReadAsync(request, AppJson.Default.NewsDelete)).Name);
        else if (notice != null)
        {
            var saved = notice.Save(await ReadAsync(request, AppJson.Default.Notice));
            await response.WriteAsJsonAsync(saved, AppJson.Default.Notice, null, ct);
            return;
        }
        else if (path == "/api/login-task") login.Set((await ReadAsync(request, AppJson.Default.TaskChange)).Enabled);
        else if (isAction) services.Execute(parts[3], parts[4]);
        else { response.StatusCode = 404; return; }
        response.ContentType = "application/json";
        await response.WriteAsync("""{"ok":true}""", ct);
    }

    private static async Task<T> ReadAsync<T>(HttpRequest request, JsonTypeInfo<T> type) =>
        await JsonSerializer.DeserializeAsync(request.Body, type, request.HttpContext.RequestAborted)
            ?? throw new ArgumentException("请求不能为空。");
}

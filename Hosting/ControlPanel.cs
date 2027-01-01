using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace Wnginx;

internal sealed class ControlPanel(Settings settings, Services services, LoginTask login, byte[] credential,
    NoticeStore notices, News news, bool allowRemoteAdmin, SelfUpdate update)
{
    private static readonly Dictionary<string, WebAsset> Assets = new(StringComparer.Ordinal)
    {
        ["/"] = new("Panel/index.html", "text/html; charset=utf-8"),
        ["/news-preview.html"] = new("Panel/news-preview.html", "text/html; charset=utf-8"),
        ["/app.css"] = new("Panel/app.css", "text/css; charset=utf-8"),
        ["/app.js"] = new("Panel/app.js", "text/javascript; charset=utf-8"),
        ["/_wnginx/credentials.js"] = new("Dashboard/credentials.js", "text/javascript; charset=utf-8"),
        ["/_wnginx/vendor/forge.min.js"] = new("Dashboard/vendor/forge.min.js", "text/javascript; charset=utf-8")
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

    // Remote administration is already opt-in. For upgrades also restrict the
    // direct socket peer to loopback, private IPv4 or a link-local LAN address.
    private static bool AllowsUpdate(IPAddress remote) =>
        IPAddress.IsLoopback(remote) || remote.GetAddressBytes() is
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];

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
        if (path.StartsWith("/api/update", StringComparison.Ordinal) && !AllowsUpdate(context.Connection.RemoteIpAddress!))
        {
            response.StatusCode = 403;
            return;
        }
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
                feature.MaxRequestBodySize = path switch
                {
                    "/api/packages" or "/api/packages/inspect" or "/api/update/inspect" =>
                        SiteArchive.MaxBytes + 2 * 1024 * 1024,
                    "/api/update/apply" => 4096,
                    "/api/news/upload" or "/api/news/edit" => 6 * News.MaxBytes + 4096,
                    _ when path.StartsWith("/api/services/") && path.EndsWith("/text") =>
                        6 * PackageFiles.MaxTextBytes + 16384,
                    _ => 1536 * 1024
                };
            await ApiAsync(context, path);
        }
        catch (Exception e) when (!response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var cause = e is PackageException failed ? failed.InnerException! : e;
            response.StatusCode = cause switch
            {
                KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException => 404,
                BadHttpRequestException bad => bad.StatusCode,
                LoginFailure loginError => loginError.Status,
                JsonException or ArgumentException or InvalidDataException or EndOfStreamException => 400,
                InvalidOperationException => 409,
                _ => 500
            };
            var source = e is PackageException package ? package.Origin :
                path is "/api/packages" or "/api/packages/inspect" ? "ZIP 上传" : null;
            var message = path == "/api/update/apply" && e is JsonException ? "升级请求无效，请重新验证身份。" : e.Message;
            await response.WriteAsJsonAsync(new ApiError(message, e is ApplyException, source), AppJson.Default.ApiError,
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
            else if (path == "/api/update")
                await response.WriteAsJsonAsync(update.State(), AppJson.Default.UpdateState, null, ct);
            else if (path == "/api/update/key")
            {
                var key = update.IssueKey(request.Query["id"].ToString(), context.Connection.RemoteIpAddress!);
                await response.WriteAsJsonAsync(key, AppJson.Default.LoginKey, null, ct);
            }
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
            else if (isAction && parts[4] == "api-keys")
                await response.WriteAsJsonAsync(services.ListApiKeys(parts[3]), AppJson.Default.ApiKeyInfoArray, null, ct);
            else if (isAction && parts[4] is "files" or "text")
            {
                var relative = request.Query["path"];
                if (relative.Count > 1) throw new ArgumentException("请指定一个包内路径。");
                if (parts[4] == "files")
                    await response.WriteAsJsonAsync(services.ListFiles(parts[3], relative.ToString()), AppJson.Default.PackageDirectory, null, ct);
                else await response.WriteAsJsonAsync(services.Text(parts[3], relative.ToString()), AppJson.Default.PackageText, null, ct);
            }
            else response.StatusCode = 404;
            return;
        }
        if (!HttpMethods.IsPost(request.Method)) { response.StatusCode = 405; return; }
        // Basic credentials are ambient in browsers. Do not allow cross-origin forms or CORS preflights.
        var package = path is "/api/packages" or "/api/packages/inspect" or "/api/update/inspect";
        if (request.Headers["X-Wnginx"] != "1" || (!package && !request.HasJsonContentType()) ||
            (request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://{request.Host}"))
        {
            response.StatusCode = 403;
            return;
        }
        if (path is "/api/update/inspect" or "/api/update/apply") update.RequireDomain();
        if (path == "/api/update/apply")
        {
            var input = await ReadAsync(request, AppJson.Default.UpdateRequest);
            var lifetime = context.RequestServices.GetRequiredService<IHostApplicationLifetime>();
            await update.ApplyAsync(input, services, context.Connection.RemoteIpAddress!, ct);
            // After the helper commits, closing this browser must not cancel the update.
            try
            {
                response.StatusCode = StatusCodes.Status202Accepted;
                await response.WriteAsJsonAsync(new UpdateAccepted(input.Id), AppJson.Default.UpdateAccepted, null, CancellationToken.None);
                await response.CompleteAsync();
            }
            finally { lifetime.StopApplication(); }
            return;
        }
        using var write = update.TryWrite() ?? throw new InvalidOperationException("正在升级，请稍后再试。");
        if (package)
        {
            await PackageAsync(context, path);
            return;
        }
        if (isAction && parts[4] == "text")
        {
            var edit = await ReadAsync(request, AppJson.Default.PackageText);
            await response.WriteAsJsonAsync(services.Text(parts[3], edit.Path, edit), AppJson.Default.PackageText, null, ct);
            return;
        }
        if (isAction && parts[4] == "api-keys")
        {
            var input = await ReadAsync(request, AppJson.Default.ApiKeyRequest);
            await response.WriteAsJsonAsync(services.IssueApiKey(parts[3], input), AppJson.Default.IssuedApiKey, null, ct);
            return;
        }
        if (parts is ["", "api", "services", var serviceId, "api-keys", var keyId, "revoke"])
            services.RevokeApiKey(serviceId, keyId);
        else if (isAction && parts[4] == "pause")
            services.SetMaintenance(parts[3], await ReadAsync(request, AppJson.Default.RouteMaintenance));
        else if (isAction && parts[4] == "resume") services.SetMaintenance(parts[3], null);
        else if (path == "/api/services") services.Save(await ReadAsync(request, AppJson.Default.ServiceConfig));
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

    private async Task PackageAsync(HttpContext context, string path)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请使用 multipart/form-data 上传 ZIP 文件。");
        var form = await request.ReadFormAsync(new FormOptions { ValueCountLimit = 4, ValueLengthLimit = 1536 * 1024 }, ct);
        if (form.Files.Count != 1 || form.Files.GetFile("file") is not { } file ||
            !file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择一个 .zip 文件。");
        if (file.Length > SiteArchive.MaxBytes) throw new BadHttpRequestException("ZIP 文件不能超过 50 MiB。", 413);

        bool Flag(string key) => !form.TryGetValue(key, out var value) ? false :
            value.Count == 1 && bool.TryParse(value[0], out bool flag) ? flag :
            throw new ArgumentException($"参数 {key} 需要填写 true 或 false。");

        using var stream = file.OpenReadStream();
        if (path == "/api/update/inspect")
        {
            var inspection = update.Inspect(stream, file.Length, ct);
            await context.Response.WriteAsJsonAsync(inspection, AppJson.Default.UpdateInspection, null, ct);
            return;
        }
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var archive = new SiteArchive(zip);
        var manifest = DeployManifest.Read(archive, settings, services.AvailablePort);
        if (path == "/api/packages/inspect")
        {
            var info = services.Inspect(archive, request.Query["kind"].ToString(), manifest);
            await context.Response.WriteAsJsonAsync(info, AppJson.Default.PackageSuggestion, null, ct);
        }
        else
        {
            ServiceConfig config;
            try { config = PackageConfig(form, manifest?.Config); }
            catch (Exception e) { throw new PackageException("服务配置", e); }
            PackageResult result;
            try { result = services.Deploy(config, archive, Flag("full"), Flag("overwriteData"), ct); }
            catch (Exception e) when (e is not PackageException) { throw new PackageException("网站部署", e); }
            await context.Response.WriteAsJsonAsync(result, AppJson.Default.PackageResult, null, ct);
        }
    }

    private static ServiceConfig PackageConfig(IFormCollection form, ServiceConfig? defaults)
    {
        var field = form["config"];
        if (field.Count == 0 && defaults != null) return defaults;
        if (field.Count != 1) throw new ArgumentException("请提供一份服务配置。");
        var type = AppJson.Default.ServiceConfig;
        if (defaults == null) return JsonSerializer.Deserialize(field.ToString(), type)
            ?? throw new ArgumentException("服务配置不能为空。");

        // Only fill missing properties on creation. Explicit false, empty
        // collections and other edits from the operator must survive the POST.
        if (JsonNode.Parse(field.ToString()) is not JsonObject supplied)
            throw new ArgumentException("服务配置必须是 JSON 对象。");
        if (supplied["id"] == null || JsonNode.DeepEquals(supplied["id"], ""))
        {
            foreach (var (key, value) in JsonSerializer.SerializeToNode(defaults, type)!.AsObject())
                if (!supplied.ContainsKey(key)) supplied.Add(key, value?.DeepClone());
        }
        var config = supplied.Deserialize(type) ?? throw new ArgumentException("服务配置不能为空。");
        if (config.Managed != defaults.Managed)
            throw new ArgumentException("网站类型与 wnginx.deploy.xml 不一致。");
        return config;
    }

    private static async Task<T> ReadAsync<T>(HttpRequest request, JsonTypeInfo<T> type) =>
        await JsonSerializer.DeserializeAsync(request.Body, type, request.HttpContext.RequestAborted)
            ?? throw new ArgumentException("请求不能为空。");
}

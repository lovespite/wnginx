using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wnginx;

// Public projection only. Never serialize the control panel view or a service config here.
internal sealed record AppCard(string Title, string Description, string[] Tags, string Icon, string Illustration,
    string Href, string Mode, string Symbol, string ClickUrl, long Clicks, long Visits, long Heat);

internal sealed record CardImage(byte[] Bytes, string ContentType, string Url)
{
    public static CardImage? Parse(string source, int limitKiB)
    {
        if (!source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        int comma = source.IndexOf(',');
        string type = (comma > 0 ? source[..comma] : "") switch
        {
            "data:image/png;base64" => "image/png",
            "data:image/jpeg;base64" => "image/jpeg",
            "data:image/webp;base64" => "image/webp",
            _ => throw new ArgumentException("卡片图片仅支持 PNG、JPEG 或 WebP 格式。")
        };
        var encoded = source.AsSpan(comma + 1);
        var limit = limitKiB * 1024;
        if (encoded.Length > (limit + 2) / 3 * 4)
            throw new ArgumentException($"卡片图片不能超过 {limitKiB} KiB。");
        var buffer = new byte[encoded.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(encoded, buffer, out var length) || length > limit || length < 12)
            throw new ArgumentException("无效的图片数据。");
        var bytes = buffer.AsSpan(0, length);
        bool matches = type switch
        {
            "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
            _ => bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)
        };
        if (!matches) throw new ArgumentException("图片数据与文件类型不一致。");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new(bytes.ToArray(), type, "/_wnginx/image/" + hash);
    }
}

internal sealed class Dashboard(Services services, ProcessManager processes, TrafficStore traffic, NoticeStore notices)
{
    private const string Base = "/_wnginx";
    public static readonly IReadOnlyDictionary<string, string> Presets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["summit"] = "山峰", ["orbit"] = "星轨", ["wave"] = "海浪",
        ["grid"] = "网格", ["forest"] = "森林", ["dunes"] = "沙丘",
        ["aurora"] = "极光", ["lighthouse"] = "灯塔", ["balloons"] = "热气球",
        ["city"] = "夜城", ["sakura"] = "樱花", ["reef"] = "珊瑚礁"
    };
    private static readonly Dictionary<string, (byte[] Bytes, string Type)> Assets = ReadAssets();
    public static bool IsPreset(string value) => Presets.ContainsKey(value);
    public static bool IsReserved(string path) => path == Base || path.StartsWith(Base + "/", StringComparison.Ordinal);

    private static Dictionary<string, (byte[], string)> ReadAssets()
    {
        var assets = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);
        void Add(string file, string type) =>
            assets[Base + "/" + file] = (WebAssets.Read("Dashboard/" + file), type);
        Add("index.html", "text/html; charset=utf-8");
        Add("dashboard.css", "text/css; charset=utf-8");
        Add("dashboard.js", "text/javascript; charset=utf-8");
        Add("mark.svg", "image/svg+xml");
        foreach (var key in Presets.Keys) Add($"art/{key}.svg", "image/svg+xml");
        return assets;
    }

    private static string DefaultSymbol(string kind) => kind switch
    {
        "node" => "summit", "bun" => "orbit", "python" => "wave", "exe" => "grid", "static" => "forest", _ => "dunes"
    };

    private AppCard ToCard(ServiceConfig c)
    {
        var href = c.Prefix != "/" && (c.Redirect || c.Kind == "static" || c.RedirectSlash)
            ? c.Prefix + "/" : c.Prefix;
        var totals = traffic.Read(c.Id);
        return new(string.IsNullOrWhiteSpace(c.CardTitle) ? c.Name : c.CardTitle.Trim(),
            c.CardDescription.Trim(), c.Tags, c.IconImage?.Url ?? c.CardIcon.Trim(),
            c.IllustrationImage?.Url ?? $"{Base}/art/{c.CardIllustration}.svg",
            href, c.RouteMode, DefaultSymbol(c.Kind), $"{Base}/click/{c.Id}",
            totals.Clicks, totals.Visits, totals.Heat);
    }

    private bool Running(Mount mount) => mount.Enabled &&
        (!mount.Config.Managed || processes.Status(mount.Config.Id).State == "running");

    private AppCard[] List(IPAddress local)
    {
        // Inspect local TCP listeners once per refresh, without sending arbitrary requests
        // to the applications. Direct links need a reachable listener on this interface.
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().ToHashSet();
        bool Available(ServiceConfig c)
        {
            if (c.Kind == "static") return StaticSite.HasIndex(c.Entry);
            var ip = c.Redirect ? local : IPAddress.Loopback;
            return listeners.Contains(new IPEndPoint(ip, c.Port)) ||
                   listeners.Contains(new IPEndPoint(IPAddress.Any, c.Port)) ||
                   listeners.Contains(new IPEndPoint(IPAddress.IPv6Any, c.Port));
        }
        return services.Routes.Where(m => Running(m) && Available(m.Config))
            .Select(m => ToCard(m.Config))
            .OrderByDescending(c => c.Heat).ThenByDescending(c => c.Visits)
            .ThenByDescending(c => c.Clicks).ThenBy(c => c.Href, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static Task ServePresetAsync(HttpContext context, string path)
    {
        if (path.StartsWith(Base + "/art/", StringComparison.Ordinal) && Assets.TryGetValue(path, out var art))
            return WriteAsync(context, art.Bytes, art.Type);
        context.Response.StatusCode = 404;
        return Task.CompletedTask;
    }

    public async Task ServeAsync(HttpContext context, string path)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        const string click = Base + "/click/";
        if (path.StartsWith(click, StringComparison.Ordinal))
        {
            var request = context.Request;
            if (!HttpMethods.IsPost(request.Method))
            {
                response.Headers.Allow = "POST";
                response.StatusCode = 405;
                return;
            }
            if (request.Headers["X-Wnginx-Click"] != "1" ||
                (request.Headers.TryGetValue("Origin", out var origin) && origin != $"http://{request.Host}"))
            {
                response.StatusCode = 403;
                return;
            }
            var id = path[click.Length..];
            if (!services.Routes.Any(m => m.Config.Id == id && Running(m)))
            {
                response.StatusCode = 404;
                return;
            }
            traffic.Click(id);
            response.StatusCode = 204;
            return;
        }
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            response.Headers.Allow = "GET, HEAD";
            response.StatusCode = 405;
            return;
        }
        if (path is "/" or Base or Base + "/") path = Base + "/index.html";
        if (Assets.TryGetValue(path, out var asset))
        {
            await WriteAsync(context, asset.Bytes, asset.Type);
            return;
        }
        if (path == Base + "/apps.json")
        {
            var cards = List(context.Connection.LocalIpAddress!);
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(cards, AppJson.Default.AppCardArray),
                "application/json; charset=utf-8");
            return;
        }
        if (path == Base + "/notice.json")
        {
            var notice = notices.Current;
            if (!notice.Enabled) notice = new Notice(false, "", "");
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(notice, AppJson.Default.Notice),
                "application/json; charset=utf-8");
            return;
        }
        if (path.StartsWith(Base + "/image/", StringComparison.Ordinal))
        {
            foreach (var mount in services.Routes)
            {
                var c = mount.Config;
                var image = c.IconImage?.Url == path ? c.IconImage :
                    c.IllustrationImage?.Url == path ? c.IllustrationImage : null;
                if (image is null || !Running(mount)) continue;
                await WriteAsync(context, image.Bytes, image.ContentType);
                return;
            }
        }
        response.StatusCode = 404;
    }

    private static async Task WriteAsync(HttpContext context, byte[] bytes, string type)
    {
        context.Response.ContentType = type;
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}

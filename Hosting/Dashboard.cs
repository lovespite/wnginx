using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wnginx;

// Public projection only. Never serialize the control panel view or a service config here.
internal sealed record AppCard(string Title, string Description, string[] Tags, string Icon, string Illustration,
    string Href, string Mode, string Symbol, string ClickUrl, long Clicks, long Visits, long Heat, bool RequireIdentity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Paused);

internal sealed class Dashboard(Services services, TrafficStore traffic, NoticeStore notices, News news, DashboardAuth auth)
{
    private const string Base = "/_wnginx";
    public static readonly IReadOnlyDictionary<string, string> Presets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["summit"] = "山峰", ["orbit"] = "星轨", ["wave"] = "海浪",
        ["grid"] = "网格", ["forest"] = "森林", ["dunes"] = "沙丘",
        ["aurora"] = "极光", ["lighthouse"] = "灯塔", ["balloons"] = "热气球",
        ["city"] = "夜城", ["sakura"] = "樱花", ["reef"] = "珊瑚礁"
    };
    private static readonly Dictionary<string, WebAsset> Assets = BuildAssets();
    public static bool IsPreset(string value) => Presets.ContainsKey(value);
    public static bool IsReserved(string path) => path == Base || path.StartsWith(Base + "/", StringComparison.Ordinal);

    private static Dictionary<string, WebAsset> BuildAssets()
    {
        var assets = new Dictionary<string, WebAsset>(StringComparer.Ordinal);
        void Add(string file, string type) =>
            assets[Base + "/" + file] = new("Dashboard/" + file, type);
        Add("index.html", "text/html; charset=utf-8");
        Add("dashboard.css", "text/css; charset=utf-8");
        Add("dashboard.js", "text/javascript; charset=utf-8");
        Add("credentials.js", "text/javascript; charset=utf-8");
        Add("vendor/forge.min.js", "text/javascript; charset=utf-8");
        Add("mark.svg", "image/svg+xml");
        const string guide = "docs/developer-guide.html";
        assets[Base + "/" + guide] = new(guide, "text/html; charset=utf-8", useNonce: true);
        foreach (var key in Presets.Keys) Add($"art/{key}.svg", "image/svg+xml");
        return assets;
    }

    private static string DefaultSymbol(string kind) => kind switch
    {
        "node" => "summit", "bun" => "orbit", "python" => "wave", "exe" => "grid", "static" => "forest", _ => "dunes"
    };

    private AppCard ToCard(ServiceConfig c, bool paused)
    {
        var href = c.Prefix != "/" && (c.Redirect || c.Kind == "static" || c.RedirectSlash)
            ? c.Prefix + "/" : c.Prefix;
        var totals = traffic.Read(c.Id);
        return new(c.DisplayTitle,
            c.CardDescription.Trim(), c.Tags, c.CardIcon.Trim(),
            IsPreset(c.CardIllustration) ? $"{Base}/art/{c.CardIllustration}.svg" : c.CardIllustration,
            href, c.RouteMode, DefaultSymbol(c.Kind), $"{Base}/click/{c.Id}",
            totals.Clicks, totals.Visits, totals.Heat, c.RequireIdentity, paused);
    }

    private AppCard[] List(IPAddress local)
    {
        // Inspect local TCP listeners once per refresh, without sending arbitrary requests
        // to the applications. Direct links need a reachable listener on this interface.
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().ToHashSet();
        bool Available(ServiceConfig c)
        {
            if (c.Kind == "static") return StaticSite.IsAvailable(c.Entry, c.DirectoryBrowsing, c.PreferHtm);
            var ip = c.Redirect ? local : IPAddress.Loopback;
            return listeners.Contains(new IPEndPoint(ip, c.Port)) ||
                   listeners.Contains(new IPEndPoint(IPAddress.Any, c.Port)) ||
                   listeners.Contains(new IPEndPoint(IPAddress.IPv6Any, c.Port));
        }
        // The gateway can still serve the notice while a backend listener or
        // static homepage is temporarily unavailable during maintenance.
        var now = DateTimeOffset.UtcNow;
        return services.Routes.Where(services.Running)
            .Select(m => (m.Config, Paused: m.Config.Maintenance?.IsActive(now) == true))
            .Where(item => item.Paused || Available(item.Config))
            .Select(item => ToCard(item.Config, item.Paused))
            .OrderByDescending(c => c.Heat).ThenByDescending(c => c.Visits)
            .ThenByDescending(c => c.Clicks).ThenBy(c => c.Href, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static Task ServePresetAsync(HttpContext context, string path)
    {
        if (path.StartsWith(Base + "/art/", StringComparison.Ordinal) && Assets.TryGetValue(path, out var art))
            return art.ServeAsync(context);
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
        if (path.StartsWith(Base + "/auth/", StringComparison.Ordinal))
        {
            await auth.HandleAsync(context, path[(Base.Length + "/auth/".Length)..]);
            return;
        }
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
            if (!services.Routes.Any(m => m.Config.Id == id && services.Running(m)))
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
            await asset.ServeAsync(context);
            return;
        }
        if (path == Base + "/apps.json")
        {
            var cards = List(context.Connection.LocalIpAddress!);
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(cards, AppJson.Default.AppCardArray),
                "application/json; charset=utf-8");
            return;
        }
        if (path is Base + "/notice.json" or Base + "/popup.json")
        {
            var notice = path == Base + "/popup.json" ? notices.Popup.Current : notices.Fixed.Current;
            if (!notice.Enabled) notice = new Notice(false, "", "");
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(notice, AppJson.Default.Notice),
                "application/json; charset=utf-8");
            return;
        }
        if (path == Base + "/news.json")
        {
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(news.List(), AppJson.Default.NewsLinkArray),
                "application/json; charset=utf-8");
            return;
        }
        if (path.StartsWith(News.Prefix, StringComparison.Ordinal))
        {
            await news.ServeAsync(context, path[News.Prefix.Length..]);
            return;
        }
        if (path.StartsWith(CardImages.Prefix, StringComparison.Ordinal))
        {
            await services.ServeImageAsync(context, path, includeStopped: false);
            return;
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

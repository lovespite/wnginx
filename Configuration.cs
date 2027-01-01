using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Wnginx;

internal sealed record ServiceConfig
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "static";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Packaged { get; init; }
    // An incremental update can change the root index extension while retaining both files.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreferHtm { get; init; }
    public string Entry { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string[] Arguments { get; init; } = [];
    public Dictionary<string, string> Environment { get; init; } = [];
    public int Port { get; init; }
    public bool AutoStart { get; init; } = true;
    public string Prefix { get; init; } = "";
    public string RouteMode { get; init; } = "path";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouteMaintenance? Maintenance { get; init; }
    public string CardTitle { get; init; } = "";
    public string CardDescription { get; init; } = "";
    public string[] Tags
    {
        get;
        init
        {
            if (value is null) throw new ArgumentException("标签必须是字符串数组。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var item in value)
            {
                if (item is null || item.Any(char.IsControl))
                    throw new ArgumentException("标签需要使用文字，不能包含换行或控制字符。");
                var tag = item.Trim();
                if (tag.Length == 0 || !names.Add(tag)) continue;
                if (tag.Length > 32 || result.Count >= 24)
                    throw new ArgumentException("每个服务最多 24 个标签，每个标签最多 32 个字符。");
                result.Add(tag);
            }
            field = result.ToArray();
        }
    } = [];
    public string CardIcon { get; init; } = "";
    public string CardIllustration { get; init; } = "";
    public bool StripPrefix { get; init; } = true;
    public bool RedirectSlash { get; init; } = true;
    public bool RewriteLocation { get; init; } = true;
    public bool Spa { get; init; }
    public bool DirectoryBrowsing { get; init; }
    public bool RequireIdentity { get; init; }
    public string IdentityTransport { get; init; } = "query";
    public string IdentityParam
    {
        get => field ?? (IdentityTransport == "header" ? "X-User-Name" : "userName");
        init => field = value ?? throw new ArgumentException("请填写身份参数名。");
    }
    public string IdentityEncoding { get; init; } = "plain";

    // Keep HTTP framing, credentials and gateway routing headers under the
    // control of HTTP and the proxy, regardless of the configured casing.
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Expect",
        "Authorization", "Cookie", "Set-Cookie", "Origin", "Referer", "Forwarded", "X-Real-IP",
        "Accept", "Accept-Encoding", "Accept-Language", "User-Agent", "Range", "X-HTTP-Method-Override",
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix", "X-Forwarded-Port",
        "X-Original-URL", "X-Rewrite-URL", "Allow", "Expires", "Last-Modified"
    };

    [JsonIgnore] public bool Managed => Kind is "bun" or "node" or "python" or "exe";
    [JsonIgnore] public bool Redirect => RouteMode == "redirect";
    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(CardTitle) ? Name : CardTitle.Trim();

    public bool UsesImage(string url) => CardIcon == url || CardIllustration == url;

    public bool SameLaunchOptions(ServiceConfig other) =>
        Kind == other.Kind && Port == other.Port && Entry == other.Entry &&
        WorkingDirectory == other.WorkingDirectory && RouteMode == other.RouteMode &&
        (Redirect || Prefix == other.Prefix) && Arguments.SequenceEqual(other.Arguments) &&
        Environment.Count == other.Environment.Count &&
        Environment.All(kv => other.Environment.TryGetValue(kv.Key, out var value) && value == kv.Value);

    public void ValidateOptions(Settings settings)
    {
        Maintenance?.Validate();
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100 || Name.Any(char.IsControl))
            throw new ArgumentException("请填写 1 到 100 个字符的服务名称。");
        if (!Managed && Kind is not ("static" or "proxy"))
            throw new ArgumentException("不支持此服务类型。");
        if (RouteMode is not ("path" or "redirect") || (Redirect && Kind == "static"))
            throw new ArgumentException("请选择路径代理或端口直达。静态目录只能使用路径模式。");
        if (DirectoryBrowsing && Kind != "static")
            throw new ArgumentException("只有静态目录可以开启目录浏览。");
        if (IdentityTransport is not ("query" or "header"))
            throw new ArgumentException("身份传递方式请选择 Query 或 Header。");
        if (IdentityParam.Length is < 1 or > 64 ||
            IdentityParam.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("身份参数名限 1 到 64 个英文字母、数字、下划线、点或连字符。");
        if (IdentityTransport == "header")
        {
            if (RequireIdentity && (Kind == "static" || Redirect))
                throw new ArgumentException("只有路径代理支持通过 Header 传递身份。静态目录和端口直达请使用 Query。");
            var header = IdentityParam.Replace('_', '-');
            if (ReservedHeaders.Contains(header) ||
                header.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase) ||
                header.StartsWith("If-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("此请求头由 HTTP 或网关使用，请填写自定义请求头名称，例如 X-User-Name。");
        }
        if (IdentityEncoding is not ("plain" or "base64"))
            throw new ArgumentException("身份参数值请选择明文或 Base64。");
        if (CardTitle is null or { Length: > 100 } || CardTitle.Any(char.IsControl) ||
            CardDescription is null or { Length: > 240 } ||
            CardDescription.Any(c => char.IsControl(c) && c is not ('\r' or '\n')) ||
            CardIcon is null || CardIllustration is null)
            throw new ArgumentException("请检查卡片信息。标题最多 100 个字符，描述最多 240 个字符。");
        if (!CardImages.IsReference(CardIcon) && (CardIcon.Length > 16 || CardIcon.Any(char.IsControl) ||
            CardIcon.StartsWith(CardImages.Prefix, StringComparison.Ordinal)))
            throw new ArgumentException("图标请使用短文本、Emoji 或图片。");
        if (!CardImages.IsReference(CardIllustration) && CardIllustration != "" && !Dashboard.IsPreset(CardIllustration))
            throw new ArgumentException("请选择内置插图或上传图片。");
        if (string.IsNullOrEmpty(Prefix) || Prefix.Length > 256 || !Prefix.StartsWith('/') ||
            (Prefix != "/" && Prefix[1..].Split('/').Any(segment =>
                segment.Length == 0 || segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))))
            throw new ArgumentException("前缀须为 / 或 /node1、/team/app 这样的路径，段内仅限英文字母、数字、下划线和连字符。");
        if (Dashboard.IsReserved(Prefix))
            throw new ArgumentException("/_wnginx 及其子路径已由应用中心保留。");
        if (Kind != "static" && (Port is < 1 or > 65535 || Port == settings.AdminPort || Port == settings.Port))
            throw new ArgumentException("请填写有效的后端端口，且不能与网关或管理端口相同。");
        if (Entry is null || WorkingDirectory is null || Arguments is null || Environment is null ||
            Arguments.Any(x => x is null || x.Contains('\0')) ||
            Environment.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.IndexOfAny(['=', '\0']) >= 0 ||
                p.Value is null || p.Value.Contains('\0')) ||
            Environment.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Environment.Count)
            throw new ArgumentException("路径、参数或环境变量格式不正确。");
        if (Kind == "exe" && !Entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("原生程序需要以 .exe 结尾。");
    }

    public void Validate(Settings settings, bool checkFiles)
    {
        if (!Guid.TryParseExact(Id, "N", out _)) throw new ArgumentException("无效的服务 ID。");
        ValidateOptions(settings);
        if (Kind == "proxy") return;
        if (!IsLocalPath(Entry)) throw new ArgumentException("请填写带盘符的本机绝对路径。");
        if (Managed && WorkingDirectory.Length != 0 && (!IsLocalPath(WorkingDirectory) ||
            (checkFiles && !Directory.Exists(WorkingDirectory))))
            throw new ArgumentException("工作目录必须是存在的本机绝对路径。");
        if (checkFiles && !(Managed ? File.Exists(Entry) : Directory.Exists(Entry)))
            throw new ArgumentException(Managed ? "入口文件不存在。" : "静态目录不存在。");
    }

    internal static bool IsLocalPath(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' &&
        Path.IsPathFullyQualified(value) && !value.AsSpan(2).ContainsAny(':', '\0');
}

internal sealed record Settings(string Address = "0.0.0.0", int Port = 8080, int AdminPort = 9080)
{
    [JsonIgnore] public string Listen => $"http://{Address}:{Port}";
    [JsonIgnore] public string Panel => $"http://127.0.0.1:{AdminPort}";

    public void Validate()
    {
        if (!IPAddress.TryParse(Address, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            ip.ToString() != Address || Port is < 1 or > 65535 || AdminPort is < 1 or > 65535 || AdminPort == Port)
            throw new ArgumentException("请填写有效的 IPv4 地址和两个不同的端口。");
    }
}

internal sealed record RouteMaintenance(
    [property: JsonRequired, JsonConverter(typeof(MaintenanceTimeConverter))] DateTimeOffset Start,
    [property: JsonRequired, JsonConverter(typeof(MaintenanceTimeConverter))] DateTimeOffset End,
    [property: JsonRequired] string Reason)
{
    public bool IsActive(DateTimeOffset now) => Start <= now && now < End;
    public string? StatusAt(DateTimeOffset now) => IsActive(now) ? "paused" : now < Start ? "scheduled" : null;

    public void Validate()
    {
        if (End <= Start) throw new ArgumentException("维护结束时间必须晚于开始时间。");
        if (string.IsNullOrWhiteSpace(Reason) || Reason.Length > 500 ||
            Reason.Any(c => char.IsControl(c) && c is not ('\r' or '\n')))
            throw new ArgumentException("请填写 1 到 500 个字符的维护原因。");
    }
}

// Remote administrators may be in another time zone. Never silently interpret a
// browser's wall clock as the gateway's local time.
internal sealed class MaintenanceTimeConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var value) &&
            reader.GetString() is { Length: > 10 } text &&
            (text.EndsWith('Z') || text.AsSpan(10).ContainsAny('+', '-')))
            return value;
        throw new JsonException("维护时间请使用带时区的 ISO 8601 格式。");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

internal sealed record ServiceView(ServiceConfig Config, string State, int? Pid, int? ExitCode,
    long Clicks, long Visits, long Heat, string PackageRoot)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaintenanceStatus => Config.Maintenance?.StatusAt(DateTimeOffset.UtcNow);
}
internal sealed record PanelState(string Listen, bool AllowRemoteAdmin, bool LoginTask, ServiceView[] Services)
{
    public IReadOnlyDictionary<string, string> Illustrations => Dashboard.Presets;
}
internal sealed record TaskChange([property: JsonRequired] bool Enabled);
internal sealed record LogView(string[] Lines);
internal sealed record ApiError(string Error, bool Saved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null);
internal sealed class ApplyException(string message, Exception cause) : InvalidOperationException(message, cause);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(ServiceConfig[]))]
[JsonSerializable(typeof(ServiceConfig))]
[JsonSerializable(typeof(RouteMaintenance))]
[JsonSerializable(typeof(MaintenanceNotice))]
[JsonSerializable(typeof(ApiKeyRequest))]
[JsonSerializable(typeof(ApiKeyInfo[]))]
[JsonSerializable(typeof(IssuedApiKey))]
[JsonSerializable(typeof(Dictionary<string, StoredApiKey>), TypeInfoPropertyName = "ApiKeyStore")]
[JsonSerializable(typeof(PackageSuggestion))]
[JsonSerializable(typeof(PackageResult))]
[JsonSerializable(typeof(PackageDirectory))]
[JsonSerializable(typeof(PackageText))]
[JsonSerializable(typeof(PanelState))]
[JsonSerializable(typeof(UpdateState))]
[JsonSerializable(typeof(UpdateInspection))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(UpdateAccepted))]
[JsonSerializable(typeof(AppCard[]))]
[JsonSerializable(typeof(NewsLink[]))]
[JsonSerializable(typeof(NewsListing))]
[JsonSerializable(typeof(NewsPage))]
[JsonSerializable(typeof(NewsDelete))]
[JsonSerializable(typeof(TrafficFile))]
[JsonSerializable(typeof(Notice))]
[JsonSerializable(typeof(TaskChange))]
[JsonSerializable(typeof(LogView))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(LoginKey))]
[JsonSerializable(typeof(EncryptedLogin))]
[JsonSerializable(typeof(LoginCredentials))]
[JsonSerializable(typeof(SessionRequest))]
[JsonSerializable(typeof(DashboardIdentity))]
internal partial class AppJson : JsonSerializerContext;

internal static class Files
{
    public static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("资源目录和文件不能是链接或重解析点。");
    }

    // The installation and data roots are selected by the operator. Only fixed
    // asset names or validated image names are allowed beneath these roots.
    public static FileStream OpenAsset(string root, string relativePath)
    {
        var path = root;
        foreach (var name in relativePath.Split('/'))
        {
            path = Path.Join(path, name);
            RejectLink(path);
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public static T Load<T>(string path, JsonTypeInfo<T> type, T initial)
    {
        if (File.Exists(path))
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), type)
                ?? throw new InvalidDataException($"空的配置文件 {path}");
        Save(path, type, initial);
        return initial;
    }

    public static void Save<T>(string path, JsonTypeInfo<T> type, T value) =>
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(value, type));

    public static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

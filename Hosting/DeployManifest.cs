using System.IO.Compression;
using System.IO.Hashing;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace Wnginx;

// The manifest contains portable defaults only. IDs, absolute paths and
// destructive update options always come from the gateway or its operator.
internal sealed record DeployManifest(ServiceConfig Config, bool AutoPort)
{
    public const string FileName = "wnginx.deploy.xml";
    private const int MaxKiB = 256;
    private static readonly XmlSchemaSet Schemas = LoadSchemas();

    private static XmlSchemaSet LoadSchemas()
    {
        using var stream = typeof(DeployManifest).Assembly.GetManifestResourceStream("wnginx.deploy.v1.xsd")
            ?? throw new InvalidOperationException("缺少内置 ZIP 部署清单架构。");
        using var reader = XmlReader.Create(stream);
        var schemas = new XmlSchemaSet { XmlResolver = null };
        schemas.Add(null, reader);
        schemas.Compile();
        return schemas;
    }

    private static byte[] ReadVerified(ZipArchiveEntry entry, int maxKiB)
    {
        if (entry.Length > maxKiB * 1024)
            throw new InvalidDataException($"{entry.FullName} 不能超过 {maxKiB} KiB。");
        using var input = entry.Open();
        var bytes = new byte[entry.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || Crc32.HashToUInt32(bytes) != entry.Crc32)
            throw new InvalidDataException($"{entry.FullName} 长度或 CRC 校验失败。");
        return bytes;
    }

    public static DeployManifest? Read(SiteArchive archive, Settings settings, Func<int> availablePort)
    {
        if (archive.ManifestEntry is not { } entry) return null;
        try
        {
            // Schema locations in the XML are editor hints. Never fetch or
            // process schemas, DTDs or external entities supplied by a ZIP.
            var options = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxKiB * 1024,
                ValidationType = ValidationType.Schema,
                Schemas = Schemas,
                ValidationFlags = XmlSchemaValidationFlags.ProcessIdentityConstraints |
                                  XmlSchemaValidationFlags.ReportValidationWarnings
            };
            options.ValidationEventHandler += (_, e) => throw e.Exception;
            using var reader = XmlReader.Create(new MemoryStream(ReadVerified(entry, MaxKiB)), options);
            var root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
            var manifest = Parse(root, archive, availablePort);
            // Validate image data as in a normal form upload. Keep inline images
            // for the preview until the actual deployment commits the service.
            CardImages.ExtractUploads(manifest.Config, []).ValidateOptions(settings);
            return manifest;
        }
        catch (XmlSchemaException e)
        {
            throw new PackageException(FileName, new InvalidDataException(
                $"部署清单不符合 v1 架构（第 {e.LineNumber} 行，第 {e.LinePosition} 列）。", e));
        }
        catch (XmlException e)
        {
            throw new PackageException(FileName, new InvalidDataException(
                $"部署清单 XML 格式错误（第 {e.LineNumber} 行，第 {e.LinePosition} 列）。", e));
        }
        catch (Exception e) { throw new PackageException(FileName, e); }
    }

    private static DeployManifest Parse(XElement root, SiteArchive archive, Func<int> availablePort)
    {
        var site = root.Element("static");
        var process = root.Element("process");
        var route = root.Element("route");
        var identity = root.Element("identity");
        var card = root.Element("card");
        var entry = (string?)process?.Attribute("entry") ?? "";
        var working = (string?)process?.Attribute("workingDirectory") ?? "";
        if (process != null)
        {
            PackageFiles.ValidatePath(entry);
            PackageFiles.ValidatePath(working, allowRoot: true);
            if (!archive.Files.ContainsKey(entry)) throw new InvalidDataException("清单指定的入口文件不在 ZIP 中。");
            if (working != "" && !archive.HasDirectory(working) && !working.Equals("data", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("清单指定的工作目录不在 ZIP 中。");
        }
        var port = (int?)process?.Attribute("port");
        var autoPort = process != null && port == null;
        var config = new ServiceConfig
        {
            Name = (string)root.Attribute("name")!,
            Prefix = (string)root.Attribute("prefix")!,
            AutoStart = (bool?)root.Attribute("autoStart") ?? true,
            Kind = (string?)process?.Attribute("kind") ?? "static",
            Entry = entry,
            WorkingDirectory = working,
            Port = autoPort ? availablePort() : port ?? 0,
            Arguments = process?.Element("arguments")?.Elements("arg").Select(arg => arg.Value).ToArray() ?? [],
            Environment = ReadEnvironment(process?.Element("environment")),
            Spa = (bool?)site?.Attribute("spa") ?? false,
            DirectoryBrowsing = (bool?)site?.Attribute("directoryBrowsing") ?? false,
            RouteMode = (string?)route?.Attribute("mode") ?? "path",
            StripPrefix = (bool?)route?.Attribute("stripPrefix") ?? true,
            RedirectSlash = (bool?)route?.Attribute("redirectSlash") ?? true,
            RewriteLocation = (bool?)route?.Attribute("rewriteLocation") ?? true,
            RequireIdentity = (bool?)identity?.Attribute("required") ?? identity != null,
            IdentityTransport = (string?)identity?.Attribute("transport") ?? "query",
            IdentityEncoding = (string?)identity?.Attribute("encoding") ?? "plain",
            CardTitle = (string?)card?.Attribute("title") ?? "",
            CardIcon = CardImage(card, "icon", archive, CardImages.MaxIconKiB),
            CardIllustration = CardImage(card, "illustration", archive, CardImages.MaxIllustrationKiB),
            CardDescription = (string?)card?.Element("description") ?? "",
            Tags = card?.Elements("tag").Select(tag => tag.Value).ToArray() ?? []
        };
        if (identity?.Attribute("param") is { } param) config = config with { IdentityParam = param.Value };
        return new(config, autoPort);
    }

    private static string CardImage(XElement? card, string name, SiteArchive archive, int maxKiB)
    {
        var text = (string?)card?.Attribute(name);
        if (card?.Attribute(name + "File") is not { } file) return text ?? "";
        if (text != null) throw new InvalidDataException($"不能同时指定 {name} 和 {name}File。");
        PackageFiles.ValidatePath(file.Value);
        if (!archive.Files.TryGetValue(file.Value, out var entry))
            throw new InvalidDataException($"清单指定的 {name}File 不在 ZIP 中。");
        var mime = Path.GetExtension(file.Value).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => throw new InvalidDataException("卡片图片仅支持 PNG、JPEG 或 WebP。")
        };
        return $"data:{mime};base64,{Convert.ToBase64String(ReadVerified(entry, maxKiB))}";
    }

    private static Dictionary<string, string> ReadEnvironment(XElement? environment)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (environment == null) return variables;
        foreach (var variable in environment.Elements("variable"))
        {
            var name = (string)variable.Attribute("name")!;
            var key = name.ToUpperInvariant();
            if (key is "HOST" or "PORT" || key.StartsWith("WNGINX_", StringComparison.Ordinal))
                throw new InvalidDataException($"环境变量 {name} 由网关注入，请从清单中移除。");
            // Catch common mistakes without claiming to recognize arbitrary secrets.
            var compact = key.Replace("_", "");
            if (CredentialSuffixes.Any(suffix => compact.EndsWith(suffix, StringComparison.Ordinal)))
                throw new InvalidDataException($"部署清单仅允许非机密变量，请移除疑似凭据的 {name}。");
            if (!variables.TryAdd(name, (string)variable.Attribute("value")!))
                throw new InvalidDataException($"清单中存在重复的环境变量 {name}。");
        }
        return variables;
    }

    private static readonly string[] CredentialSuffixes =
    [
        "PASSWORD", "PASSWD", "PWD", "TOKEN", "SECRET", "APIKEY", "ACCESSKEY", "PRIVATEKEY",
        "SECRETKEY", "CREDENTIAL", "CREDENTIALS", "CONNECTIONSTRING"
    ];
}

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using static Wnginx.UpdateProtocol;

namespace Wnginx;

internal static class UpdatePackage
{
    public static (string Version, Dictionary<string, string> Files) Extract(Stream stream, string stage, CancellationToken ct)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var archive = new SiteArchive(zip);
        if (archive.ManifestEntry != null || !archive.Files.ContainsKey(Server) || !archive.Files.ContainsKey(Helper) ||
            !archive.Files.TryGetValue(Manifest, out var manifest) || manifest.Length is 0 or > 256 * 1024)
            throw new InvalidDataException($"请选择完整的 Wnginx 发布包，根目录须有 {Server}、{Helper} 和有效的 {Manifest}。");
        foreach (var path in archive.Files.Keys)
            if (path != Helper && !AllowedFile(path))
                throw new InvalidDataException($"升级包包含不允许的文件：{path}");
        foreach (var entry in zip.Entries)
            if (entry.FullName.EndsWith('/') && !archive.Files.Keys.Any(p => p.StartsWith(entry.FullName, StringComparison.Ordinal)))
                throw new InvalidDataException($"升级包包含无关目录：{entry.FullName}");

        // SiteArchive checks all paths, sizes, types and CRCs. Never run an uploaded executable to inspect it.
        archive.Extract(stage, preserveData: false, ct);
        using var input = Files.OpenAsset(stage, Manifest);
        var bytes = new byte[manifest.Length];
        input.ReadExactly(bytes);
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Text(root, "product") != "Wnginx" ||
            Text(root, "platform") != "win-x64" || !root.TryGetProperty("protocol", out var protocol) ||
            protocol.ValueKind != JsonValueKind.Number || !protocol.TryGetInt32(out var number) || number != 1)
            throw new InvalidDataException("升级包的产品、平台或升级协议不兼容，请使用适配当前 Updater 的 Wnginx win-x64 发布包。");
        var version = Text(root, "version");
        if (!Version.TryParse(version, out var target) || target.Build < 0 || target.Revision >= 0 || version != target.ToString())
            throw new InvalidDataException("升级包版本号无效。");
        if (target <= Version.Parse(ProductInfo.BackendVersion))
            throw new InvalidDataException($"目标版本 {target} 必须高于当前版本 {ProductInfo.BackendVersion}。");

        if (!root.TryGetProperty("files", out var hashes) || hashes.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("升级包缺少文件校验清单。");
        var verified = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Manifest] = Convert.ToHexStringLower(SHA256.HashData(bytes))
        };
        var remaining = archive.Files.Keys.ToHashSet(StringComparer.Ordinal);
        remaining.Remove(Manifest);
        foreach (var file in hashes.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            if (!remaining.Remove(file.Name) || file.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"文件与升级清单不一致：{file.Name}");
            using var content = Files.OpenAsset(stage, file.Name);
            var hash = Convert.ToHexStringLower(SHA256.HashData(content));
            if (hash != file.Value.GetString())
                throw new InvalidDataException($"升级文件 SHA-256 校验失败：{file.Name}");
            // The already installed updater is the only worker we trust to apply this transaction.
            if (file.Name != Helper) verified.Add(file.Name, hash);
        }
        if (remaining.Count != 0) throw new InvalidDataException($"升级清单未列出文件：{remaining.First()}");
        CheckExecutable(stage, Server, "Wnginx", target);
        CheckExecutable(stage, Helper, "Wnginx.Updater");
        CheckAssets(stage);
        return (target.ToString(), verified);
    }

    private static string? Text(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CheckExecutable(string root, string name, string product, Version? version = null)
    {
        try
        {
            using var stream = Files.OpenAsset(root, name);
            using var image = new PEReader(stream);
            var headers = image.PEHeaders;
            if (!headers.IsExe || headers.IsDll || headers.CoffHeader.Machine != Machine.Amd64 ||
                headers.PEHeader?.Magic != PEMagic.PE32Plus)
                throw new InvalidDataException($"{name} 不是 Windows x64 可执行文件。");
            var info = FileVersionInfo.GetVersionInfo(Path.Join(root, name));
            if (info.ProductName != product || (version != null && info.FileVersion != $"{version}.0"))
                throw new InvalidDataException($"{name} 的产品名或版本与升级包不一致。");
        }
        catch (Exception e) when (e is IOException or BadImageFormatException)
        {
            throw new InvalidDataException($"升级包中的 {name} 缺失或无效。", e);
        }
    }

    public static void CheckAssets(string root)
    {
        string[] required =
        [
            "Panel/index.html", "Panel/news-preview.html", "Panel/app.js", "Panel/app.css",
            "Dashboard/index.html", "Dashboard/dashboard.js", "Dashboard/dashboard.css", "Dashboard/mark.svg",
            "Dashboard/credentials.js", "Dashboard/vendor/forge.min.js", "docs/developer-guide.html",
            .. Dashboard.Presets.Keys.Select(key => $"Dashboard/art/{key}.svg")
        ];
        foreach (var path in required)
        {
            try
            {
                using var stream = Files.OpenAsset(root, path);
                if (stream.Length == 0) throw new InvalidDataException($"前端资源为空：{path}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"前端资源缺失或无法读取：{path}", e);
            }
        }
    }
}

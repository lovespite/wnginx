using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wnginx;

internal sealed record PackageSuggestion(string Kind, string Entry, string WorkingDirectory,
    string[] Arguments, Dictionary<string, string> Environment, int Port, string Hint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceConfig? Manifest = null,
    bool AutoPort = false);

internal static class PackageDetection
{
    public static PackageSuggestion Detect(IReadOnlyDictionary<string, ZipArchiveEntry> files, int port)
    {
        // Keep the project directory as the working directory even for a nested entry such as dist/main.js.
        var paths = files.Keys.Where(path => !path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) && path != ".DS_Store").ToArray();
        var prefix = paths.Length == 0 ? "" : paths[0][..(paths[0].IndexOf('/') + 1)];
        if (paths.Any(path => !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) prefix = "";
        var names = paths.ToDictionary(path => path[prefix.Length..], StringComparer.OrdinalIgnoreCase);
        var directory = prefix.TrimEnd('/');
        var bun = names.ContainsKey("bun.lock") || names.ContainsKey("bun.lockb") || names.ContainsKey("bunfig.toml");

        PackageSuggestion? Suggest(string? name, string hint, string? kind = null, string[]? args = null)
        {
            if (string.IsNullOrEmpty(name)) return null;
            name = name.Replace('\\', '/');
            if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            // Only suggest a previously validated ZIP entry, never a path supplied solely by the manifest.
            if (!names.TryGetValue(name, out var path)) return null;
            kind ??= Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".js" or ".mjs" or ".cjs" => bun ? "bun" : "node",
                ".ts" or ".mts" or ".cts" or ".tsx" => "bun",
                ".py" => "python",
                ".exe" => "exe",
                _ => null
            };
            return kind == null ? null : new(kind, path, directory, args ?? [], [], port, hint);
        }

        if (names.TryGetValue("package.json", out var manifest))
        {
            using var doc = ReadManifest(files[manifest]);
            if (doc?.RootElement is { ValueKind: JsonValueKind.Object } json)
            {
                bun |= Property(json, "packageManager")?.StartsWith("bun@", StringComparison.OrdinalIgnoreCase) == true;
                if (json.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object &&
                    Property(scripts, "start") is { } start &&
                    StartCommand(start) is { } command &&
                    Suggest(command.Entry, "根据 package.json 的启动脚本填写，请核对参数。", command.Kind, command.Args)
                        is { } script) return script;
                if (Suggest(Property(json, "main"), "根据 package.json 的 main 字段填写，请确认它能启动服务。")
                    is { Kind: "node" or "bun" } main) return main;
            }
        }

        if (Suggest("manage.py", "已识别 Django，预填了本机开发服务器参数。更改端口时请同步修改参数。",
            "python", ["runserver", $"127.0.0.1:{port}", "--noreload"]) is { } django) return django;

        const string hint = "根据常见入口文件填写，请确认运行时、依赖和监听端口。";
        foreach (var folder in new[] { "", "dist/", "build/", "src/" })
            foreach (var stem in new[] { "server", "app", "main", "index", "run" })
                foreach (var extension in new[] { ".js", ".mjs", ".cjs", ".ts", ".mts", ".cts", ".tsx", ".py" })
                    if (Suggest(folder + stem + extension, hint) is { } known) return known;

        var candidates = names.Keys.Where(name => !name.Contains('/')).Select(name => Suggest(name, hint))
            .OfType<PackageSuggestion>().Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] :
            new("node", "", directory, [], [], port, "无法确定服务入口，请选择运行时并填写包内入口路径。");
    }

    private static JsonDocument? ReadManifest(ZipArchiveEntry entry)
    {
        if (entry.Length > 256 * 1024) return null;
        using var stream = entry.Open();
        var bytes = new byte[entry.Length];
        stream.ReadExactly(bytes);
        var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        try { return JsonDocument.Parse(bytes.AsMemory(offset)); }
        catch (JsonException) { return null; } // An optional manifest should not prevent manual configuration.
    }

    private static string? Property(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static (string Kind, string Entry, string[] Args)? StartCommand(string start)
    {
        // No shell, substitutions, quoting or interpreter flags. These arguments follow the entry file.
        if (start.Length > 4096 || start.AsSpan().ContainsAny("|&;<>()^%!$`\"'\r\n\0")) return null;
        var words = start.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || words[0] is not ("node" or "bun" or "python")) return null;
        var index = words[0] == "bun" && words[1] == "run" ? 2 : 1;
        if (index >= words.Length || words[index].StartsWith('-')) return null;
        return (words[0], words[index], words[(index + 1)..]);
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal sealed record PackageItem(string Name, bool Directory, long Size, bool Editable);
internal sealed record PackageDirectory(string Path, PackageItem[] Entries);
internal sealed record PackageText(string Path, string Content, string Version);

internal static class PackageFiles
{
    public const int MaxTextBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".cjs", ".jsx", ".ts", ".mts", ".cts", ".tsx", ".py", ".pyw",
        ".ini", ".env", ".cfg", ".conf", ".config", ".json", ".jsonc", ".toml", ".xml",
        ".yml", ".yaml", ".properties", ".txt", ".md", ".html", ".htm", ".css", ".scss",
        ".less", ".svg", ".vue", ".svelte", ".sql", ".csv", ".map", ".webmanifest"
    };

    private static bool Editable(string name) => Extensions.Contains(Path.GetExtension(name)) ||
        name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);

    public static void ValidatePath(string? path, bool allowRoot = false)
    {
        if (allowRoot && path == "") return;
        if (path is null or { Length: 0 or > 1024 } || path.Contains('\uFFFD') || path.Contains('\\') ||
            path.Count(c => c == '/') >= 64 || path.Split('/').Any(StaticSite.IsInvalidFileName))
            throw new ArgumentException("请使用安全的包内相对路径，不能包含空段、上级目录、盘符或 Windows 保留名称。");
    }

    public static string Root(string data, ServiceConfig config) =>
        Path.Join(data, config.Kind == "static" ? "static" : "servers", config.Id);

    public static string Resolve(string root, string relative, bool allowRoot = false)
    {
        ValidatePath(relative, allowRoot);
        return Path.Join(root, relative.Replace('/', '\\'));
    }

    // Verify the opened directory, so that short names and junctions cannot alias
    // a different path. Keep the handle while listing or replacing a text file.
    public static SafeFileHandle OpenDirectory(string path)
    {
        Files.RejectLink(path);
        return StaticSite.OpenDirectory(path, includeHidden: true)
            ?? throw new ArgumentException("目录不可用，或路径中存在链接或短文件名。");
    }

    public static string CreateDirectory(string path)
    {
        path = path.Replace('/', '\\');
        Directory.CreateDirectory(path);
        using var handle = OpenDirectory(path);
        return path;
    }

    public static PackageDirectory List(string root, string path)
    {
        var directory = Resolve(root, path, allowRoot: true);
        using var handle = OpenDirectory(directory);
        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos()
            .Where(f => (f.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                !StaticSite.IsInvalidFileName(f.Name))
            .OrderByDescending(f => f is DirectoryInfo).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => f is FileInfo file
                ? new PackageItem(f.Name, false, file.Length, file.Length <= MaxTextBytes && Editable(f.Name))
                : new PackageItem(f.Name, true, 0, false)).ToArray();
        return new(path, entries);
    }

    public static PackageText Text(string root, string path, PackageText? edit = null)
    {
        var file = Resolve(root, path);
        if (!Editable(Path.GetFileName(file))) throw new ArgumentException("不支持编辑此文件类型。");
        using var directory = OpenDirectory(Path.GetDirectoryName(file)!);
        Files.RejectLink(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!StaticSite.MatchesOpenedPath(stream.SafeFileHandle, file))
            throw new ArgumentException("不能通过链接或短文件名访问文件。");
        if (stream.Length > MaxTextBytes) throw new ArgumentException("仅支持编辑不超过 2 MiB 的文本文件。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string content;
        try { content = Utf8.GetString(bytes.AsSpan(bom ? 3 : 0)); }
        catch (DecoderFallbackException) { throw new ArgumentException("只能编辑 UTF-8 编码的文本文件。"); }
        if (content.Contains('\0')) throw new ArgumentException("不能编辑二进制文件。");
        var version = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (edit == null) return new(path, content, version);
        if (edit.Version != version) throw new InvalidOperationException("文件已更改，请重新打开后再保存。");
        if (edit.Content == null || edit.Content.Contains('\0')) throw new ArgumentException("请输入有效的 UTF-8 文本。");
        // Browsers normalize textarea line endings to LF. Preserve an existing CRLF convention.
        var replacement = content.Contains("\r\n") ? edit.Content.ReplaceLineEndings("\r\n") : edit.Content;
        if (Utf8.GetByteCount(replacement) + (bom ? 3 : 0) > MaxTextBytes)
            throw new ArgumentException("保存后的文件不能超过 2 MiB。");
        bytes = Utf8.GetBytes(bom ? "\uFEFF" + replacement : replacement);
        // Replace requires an existing destination and preserves its ACL.
        var temp = Path.Join(Path.GetDirectoryName(file), "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) output.Write(bytes);
            File.Replace(temp, file, null);
        }
        finally { File.Delete(temp); }
        return new(path, replacement, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}

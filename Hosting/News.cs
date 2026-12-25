using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal sealed record NewsLink(string Title, string Href);
internal sealed record NewsFile(string Name, long Size, DateTime Modified);
internal sealed record NewsListing(string Directory, NewsFile[] Files);
internal sealed record NewsPage(string Name, string Html);
internal sealed record NewsDelete(string Name);

internal sealed class News(string directory)
{
    public const string Prefix = "/_wnginx/news/";
    public const int MaxBytes = 1024 * 1024;
    public const string ContentPolicy =
        "default-src 'none'; style-src 'unsafe-inline' http: https:; img-src data: http: https:; form-action 'none'";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock _gate = new();

    public static string? ResolveDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!ServiceConfig.IsLocalPath(path) || path.Contains('"'))
            throw new ArgumentException("News! 目录需要使用本机路径。");
        return path;
    }

    private static bool IsPage(string name) => name is { Length: > 0 and <= 255 } &&
        (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) && !StaticSite.IsUnsafeSegment(name);

    private string PagePath(string name) => IsPage(name) ? Path.Join(directory, name)
        : throw new ArgumentException("请使用有效的 .html 或 .htm 文件名，不能包含目录。");

    private SafeFileHandle OpenRoot(bool create = false)
    {
        if (create) Directory.CreateDirectory(directory);
        if (StaticSite.OpenDirectory(directory) is { } root) return root;
        if (!Directory.Exists(directory)) throw Missing();
        throw new IOException("无法访问 News! 目录，请检查路径和权限，不能使用链接或隐藏目录。");
    }

    private FileInfo[] Pages(int limit = int.MaxValue)
    {
        if (!Directory.Exists(directory)) return [];
        using var root = OpenRoot();
        return new DirectoryInfo(directory).EnumerateFiles()
            .Where(file => IsPage(file.Name) && (file.Attributes & StaticSite.Blocked) == 0)
            .OrderByDescending(file => file.CreationTimeUtc)
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(file => file.Name, StringComparer.Ordinal)
            .Take(limit).ToArray();
    }

    public NewsLink[] List()
    {
        try
        {
            return Pages(12)
                .Select(file => new NewsLink(Path.GetFileNameWithoutExtension(file.Name), Prefix + Uri.EscapeDataString(file.Name)))
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A missing or temporarily unavailable news directory must not break the dashboard.
            return [];
        }
    }

    public NewsListing Listing() => new(directory, Pages()
        .Select(file => new NewsFile(file.Name, file.Length, file.LastWriteTimeUtc)).ToArray());

    private static KeyNotFoundException Missing() => new("找不到该新闻文件，请刷新列表。");

    private static FileStream OpenPage(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & StaticSite.Blocked) != 0) throw Missing();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            // Reject short aliases and redirected paths just as the public file server does.
            if (!StaticSite.MatchesOpenedPath(stream.SafeFileHandle, path) ||
                (File.GetAttributes(stream.SafeFileHandle) & StaticSite.Blocked) != 0) throw Missing();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public NewsPage Read(string name)
    {
        var path = PagePath(name);
        using var root = OpenRoot();
        using var file = OpenPage(path);
        var length = file.Length;
        if (length > MaxBytes) throw new ArgumentException("文件超过 1 MiB，无法在线编辑。");
        var bytes = new byte[length];
        file.ReadExactly(bytes);
        const string invalid = "只能编辑 UTF-8 编码的 HTML 文本。";
        if (bytes.Contains((byte)0)) throw new ArgumentException(invalid);
        try { return new(name, Utf8.GetString(bytes)); }
        catch (DecoderFallbackException) { throw new ArgumentException(invalid); }
    }

    public void Save(NewsPage page, bool upload)
    {
        var path = PagePath(page.Name);
        if (string.IsNullOrWhiteSpace(page.Html) || page.Html.Contains('\0'))
            throw new ArgumentException("请提供非空的 HTML 文本。");
        if (Utf8.GetByteCount(page.Html) > MaxBytes) throw new ArgumentException("新闻文件不能超过 1 MiB。");
        lock (_gate)
        {
            using var root = OpenRoot(create: upload);
            using var existing = upload ? null : OpenPage(path);
            var temp = Path.Join(directory, Guid.NewGuid().ToString("N") + ".tmp");
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream) stream.Write(Utf8.GetBytes(page.Html));
                // Replace preserves the original creation time and requires an existing destination.
                if (upload) File.Move(temp, path);
                else File.Replace(temp, path, null);
            }
            catch (IOException) when (upload && (File.Exists(path) || Directory.Exists(path)))
            {
                throw new InvalidOperationException("已存在同名文件或目录，请更换文件名或编辑已有新闻。");
            }
            finally { File.Delete(temp); }
        }
    }

    public void Delete(string name)
    {
        var path = PagePath(name);
        lock (_gate)
        {
            using var root = OpenRoot();
            using var file = OpenPage(path);
            File.Delete(path);
        }
    }

    public Task ServeAsync(HttpContext context, string name)
    {
        if (!IsPage(name) || !File.Exists(Path.Join(directory, name)))
        {
            context.Response.StatusCode = 404;
            return Task.CompletedTask;
        }
        // Standalone public documents must not run code with the dashboard's origin.
        context.Response.Headers.ContentSecurityPolicy = $"sandbox; {ContentPolicy}; frame-ancestors 'none'; base-uri 'none'";
        return StaticSite.ServeAsync(context, directory, new PathString("/" + name), spa: false,
            contentTypeOverride: "text/html; charset=utf-8");
    }
}

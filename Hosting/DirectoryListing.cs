using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal static partial class StaticSite
{
    // Check the same long path as for static files (including 8.3 aliases).
    // Keep the directory open without delete sharing while enumerating it.
    internal static SafeFileHandle? OpenDirectory(string path, bool includeHidden = false)
    {
        const uint listDirectory = 0x1, readAttributes = 0x80, backupSemantics = 0x02000000;
        path = Path.TrimEndingDirectorySeparator(path);
        var handle = CreateFileW(@"\\?\" + path, listDirectory | readAttributes, FileShare.ReadWrite,
            0, FileMode.Open, backupSemantics, 0);
        try
        {
            var blocked = includeHidden ? FileAttributes.ReparsePoint | FileAttributes.Device : Blocked;
            if (!handle.IsInvalid && MatchesOpenedPath(handle, path) &&
                (File.GetAttributes(handle) & (blocked | FileAttributes.Directory)) == FileAttributes.Directory)
                return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        handle.Dispose();
        return null;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode creation, uint flags, nint template);

    private static async Task ServeDirectoryAsync(HttpContext context, string directory, bool hasParent)
    {
        FileSystemInfo[] entries;
        using (var handle = OpenDirectory(directory))
        {
            if (handle == null) return;
            entries = new DirectoryInfo(directory).EnumerateFileSystemInfos()
                .Where(item => (item.Attributes & Blocked) == 0 && !IsUnsafeSegment(item.Name))
                .OrderByDescending(item => item is DirectoryInfo)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var request = context.Request;
        var html = RenderDirectory(request.PathBase.Add(request.Path).Value!, hasParent, entries);
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength = Encoding.UTF8.GetByteCount(html);
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        if (!HttpMethods.IsHead(request.Method))
            await response.WriteAsync(html, context.RequestAborted);
    }

    private static string RenderDirectory(string path, bool hasParent, FileSystemInfo[] entries)
    {
        var title = WebUtility.HtmlEncode(path);
        int folders = entries.Count(item => item is DirectoryInfo);
        var html = new StringBuilder($$"""
            <!doctype html>
            <html lang="zh-CN"><head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}} · 目录浏览</title>
            <style>
            * { box-sizing: border-box }
            body { margin: 0; color: #162e30; background: #f5f7f8; font: 15px/1.5 "Segoe UI","Microsoft YaHei UI",sans-serif }
            main { width: min(900px,92%); margin: clamp(24px,7vh,80px) auto }
            header { display: flex; justify-content: space-between; gap: 16px; align-items: center }
            strong,a { color: #11695c }
            a { text-decoration: none }
            a:hover { text-decoration: underline }
            h1 { margin: 8px 0; font-size: clamp(21px,4vw,30px); overflow-wrap: anywhere }
            p { margin: 0; color: #607278; font-size: 14px }
            section { margin-top: 24px; border: 1px solid #dfe6e8; border-radius: 14px; background: white; overflow: hidden }
            .row { display: grid; align-items: center; grid-template-columns: 1fr 145px 90px; gap: 16px; padding: 14px 20px }
            .row + .row { border-top: 1px solid #e6eded }
            .row:hover { background: #f1faf6 }
            .row:first-child { color: #53686c; background: #edf3f2; font-size: 13px }
            time,.size,small { color: #607278; font-size: 13px; font-variant-numeric: tabular-nums }
            .size { text-align: right }
            .name { display: flex; align-items: center; gap: 12px; min-width: 0; overflow-wrap: anywhere }
            bdi { white-space: pre-wrap }
            small { display: block }
            .name::before {
              content: ""; flex: none; width: 18px; height: 18px;
              background: linear-gradient(#72918f 0 0) 11px 0/5px 5px no-repeat, #bed3d1;
              clip-path: polygon(2px 0,11px 0,16px 5px,16px 100%,2px 100%)
            }
            .folder::before { height: 15px; border-radius: 3px; background: #25927d; clip-path: polygon(0 0,40% 0,54% 18%,100% 18%,100% 100%,0 100%) }
            .empty { padding: 40px 0; text-align: center }
            @media (max-width: 580px) {
              .row { grid-template-columns: 1fr 78px; gap: 8px; padding: 13px }
              .row > :nth-child(2) { display: none }
            }
            </style></head><body><main>
            <header><strong>目录浏览</strong>
            """);
        if (hasParent) html.Append("""<a href="../">↑ 返回上级目录</a>""");
        html.Append($$"""
            </header><h1>{{title}}</h1>
            <p>{{folders}} 个文件夹 · {{entries.Length - folders}} 个文件</p>
            <section aria-label="目录内容">
            <div class="row"><span>名称</span><span>修改时间</span><span class="size">大小</span></div>
            """);
        if (entries.Length == 0) html.Append("""<p class="empty">此目录为空</p>""");
        foreach (var item in entries)
        {
            bool folder = item is DirectoryInfo;
            var name = WebUtility.HtmlEncode(item.Name);
            html.Append("""<div class="row">""");
            if (folder || Mime.TryGetContentType(item.Name, out _))
            {
                var href = Uri.EscapeDataString(item.Name) + (folder ? "/" : "");
                html.Append($"""<a class="name{(folder ? " folder" : "")}" href="{href}"><bdi>{name}</bdi></a>""");
            }
            else
            {
                html.Append($"""<span class="name"><span><bdi>{name}</bdi><small>此类型的文件无法打开</small></span></span>""");
            }
            var size = item is FileInfo file ? FormatSize(file.Length) : "—";
            html.Append($"""<time>{item.LastWriteTime:yyyy-MM-dd HH:mm}</time><span class="size">{size}</span></div>""");
        }
        return html.Append("</section></main></body></html>").ToString();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024d * 1024):0.#} MB",
        _ => $"{bytes / (1024d * 1024 * 1024):0.#} GB"
    };
}

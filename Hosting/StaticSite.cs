using System.Runtime.InteropServices;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal static partial class StaticSite
{
    private static readonly FileExtensionContentTypeProvider Mime = new()
    {
        Mappings = { [".mjs"] = "text/javascript", [".webmanifest"] = "application/manifest+json" }
    };
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    internal const FileAttributes Blocked = FileAttributes.Hidden | FileAttributes.System |
                                            FileAttributes.ReparsePoint | FileAttributes.Device;

    // Only a missing index permits listing. An existing but protected index must
    // never expose its siblings, even when the directory itself is readable.
    private static FileAttributes? FindIndex(string directory, bool directoryBrowsing, bool preferHtm, out string file)
    {
        file = Path.Join(directory, preferHtm ? "index.htm" : "index.html");
        try { return File.GetAttributes(file); }
        catch (FileNotFoundException) { file = Path.Join(directory, preferHtm ? "index.html" : "index.htm"); }
        try { return File.GetAttributes(file); }
        catch (FileNotFoundException) when (directoryBrowsing) { return null; }
    }

    public static bool IsAvailable(string root, bool directoryBrowsing, bool preferHtm)
    {
        try
        {
            root = Path.GetFullPath(root);
            if ((File.GetAttributes(root) & (Blocked | FileAttributes.Directory)) != FileAttributes.Directory) return false;
            if (FindIndex(root, directoryBrowsing, preferHtm, out var file) is not { } attributes)
            {
                using var directory = OpenDirectory(root);
                return directory != null;
            }
            if ((attributes & (Blocked | FileAttributes.Directory)) != 0) return false;
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return MatchesOpenedPath(handle, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static async Task ServeAsync(HttpContext context, string root, PathString path, bool spa,
        bool directoryBrowsing = false, string? contentTypeOverride = null, bool preferHtm = false)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.Headers.Allow = "GET, HEAD";
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        response.StatusCode = StatusCodes.Status404NotFound;
        // Kestrel has already decoded the path. Never unescape a second time.
        if (path.Value is not { Length: > 0 } value || value[0] != '/' || value.Contains("//") ||
            !Path.IsPathFullyQualified(root) || !char.IsAsciiLetter(root[0]) || root[1] != ':')
            return;

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(IsUnsafeSegment)) return;

        try
        {
            root = Path.GetFullPath(root);
            var file = root;
            var attributes = File.GetAttributes(root);
            if ((attributes & (Blocked | FileAttributes.Directory)) != FileAttributes.Directory) return;

            try
            {
                foreach (var part in segments)
                {
                    if ((attributes & FileAttributes.Directory) == 0) return;
                    file = Path.Join(file, part);
                    attributes = File.GetAttributes(file);
                    if ((attributes & Blocked) != 0) return;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!value.EndsWith('/'))
                    {
                        var location = request.PathBase.Add(request.Path).ToUriComponent();
                        if (!location.StartsWith('/') || location.StartsWith("//") || location.Contains('\\')) return;
                        response.Redirect(location + "/" + request.QueryString.ToUriComponent(),
                            permanent: true, preserveMethod: true);
                        return;
                    }
                    if (FindIndex(file, directoryBrowsing, preferHtm && segments.Length == 0, out var index) is not { } indexAttributes)
                    {
                        await ServeDirectoryAsync(context, file, segments.Length > 0);
                        return;
                    }
                    file = index;
                    attributes = indexAttributes;
                }
                else if (value.EndsWith('/')) return;
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!spa || !IsHtmlNavigation(request, value)) return;
                attributes = FindIndex(root, false, preferHtm, out file)!.Value;
            }

            if ((attributes & (Blocked | FileAttributes.Directory)) != 0 ||
                !Mime.TryGetContentType(file, out var contentType)) return;

            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!MatchesOpenedPath(stream.SafeFileHandle, file) ||
                (File.GetAttributes(stream.SafeFileHandle) & Blocked) != 0) return;

            var lastModified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers.XContentTypeOptions = "nosniff";
            await TypedResults.File(stream, contentTypeOverride ?? contentType, lastModified: lastModified,
                enableRangeProcessing: true).ExecuteAsync(context);
        }
        catch (Exception ex) when (!response.HasStarted && ex is IOException or UnauthorizedAccessException)
        {
            // Files can disappear during deployment. Do not disclose local filesystem paths.
            response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    private static bool IsHtmlNavigation(HttpRequest request, string path)
    {
        if (Path.HasExtension(path.TrimEnd('/'))) return false;
        if (request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) && mode != "navigate") return false;
        return request.GetTypedHeaders().Accept?.Any(item =>
            item.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) &&
            item.Quality is null or > 0) == true;
    }

    internal static bool IsUnsafeSegment(string name) => name.StartsWith('.') || IsInvalidFileName(name);

    internal static bool IsInvalidFileName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is '.' or ' ' || name.IndexOfAny(InvalidChars) >= 0 ||
            name.Contains("%2f", StringComparison.OrdinalIgnoreCase)) return true;

        // Win32 device names remain reserved even with an extension, e.g. CON.txt.
        var stem = name.AsSpan();
        if (stem.IndexOf('.') is var dot && dot >= 0) stem = stem[..dot].TrimEnd();
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
               (stem.Length == 4 && "0123456789¹²³".Contains(stem[3]) &&
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    // Check the handle we actually serve, including after a directory was swapped or a
    // short (8.3) alias was used. Reopening by name would reintroduce a race.
    internal static unsafe bool MatchesOpenedPath(SafeFileHandle handle, string expected)
    {
        var buffer = new char[expected.Length + 5]; // \\?\ + drive path + NUL
        fixed (char* output = buffer)
        {
            var length = GetFinalPathNameByHandleW(handle, output, (uint)buffer.Length, 0);
            return length == expected.Length + 4 && buffer.AsSpan(0, 4).SequenceEqual(@"\\?\") &&
                   buffer.AsSpan(4, expected.Length).Equals(expected.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        SafeFileHandle file, char* buffer, uint bufferLength, uint flags);
}

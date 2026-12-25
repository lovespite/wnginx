namespace Wnginx;

internal sealed record NewsLink(string Title, string Href);

internal sealed class News(string? directory)
{
    public const string Prefix = "/_wnginx/news/";

    public static string? ResolveDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!ServiceConfig.IsLocalPath(path) || path.Contains('"'))
            throw new ArgumentException("News! 目录需要使用本机路径。");
        return path;
    }

    private static bool IsPage(string name) =>
        name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !StaticSite.IsUnsafeSegment(name);

    public NewsLink[] List()
    {
        if (directory == null) return [];
        try
        {
            var root = new DirectoryInfo(directory);
            if (!root.Exists || (root.Attributes & StaticSite.Blocked) != 0) return [];
            return root.EnumerateFiles("*.html")
                .Where(file => IsPage(file.Name) && (file.Attributes & StaticSite.Blocked) == 0)
                .OrderByDescending(file => file.CreationTimeUtc)
                .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(file => file.Name, StringComparer.Ordinal)
                .Take(12)
                .Select(file => new NewsLink(Path.GetFileNameWithoutExtension(file.Name), Prefix + Uri.EscapeDataString(file.Name)))
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A missing or temporarily unavailable news directory must not break the dashboard.
            return [];
        }
    }

    public Task ServeAsync(HttpContext context, string name)
    {
        if (directory == null || !IsPage(name) || !File.Exists(Path.Join(directory, name)))
        {
            context.Response.StatusCode = 404;
            return Task.CompletedTask;
        }
        // Standalone public documents must not run code with the dashboard's origin.
        context.Response.Headers.ContentSecurityPolicy =
            "sandbox; default-src 'none'; style-src 'unsafe-inline' http: https:; img-src data: http: https:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        return StaticSite.ServeAsync(context, directory, new PathString("/" + name), spa: false,
            contentTypeOverride: "text/html; charset=utf-8");
    }
}

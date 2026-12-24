using System.Text;

namespace Wnginx;

internal static class WebAssets
{
    public static byte[] Read(string path)
    {
        using var stream = typeof(WebAssets).Assembly.GetManifestResourceStream(path)
            ?? throw new FileNotFoundException(path);
        if (path.EndsWith(".html", StringComparison.Ordinal))
        {
            using var reader = new StreamReader(stream);
            var html = reader.ReadToEnd()
                .Replace("{{product}}", ProductInfo.Label)
                .Replace("{{supportEmail}}", ProductInfo.SupportEmail);
            return Encoding.UTF8.GetBytes(html);
        }
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }
}

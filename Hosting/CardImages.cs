using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;

namespace Wnginx;

// Only the URL is retained by the service. Uploads and legacy data URLs use
// the same decoder and are staged until the whole configuration is valid.
internal sealed class CardImages(string directory)
{
    public const string Prefix = "/_wnginx/image/";
    public const int MaxIconKiB = 96;
    public const int MaxIllustrationKiB = 384;
    private const string Folder = "card-images";
    private readonly string _root = Path.Join(directory, Folder);

    public static bool IsReference(string? value) =>
        value != null && value.StartsWith(Prefix, StringComparison.Ordinal) && value.Length >= Prefix.Length + 64 &&
        value.AsSpan(Prefix.Length, 64).IndexOfAnyExcept("0123456789abcdef") < 0 &&
        value.AsSpan(Prefix.Length + 64) is ".png" or ".jpg" or ".webp";

    public static ServiceConfig ExtractUploads(ServiceConfig config, Dictionary<string, byte[]> uploads)
    {
        if (config.CardIcon is null || config.CardIllustration is null)
            throw new ArgumentException("请检查卡片图标和插图。");
        if (!config.CardIcon.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            !config.CardIllustration.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return config;
        return config with
        {
            CardIcon = Decode(config.CardIcon, MaxIconKiB, uploads),
            CardIllustration = Decode(config.CardIllustration, MaxIllustrationKiB, uploads)
        };
    }

    private static string Decode(string source, int limitKiB, Dictionary<string, byte[]> uploads)
    {
        if (!source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return source;
        int comma = source.IndexOf(',');
        string extension = (comma > 0 ? source[..comma] : "") switch
        {
            "data:image/png;base64" => ".png",
            "data:image/jpeg;base64" => ".jpg",
            "data:image/webp;base64" => ".webp",
            _ => throw new ArgumentException("卡片图片仅支持 PNG、JPEG 或 WebP 格式。")
        };
        var encoded = source.AsSpan(comma + 1);
        var limit = limitKiB * 1024;
        if (encoded.Length > (limit + 2) / 3 * 4)
            throw new ArgumentException($"卡片图片不能超过 {limitKiB} KiB。");
        var buffer = new byte[encoded.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(encoded, buffer, out var length) || length > limit || length < 12)
            throw new ArgumentException("无效的图片数据。");
        var bytes = buffer.AsSpan(0, length);
        bool matches = extension switch
        {
            ".png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
            _ => bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)
        };
        if (!matches) throw new ArgumentException("图片数据与文件类型不一致。");
        var url = Prefix + Convert.ToHexStringLower(SHA256.HashData(bytes)) + extension;
        uploads.TryAdd(url, bytes.ToArray());
        return url;
    }

    public void Store(Dictionary<string, byte[]> uploads, List<string> created)
    {
        if (uploads.Count == 0) return;
        Directory.CreateDirectory(_root);
        Files.RejectLink(_root);
        foreach (var (url, bytes) in uploads)
        {
            var path = Path.Join(_root, url[Prefix.Length..]);
            bool exists = File.Exists(path);
            Files.WriteAtomic(path, bytes);
            if (!exists) created.Add(url);
        }
    }

    public void RemoveUnused(string url, ServiceConfig[] current)
    {
        if (!IsReference(url) || current.Any(c => c.UsesImage(url))) return;
        try
        {
            Files.RejectLink(_root);
            File.Delete(Path.Join(_root, url[Prefix.Length..]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"未能清理卡片图片：{e.Message}");
        }
    }

    public async Task ServeAsync(HttpContext context, string url)
    {
        var response = context.Response;
        var file = url[Prefix.Length..];
        try
        {
            await using var stream = Files.OpenAsset(directory, Folder + "/" + file);
            if (stream.Length is < 12 or > MaxIllustrationKiB * 1024)
            {
                response.StatusCode = 404;
                return;
            }
            var type = Path.GetExtension(file) switch
            {
                ".png" => "image/png", ".jpg" => "image/jpeg", _ => "image/webp"
            };
            // Revalidate access on every request, even when the browser has the bytes.
            response.Headers.CacheControl = "private, no-cache";
            var tag = new EntityTagHeaderValue($"\"{Path.GetFileNameWithoutExtension(file)}\"");
            await TypedResults.File(stream, type, entityTag: tag).ExecuteAsync(context);
        }
        catch (Exception e) when (!response.HasStarted && e is IOException or UnauthorizedAccessException)
        {
            response.StatusCode = 404;
        }
    }
}

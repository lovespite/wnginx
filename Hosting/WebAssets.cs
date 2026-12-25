using System.Text;

namespace Wnginx;

// Only construct these from the fixed asset lists, never from a request path.
internal sealed class WebAsset(string relativePath, string contentType)
{
    public async Task ServeAsync(HttpContext context)
    {
        var response = context.Response;
        var head = HttpMethods.IsHead(context.Request.Method);
        if (!head && !HttpMethods.IsGet(context.Request.Method))
        {
            response.Headers.Allow = "GET, HEAD";
            response.StatusCode = 405;
            return;
        }
        try
        {
            await using var stream = Files.OpenAsset(AppContext.BaseDirectory, relativePath);
            response.ContentType = contentType;
            if (relativePath.EndsWith(".html", StringComparison.Ordinal))
            {
                using var reader = new StreamReader(stream);
                var html = (await reader.ReadToEndAsync(context.RequestAborted))
                    .Replace("{{backendVersion}}", ProductInfo.BackendVersion)
                    .Replace("{{supportEmail}}", ProductInfo.SupportEmail);
                response.ContentLength = Encoding.UTF8.GetByteCount(html);
                if (!head) await response.WriteAsync(html, context.RequestAborted);
            }
            else
            {
                response.ContentLength = stream.Length;
                if (!head) await stream.CopyToAsync(response.Body, context.RequestAborted);
            }
        }
        catch (Exception e) when (!response.HasStarted && e is IOException or UnauthorizedAccessException)
        {
            // The frontend may be in the middle of an independent deployment.
            response.StatusCode = 503;
            const string message = "前端资源暂不可用。请检查 Wnginx.exe 同级的 Dashboard 和 Panel 目录后刷新。";
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength = Encoding.UTF8.GetByteCount(message);
            if (!head) await response.WriteAsync(message, context.RequestAborted);
        }
    }
}

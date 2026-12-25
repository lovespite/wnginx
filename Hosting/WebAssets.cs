using System.Security.Cryptography;
using System.Text;

namespace Wnginx;

// Only construct these from the fixed asset lists, never from a request path.
internal sealed class WebAsset(string relativePath, string contentType, bool useNonce = false)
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
                if (useNonce)
                {
                    // The offline guide carries its own style and script. Authorize only those two blocks.
                    var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                    html = html.Replace("{{nonce}}", nonce);
                    response.Headers.ContentSecurityPolicy =
                        $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
                }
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
            const string message = "前端资源暂不可用。请检查 Wnginx.exe 同级的 Dashboard、Panel 和 docs 目录后刷新。";
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength = Encoding.UTF8.GetByteCount(message);
            if (!head) await response.WriteAsync(message, context.RequestAborted);
        }
    }
}

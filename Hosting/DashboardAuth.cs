using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Wnginx;

internal sealed class DashboardAuth : IDisposable
{
    private readonly DomainLogin _login;
    private readonly IdentitySessions _sessions;

    public DashboardAuth(string directory, int port, string? domain)
    {
        _login = new(domain);
        _sessions = new(directory, port, _login.Domain);
    }

    public string? User(HttpRequest request) => _sessions.User(request);

    public async Task HandleAsync(HttpContext context, string action)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        if (action is not ("key" or "login" or "session" or "logout"))
        {
            response.StatusCode = 404;
            return;
        }
        var method = action == "key" ? "GET" : "POST";
        if (request.Method != method)
        {
            response.Headers.Allow = method;
            response.StatusCode = 405;
            return;
        }
        if (method == "POST" && (request.Headers["X-Wnginx"] != "1" || !request.HasJsonContentType() ||
            (request.Headers.TryGetValue("Origin", out var origin) &&
             origin != $"http://{request.Host}" && origin != $"https://{request.Host}")))
        {
            response.StatusCode = 403;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = 4096;
        try
        {
            if (action == "key")
            {
                var key = _login.Issue(context.Connection.RemoteIpAddress!);
                await response.WriteAsJsonAsync(key, AppJson.Default.LoginKey, null, ct);
                return;
            }
            if (action == "login")
            {
                var body = await JsonSerializer.DeserializeAsync(request.Body, AppJson.Default.EncryptedLogin, ct)
                    ?? throw new JsonException();
                var user = await _login.VerifyAsync(context.Connection.RemoteIpAddress!, body.Encrypted, ct);
                await response.WriteAsJsonAsync(_sessions.Login(context, user, body.Remember),
                    AppJson.Default.DashboardIdentity, null, ct);
                return;
            }

            var session = await JsonSerializer.DeserializeAsync(request.Body, AppJson.Default.SessionRequest, ct)
                ?? throw new JsonException();
            if (action == "logout")
            {
                _sessions.Logout(context, session.Token);
                response.StatusCode = 204;
            }
            else if (_login.DisabledReason == null && _sessions.Restore(context, session.Token) is { } name)
                await response.WriteAsJsonAsync(new DashboardIdentity(name, null), AppJson.Default.DashboardIdentity, null, ct);
            else await Error(context, 401, "请先登录。");
        }
        catch (Exception ex) when (!response.HasStarted && !ct.IsCancellationRequested)
        {
            // Never return credentials, exception text, file paths or directory details.
            if (ex is LoginFailure error) await Error(context, error.Status, error.Message);
            else if (ex is BadHttpRequestException bad) await Error(context, bad.StatusCode, "登录请求无效。");
            else if (ex is JsonException or FormatException or CryptographicException)
                await Error(context, 400, "登录请求无效或已过期，请重新登录。");
            else await Error(context, 503, "身份验证服务暂不可用，请稍后重试。");
        }
    }

    private static Task Error(HttpContext context, int code, string message)
    {
        context.Response.StatusCode = code;
        return context.Response.WriteAsJsonAsync(new ApiError(message, false), AppJson.Default.ApiError,
            null, context.RequestAborted);
    }

    public void Dispose()
    {
        _login.Dispose();
        _sessions.Dispose();
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;

namespace Wnginx;

internal sealed class DashboardAuth : IDisposable
{
    private readonly string _domain;
    private readonly IdentitySessions _sessions;
    private readonly Lazy<LoginEncryption> _encryption = new(() => new LoginEncryption());
    private readonly SemaphoreSlim _validating = new(4);
    private readonly PartitionedRateLimiter<IPAddress> _attempts =
        PartitionedRateLimiter.Create<IPAddress, IPAddress>(ip =>
            RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 24, Window = TimeSpan.FromMinutes(1)
            }));

    public DashboardAuth(string directory, int port, string? domain)
    {
        _domain = domain?.Trim() ?? "";
        _sessions = new(directory, port, _domain);
    }

    public string? User(HttpRequest request) => _sessions.User(request);

    // The client may supply DOMAIN\user or user@example.com. Only the
    // configured domain is authoritative, including for non-browser clients.
    public static string? AccountName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Any(char.IsControl) || input.Contains('/')) return null;
        var parts = input.Trim().Split('\\');
        if (parts.Length > 2 || (parts.Length == 2 && (parts[0].Length == 0 || parts[0].Contains('@')))) return null;
        var address = parts[^1].Split('@');
        if (address.Length > 2 || (address.Length == 2 && address[1].Length == 0)) return null;
        var name = address[0].Trim();
        return name.Length is > 0 and <= 256 ? name : null;
    }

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
            if (action is "key" or "login")
            {
                if (_domain.Length == 0)
                {
                    await Error(context, 503, "尚未配置登录域，请联系管理员设置 WNGINX_LDAP_DOMAIN。");
                    return;
                }
                using var attempt = _attempts.AttemptAcquire(context.Connection.RemoteIpAddress!);
                if (!attempt.IsAcquired)
                {
                    await Error(context, 429, "登录请求过于频繁，请稍后重试。");
                    return;
                }
                if (action == "key")
                    await response.WriteAsJsonAsync(_encryption.Value.Issue(), AppJson.Default.LoginKey, null, ct);
                else await LoginAsync(context);
                return;
            }

            var session = await JsonSerializer.DeserializeAsync(request.Body, AppJson.Default.SessionRequest, ct)
                ?? throw new JsonException();
            if (action == "logout")
            {
                _sessions.Logout(context, session.Token);
                response.StatusCode = 204;
            }
            else if (_domain.Length != 0 && _sessions.Restore(context, session.Token) is { } name)
                await response.WriteAsJsonAsync(new DashboardIdentity(name, null), AppJson.Default.DashboardIdentity, null, ct);
            else await Error(context, 401, "请先登录。");
        }
        catch (Exception ex) when (!response.HasStarted && !ct.IsCancellationRequested)
        {
            // Never return credentials, exception text, file paths or directory details.
            if (ex is BadHttpRequestException bad) await Error(context, bad.StatusCode, "登录请求无效。");
            else if (ex is JsonException or FormatException or CryptographicException)
                await Error(context, 400, "登录请求无效或已过期，请重新登录。");
            else await Error(context, 503, "身份验证服务暂不可用，请稍后重试。");
        }
    }

    private async Task LoginAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var body = await JsonSerializer.DeserializeAsync(context.Request.Body, AppJson.Default.EncryptedLogin, ct)
            ?? throw new JsonException();
        var credentials = _encryption.Value.Decrypt(body.Encrypted) ?? throw new JsonException();
        var name = AccountName(credentials.UserName);
        if (name == null || string.IsNullOrEmpty(credentials.Password) ||
            credentials.Password.Contains('\0'))
        {
            await Error(context, 400, "请填写有效的域账号和密码。");
            return;
        }
        if (!_validating.Wait(0))
        {
            await Error(context, 429, "身份验证服务繁忙，请稍后重试。");
            return;
        }
        bool valid;
        try
        {
            valid = await Task.Run(() => WindowsAuthenticator.ValidateCredentials(_domain, name, credentials.Password), ct);
        }
        finally { _validating.Release(); }
        ct.ThrowIfCancellationRequested();
        if (!valid)
        {
            await Error(context, 401, "账号或密码不正确。");
            return;
        }
        await context.Response.WriteAsJsonAsync(_sessions.Login(context, name, body.Remember),
            AppJson.Default.DashboardIdentity, null, ct);
    }

    private static Task Error(HttpContext context, int code, string message)
    {
        context.Response.StatusCode = code;
        return context.Response.WriteAsJsonAsync(new ApiError(message, false), AppJson.Default.ApiError,
            null, context.RequestAborted);
    }

    public void Dispose()
    {
        _attempts.Dispose();
        _validating.Dispose();
        _sessions.Dispose();
        if (_encryption.IsValueCreated) _encryption.Value.Dispose();
    }
}

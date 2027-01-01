using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Wnginx;

internal sealed class LoginFailure(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

// Dashboard sessions and one-off upgrade approvals share validation rules but
// have separate keys, single-use challenges, rate limits and concurrency limits.
internal sealed class DomainLogin(string? domain, bool ldapOnly = false) : IDisposable
{
    public string Domain { get; } = domain?.Trim() ?? "";
    public string? DisabledReason => Domain.Length == 0
        ? "尚未配置登录域，请联系管理员设置 WNGINX_LDAP_DOMAIN。"
        : ldapOnly && Domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            ? "系统升级需验证 LDAP 账号，请将 WNGINX_LDAP_DOMAIN 设置为登录域，不能使用本机名。"
            : null;

    private readonly Lazy<LoginEncryption> _encryption = new(() => new LoginEncryption());
    private readonly SemaphoreSlim _validating = new(4);
    private readonly PartitionedRateLimiter<IPAddress> _attempts =
        PartitionedRateLimiter.Create<IPAddress, IPAddress>(ip =>
            RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 24, Window = TimeSpan.FromMinutes(1)
            }));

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

    public void RequireConfigured()
    {
        if (DisabledReason is { } reason) throw new LoginFailure(503, reason);
    }

    private void CheckLimit(IPAddress remote)
    {
        RequireConfigured();
        using var attempt = _attempts.AttemptAcquire(remote);
        if (!attempt.IsAcquired) throw new LoginFailure(429, "登录请求过于频繁，请稍后重试。");
    }

    public LoginKey Issue(IPAddress remote, string scope = "")
    {
        CheckLimit(remote);
        try { return _encryption.Value.Issue(scope); }
        catch (Exception) { throw new LoginFailure(503, "无法创建登录公钥，请稍后重试。"); }
    }

    public async Task<string> VerifyAsync(IPAddress remote, string? encrypted, CancellationToken ct, string scope = "")
    {
        CheckLimit(remote);
        LoginCredentials credentials;
        try { credentials = _encryption.Value.Decrypt(encrypted, scope) ?? throw new JsonException(); }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException)
        {
            throw new LoginFailure(400, "登录请求无效或已过期，请重新登录。");
        }
        var name = AccountName(credentials.UserName);
        if (name == null || string.IsNullOrEmpty(credentials.Password) || credentials.Password.Contains('\0'))
            throw new LoginFailure(400, "请填写有效的域账号和密码。");
        if (!_validating.Wait(0)) throw new LoginFailure(429, "身份验证服务繁忙，请稍后重试。");
        bool valid;
        try
        {
            valid = await Task.Run(() => WindowsAuthenticator.ValidateCredentials(Domain, name, credentials.Password), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new LoginFailure(503, "身份验证服务暂不可用，请稍后重试。");
        }
        finally { _validating.Release(); }
        ct.ThrowIfCancellationRequested();
        // A failed secondary check must not prompt for the panel's Basic credentials again.
        if (!valid) throw new LoginFailure(ldapOnly ? 403 : 401, "账号或密码不正确。");
        return name;
    }

    public void Dispose()
    {
        _attempts.Dispose();
        _validating.Dispose();
        if (_encryption.IsValueCreated) _encryption.Value.Dispose();
    }
}

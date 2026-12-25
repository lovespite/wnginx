using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace Wnginx;

internal sealed record SessionRequest(string? Token);
internal sealed record DashboardIdentity(string UserName, string? Token);

// Only a digest of a remembered ticket is stored on disk. The navigation
// cookie is a separate process-local handle, never the saved ticket.
internal sealed class IdentitySessions(string directory, int port, string domain) : IDisposable
{
    private sealed record Session(string UserName, string? File);
    public const string CookiePrefix = "wnginx.session.";
    private readonly string _folder = Path.Join(directory, "identities");
    private readonly string _cookie = CookiePrefix + port;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly MemoryCache _active = new(new MemoryCacheOptions());
    private readonly Lock _gate = new();

    private static bool IsToken(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private string TicketFile(string token) => Path.Join(_folder, Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(domain.ToUpperInvariant() + "\n" + token))) + ".txt");

    // Multiple tabs restoring the same ticket share one revocable session.
    private string Handle(string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes(token)));

    private static CookieOptions Options(HttpRequest request) => new()
    {
        Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax,
        Secure = request.IsHttps || request.Headers.Origin == $"https://{request.Host}"
    };

    public string? User(HttpRequest request) =>
        request.Cookies[_cookie] is { } id ? _active.Get<Session>(id)?.UserName : null;

    private void Start(HttpContext context, string? token, Session session)
    {
        var id = token == null ? NewToken() : Handle(token);
        _active.Set(id, session, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromDays(1) });
        context.Response.Cookies.Append(_cookie, id, Options(context.Request));
    }

    public DashboardIdentity Login(HttpContext context, string userName, bool remember)
    {
        lock (_gate)
        {
            var token = remember ? NewToken() : null;
            var file = token == null ? null : TicketFile(token);
            if (file != null)
            {
                Directory.CreateDirectory(_folder);
                Files.RejectLink(_folder);
                Files.WriteAtomic(file, Encoding.UTF8.GetBytes(userName));
            }
            RevokeCurrent(context.Request);
            Start(context, token, new(userName, file));
            return new(userName, token);
        }
    }

    public string? Restore(HttpContext context, string? token)
    {
        if (token == null) return User(context.Request);
        if (!IsToken(token)) return null;
        lock (_gate)
        {
            var file = TicketFile(token);
            if (!File.Exists(file)) return null;
            Files.RejectLink(_folder);
            Files.RejectLink(file);
            var userName = File.ReadAllText(file);
            if (DashboardAuth.AccountName(userName) != userName) return null;
            Start(context, token, new(userName, file));
            return userName;
        }
    }

    private void RevokeCurrent(HttpRequest request)
    {
        if (request.Cookies[_cookie] is not { } id || _active.Get<Session>(id) is not { } session) return;
        if (session.File != null) File.Delete(session.File);
        _active.Remove(id);
    }

    public void Logout(HttpContext context, string? token)
    {
        lock (_gate)
        {
            RevokeCurrent(context.Request);
            if (token != null && IsToken(token))
            {
                if (Directory.Exists(_folder)) File.Delete(TicketFile(token));
                _active.Remove(Handle(token));
            }
            context.Response.Cookies.Delete(_cookie, Options(context.Request));
        }
    }

    public void Dispose() => _active.Dispose();
}

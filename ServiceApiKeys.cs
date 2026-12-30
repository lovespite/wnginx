using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace Wnginx;

internal sealed record ApiKeyRequest(string PathPattern, string? Note = null);
internal sealed record ApiKeyInfo(string Id, string MaskedKey, string PathPattern, string Note, DateTimeOffset CreatedAt);
internal sealed record IssuedApiKey(string Key, ApiKeyInfo Info);
internal sealed record StoredApiKey(string ServiceId, ApiKeyInfo Info)
{
    public const string Prefix = "wsk-";
    public const int SecretBytes = 32;

    // Use the same decoded, case-sensitive path as routing, before stripping the prefix.
    // Refuse residual escapes that another decoder might turn into path separators or dots.
    public bool Allows(ServiceConfig service, string path) =>
        ServiceId == service.Id && !service.Redirect && !path.Contains('%') &&
        FileSystemName.MatchesSimpleExpression(Info.PathPattern, path, ignoreCase: false);
}

internal sealed partial class Services
{
    // Writers share the service lock so issuance cannot race deletion. The gateway
    // reads a snapshot indexed by digest, without taking a lock or reading the disk.
    private readonly string _apiKeyFile;
    private volatile Dictionary<string, StoredApiKey> _apiKeys;

    private static string Digest(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key)));

    private static bool ValidPattern(string? path) =>
        path is { Length: > 0 and <= 512 } && path.StartsWith('/') && !Dashboard.IsReserved(path) &&
        !path.Contains("//") && path.IndexOfAny(['?', '#', '%', '\\']) < 0 &&
        !path.Any(char.IsControl) && !path.Split('/').Any(segment => segment is "." or "..");

    private static bool ValidNote(string? note) => note is { Length: <= 200 } && !note.Any(char.IsControl);

    private static Dictionary<string, StoredApiKey> LoadApiKeys(string file)
    {
        var keys = Files.Load(file, AppJson.Default.ApiKeyStore, []);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (digest, stored) in keys)
        {
            if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower) ||
                stored?.Info is not { } info || !Guid.TryParseExact(stored.ServiceId, "N", out _) ||
                !Guid.TryParseExact(info.Id, "N", out _) || !ids.Add(info.Id) ||
                info.MaskedKey is not { Length: 11 } || !info.MaskedKey.StartsWith(StoredApiKey.Prefix, StringComparison.Ordinal) ||
                info.MaskedKey[5] != '…' || !ValidPattern(info.PathPattern) || !ValidNote(info.Note))
                throw new InvalidDataException("api-keys.json 中的 API Key 配置无效。");
        }
        return keys;
    }

    private void SaveApiKeys(Dictionary<string, StoredApiKey> next)
    {
        Files.Save(_apiKeyFile, AppJson.Default.ApiKeyStore, next);
        _apiKeys = next;
    }

    public ApiKeyInfo[] ListApiKeys(string id)
    {
        lock (_gate)
        {
            Find(id);
            return _apiKeys.Values.Where(k => k.ServiceId == id).Select(k => k.Info)
                .OrderByDescending(k => k.CreatedAt).ToArray();
        }
    }

    public IssuedApiKey IssueApiKey(string id, ApiKeyRequest request)
    {
        lock (_gate)
        {
            var service = Find(id);
            if (service.Redirect) throw new ArgumentException("端口直达无法校验后续请求，请改用路径代理。");
            if (!ValidPattern(request.PathPattern) || !Mount.Matches(service.Prefix, request.PathPattern))
                throw new ArgumentException("请填写本应用前缀下的完整路径，最多 512 个字符。可用 * 通配，不能包含查询、片段、转义或相对路径。");
            var note = request.Note ?? "";
            if (!ValidNote(note)) throw new ArgumentException("备注最多 200 个字符，不能包含换行或控制字符。");

            var key = StoredApiKey.Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(StoredApiKey.SecretBytes));
            var info = new ApiKeyInfo(Guid.NewGuid().ToString("N"), key[..5] + "…" + key[^5..],
                request.PathPattern, note.Trim(), DateTimeOffset.UtcNow);
            var next = new Dictionary<string, StoredApiKey>(_apiKeys);
            next.Add(Digest(key), new(id, info));
            SaveApiKeys(next);
            return new(key, info);
        }
    }

    public void RevokeApiKey(string id, string keyId)
    {
        lock (_gate)
        {
            Find(id);
            RemoveApiKeys(id, keyId);
        }
    }

    private void RemoveApiKeys(string id, string? keyId = null)
    {
        var next = _apiKeys.Where(p => p.Value.ServiceId != id ||
            (keyId != null && p.Value.Info.Id != keyId)).ToDictionary();
        if (next.Count != _apiKeys.Count) SaveApiKeys(next);
        else if (keyId != null) throw new KeyNotFoundException("此应用的 API Key 不存在或已撤销。");
    }

    public StoredApiKey? LookupApiKey(string key) =>
        key.Length == StoredApiKey.Prefix.Length + 2 * StoredApiKey.SecretBytes &&
        key.StartsWith(StoredApiKey.Prefix, StringComparison.Ordinal)
            ? _apiKeys.GetValueOrDefault(Digest(key)) : null;
}

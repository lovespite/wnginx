using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Wnginx;

internal sealed record LoginKey(string Certificate, string PublicKey, string Challenge, int MaxBytes);
internal sealed record EncryptedLogin(string Encrypted, bool Remember = true);
internal sealed record LoginCredentials(string Challenge, string UserName, string Password);

// A login certificate is private to this process. It is unrelated to the
// long-lived, revocable login tickets and is never written to the installation.
internal sealed class LoginEncryption : IDisposable
{
    private readonly RSA _rsa = RSA.Create(4096);
    private readonly MemoryCache _challenges = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly LoginKey _key;
    private readonly Lock _gate = new();

    public LoginEncryption()
    {
        var request = new CertificateRequest("CN=Wnginx Dashboard Login", _rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        _key = new(certificate.ExportCertificatePem(), Convert.ToBase64String(_rsa.ExportSubjectPublicKeyInfo()),
            "", _rsa.KeySize / 8 - 2 * SHA256.HashSizeInBytes - 2);
    }

    public LoginKey Issue(string scope)
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        _challenges.Set(challenge, scope, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2), Size = 1
        });
        return _key with { Challenge = challenge };
    }

    public LoginCredentials? Decrypt(string? encrypted, string scope)
    {
        if (string.IsNullOrEmpty(encrypted)) return null;
        var ciphertext = Convert.FromBase64String(encrypted);
        if (ciphertext.Length != _rsa.KeySize / 8) return null;
        lock (_gate)
        {
            var clear = _rsa.Decrypt(ciphertext, RSAEncryptionPadding.OaepSHA256);
            try
            {
                var credentials = JsonSerializer.Deserialize(clear, AppJson.Default.LoginCredentials);
                if (credentials?.Challenge is not { } challenge ||
                    !_challenges.TryGetValue<string>(challenge, out var expected) || expected != scope)
                    return null;
                _challenges.Remove(challenge);
                return credentials;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
    }

    public void Dispose()
    {
        _challenges.Dispose();
        _rsa.Dispose();
    }
}

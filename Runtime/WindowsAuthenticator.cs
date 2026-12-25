using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

internal static partial class WindowsAuthenticator
{
    public static bool ValidateCredentials(string domain, string userName, string password)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(userName) ||
            string.IsNullOrEmpty(password) || password.Contains('\0')) return false;

        // PrincipalContext uses ADSI/COM for the machine context. Use the
        // Windows network logon API directly in the Native AOT executable.
        if (domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            const int Network = 3, DefaultProvider = 0;
            var result = LogonUserW(userName, ".", password, Network, DefaultProvider, out var token);
            token.Dispose();
            return result != 0;
        }

        using var ldap = new LdapConnection(new LdapDirectoryIdentifier(domain))
        {
            AuthType = AuthType.Negotiate, Timeout = TimeSpan.FromSeconds(12)
        };
        ldap.SessionOptions.ProtocolVersion = 3;
        ldap.SessionOptions.Signing = true;
        ldap.SessionOptions.Sealing = true;
        try
        {
            ldap.Bind(new NetworkCredential(userName, password, domain));
            return true;
        }
        catch (LdapException ex) when (ex.ErrorCode == 49) { return false; } // LDAP_INVALID_CREDENTIALS
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LogonUserW(string userName, string domain, string password, int logonType,
        int provider, out SafeAccessTokenHandle token);
}

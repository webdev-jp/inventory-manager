using System.DirectoryServices.Protocols;
using System.Net;

namespace InventoryManager.Core.Ad;

/// <summary>
/// Checks a username/password against a domain controller with a real LDAP bind. Replaces the ADSI
/// DirectoryEntry("LDAP://domain") + NativeObject check, which Maintainer' security review (2026-11-23) showed
/// accepting ANY password - a real account with a wrong password and an account that does not exist both
/// "validated" (the DC logged the failed logon, ADSI still returned an object). A bind through
/// LdapConnection makes the server answer for the credential, and it answers 49 for a bad one.
///
/// Order: LDAPS (636, simple bind - the server checks the password, nothing on the client can skip it).
/// Only when LDAPS itself cannot be used (unreachable, certificate problem) does it try a signed and
/// sealed Negotiate bind, which also gets a real server answer. A credential the server REJECTS is never
/// retried another way, and anything unexpected counts as "not valid" (fail closed).
/// </summary>
public static class LdapCredentialValidator
{
    public enum BindOutcome { Accepted, Rejected, Unavailable }

    /// <summary>LDAP result codes meaning the server looked at the credential and refused it (or refused to
    /// bind that way): invalidCredentials (also covers locked/disabled/expired/wrong-password data codes),
    /// inappropriateAuthentication, insufficientAccess.</summary>
    internal static BindOutcome ClassifyBindError(int ldapErrorCode) => ldapErrorCode switch
    {
        49 or 48 or 50 => BindOutcome.Rejected,
        _ => BindOutcome.Unavailable,   // server down (81), connect error (91), timeout (85), unwilling (53), TLS trouble ...
    };

    public static bool Validate(string domain, string username, string password) =>
        Validate(domain, username, password, () => ResolveServer(domain), BindOnce);

    internal static bool Validate(string domain, string username, string password, Func<string> resolveServer, Func<string, string, string, int, BindOutcome> bind)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) return false;   // blank password = anonymous bind
        var user = username.Contains('\\') ||username.Contains('@') ? username : $"{username}@{domain}";
        var server = resolveServer();
        var secure = bind(server, user, password, 636);
        if (secure == BindOutcome.Accepted) return true;
        if (secure == BindOutcome.Rejected) return false;
        return bind(server, user, password, 389) == BindOutcome.Accepted;   // LDAPS unusable: signed + sealed Negotiate
    }

    /// <summary>One domain controller for the whole check (its name matches its LDAPS certificate); the plain domain name if
    /// the RootDSE read fails.</summary>
    private static string ResolveServer(string domain)
    {
        try
        {
            using var rootDse = new System.DirectoryServices.DirectoryEntry($"LDAP://{domain}/RootDSE");
            var host = rootDse.Properties["dnsHostName"].Value?.ToString();
            if (!string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host) == UriHostNameType.Dns) return host;
        }
        catch { }
        return domain;
    }

    private static BindOutcome BindOnce(string server, string user, string password, int port)
    {
        try
        {
            var secureSocket = port == 636;
            using var connection = new LdapConnection(new LdapDirectoryIdentifier(server, port))
            {
                AuthType = secureSocket ? AuthType.Basic : AuthType.Negotiate,
                Timeout = TimeSpan.FromSeconds(15),
                Credential = new NetworkCredential(user, password),
            };
            connection.SessionOptions.ProtocolVersion = 3;
            if (secureSocket) connection.SessionOptions.SecureSocketLayer = true;
            else { connection.SessionOptions.Signing = true; connection.SessionOptions.Sealing = true; }
            connection.Bind();
            return IsAuthenticated(connection) ? BindOutcome.Accepted : BindOutcome.Rejected;
        }
        catch (LdapException ex) { return ClassifyBindError(ex.ErrorCode); }
        catch { return BindOutcome.Unavailable; }
    }

    /// <summary>Belt and braces after a successful bind: ask the server who we are (RFC 4532 "Who am I?"). An empty or
    /// anonymous answer means the bind did not authenticate this credential. A server that doesn't support the operation
    /// leaves the (already server-verified) bind result standing.</summary>
    private static bool IsAuthenticated(LdapConnection connection)
    {
        try
        {
            var response = (ExtendedResponse)connection.SendRequest(new ExtendedRequest("1.3.6.1.4.1.4203.1.11.3"));
            var who = response.ResponseValue is { Length: > 0 } bytes ? System.Text.Encoding.UTF8.GetString(bytes).Trim() : "";
            return who.Length > 0 && !who.Equals("anonymous", StringComparison.OrdinalIgnoreCase) && !who.Equals("dn:", StringComparison.OrdinalIgnoreCase);
        }
        catch (DirectoryOperationException) { return true; }
        catch (LdapException) { return true; }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace InventoryManager.Core.Security;

public sealed record SharePointSessionSnapshot(string SessionId, string Account, string TenantId, string AdminUrl, string AdminToken, string MyToken, DateTimeOffset TokenExpiresUtc, DateTimeOffset SessionUntilUtc);

/// <summary>
/// The SharePoint twin of <see cref="GraphSessionCache"/> (Maintainer, 2026-10-30), so the offboarding tool doesn't ask for a
/// separate SharePoint sign-in in every window. A SharePoint sign-in is two access tokens - one for the tenant admin site
/// (https://TENANT-admin.sharepoint.com) and one for the OneDrive host (https://TENANT-my.sharepoint.com) - because SharePoint
/// tokens are audience-specific. Same rules as Exchange and Graph: ONE account per app/operator session, access tokens only
/// (never a refresh token or browser cookie), memory only (protected for this Windows account), and a fixed, non-sliding
/// 30-minute limit that using the session never extends and that never outlives the earlier-expiring token.
/// </summary>
public sealed partial class SharePointSessionCache : IDisposable
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    [GeneratedRegex(@"^https://[a-z0-9][a-z0-9-]{0,62}-admin\.sharepoint\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex AdminUrlPattern();

    private readonly object _gate = new();
    private readonly Timer _expiry;
    private byte[]? _protectedAdmin;
    private byte[]? _protectedMy;
    private SharePointSessionSnapshot? _metadata;
    private bool _disposed;

    public SharePointSessionCache() => _expiry = new Timer(_ => { lock (_gate) Expire(); }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    public static bool IsValidAdminUrl(string? url) => url is not null && AdminUrlPattern().IsMatch(url);

    public SharePointSessionSnapshot? Get(string account = "", string tenantId = "")
    {
        lock (_gate)
        {
            Expire();
            if (_disposed || _metadata is null || _protectedAdmin is null || _protectedMy is null
                || (!string.IsNullOrWhiteSpace(account) && !string.Equals(account, _metadata.Account, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(tenantId) && !string.Equals(tenantId, _metadata.TenantId, StringComparison.OrdinalIgnoreCase))) return null;
            var admin = ProtectedData.Unprotect(_protectedAdmin, null, DataProtectionScope.CurrentUser);
            var my = ProtectedData.Unprotect(_protectedMy, null, DataProtectionScope.CurrentUser);
            try { return _metadata with { AdminToken = Encoding.UTF8.GetString(admin), MyToken = Encoding.UTF8.GetString(my) }; }
            finally { CryptographicOperations.ZeroMemory(admin); CryptographicOperations.ZeroMemory(my); }
        }
    }

    /// <summary>Who is signed in and until when - never a token - for the menu.</summary>
    public (string Account, DateTimeOffset UntilUtc)? Status()
    {
        lock (_gate)
        {
            Expire();
            return _disposed || _metadata is null ? null : (_metadata.Account, _metadata.SessionUntilUtc);
        }
    }

    public SharePointSessionSnapshot Store(string account, string tenantId, string adminUrl, string adminToken, string myToken, DateTimeOffset tokenExpiresUtc)
    {
        if (string.IsNullOrWhiteSpace(account) || account.Length > 320 || !Guid.TryParse(tenantId, out _)
            || !IsValidAdminUrl(adminUrl)
            || adminToken.Length is < 32 or > 24000 || myToken.Length is < 32 or > 24000)
            throw new InvalidOperationException("Invalid SharePoint session metadata.");
        var now = DateTimeOffset.UtcNow;
        var until = now.Add(Lifetime);
        if (tokenExpiresUtc.AddMinutes(-1) < until) until = tokenExpiresUtc.AddMinutes(-1);
        if (until <= now) throw new InvalidOperationException("The SharePoint token has already expired or is too close to expiry.");
        var admin = Encoding.UTF8.GetBytes(adminToken);
        var my = Encoding.UTF8.GetBytes(myToken);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ClearCore();
                _protectedAdmin = ProtectedData.Protect(admin, null, DataProtectionScope.CurrentUser);
                _protectedMy = ProtectedData.Protect(my, null, DataProtectionScope.CurrentUser);
                _metadata = new(Guid.NewGuid().ToString("N"), account, tenantId, adminUrl.ToLowerInvariant(), "", "", tokenExpiresUtc, until);
                return _metadata;
            }
        }
        finally { CryptographicOperations.ZeroMemory(admin); CryptographicOperations.ZeroMemory(my); }
    }

    public void Clear() { lock (_gate) ClearCore(); }
    public bool IsValid(string sessionId) { lock (_gate) { Expire(); return !_disposed && _metadata is not null && _metadata.SessionId == sessionId; } }
    private void Expire() { if (_metadata is not null && DateTimeOffset.UtcNow >= _metadata.SessionUntilUtc) ClearCore(); }
    private void ClearCore()
    {
        if (_protectedAdmin is not null) CryptographicOperations.ZeroMemory(_protectedAdmin);
        if (_protectedMy is not null) CryptographicOperations.ZeroMemory(_protectedMy);
        _protectedAdmin = null; _protectedMy = null; _metadata = null;
    }
    public void Dispose() { _expiry.Dispose(); lock (_gate) { _disposed = true; ClearCore(); } }
}

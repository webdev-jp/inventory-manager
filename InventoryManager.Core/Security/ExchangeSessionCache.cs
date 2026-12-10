using System.Security.Cryptography;
using System.Text;

namespace InventoryManager.Core.Security;

public sealed record ExchangeSessionSnapshot(string SessionId, string Account, string TenantId, string AccessToken, DateTimeOffset TokenExpiresUtc, DateTimeOffset SessionUntilUtc);

/// <summary>One Exchange account per app/operator session. Memory only; fixed, non-sliding limit.</summary>
public sealed class ExchangeSessionCache : IDisposable
{
    private readonly object _gate = new();
    private readonly Timer _expiry;
    private byte[]? _protectedToken;
    private ExchangeSessionSnapshot? _metadata;
    private bool _disposed;
    public ExchangeSessionCache() => _expiry = new Timer(_ => { lock (_gate) Expire(); }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    public ExchangeSessionSnapshot? Get(string account, string tenantId = "")
    {
        lock (_gate)
        {
            Expire();
            if (_disposed || _metadata is null || _protectedToken is null || (!string.IsNullOrWhiteSpace(account) && !string.Equals(account, _metadata.Account, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(tenantId) && !string.Equals(tenantId, _metadata.TenantId, StringComparison.OrdinalIgnoreCase))) return null;
            var plain = ProtectedData.Unprotect(_protectedToken, null, DataProtectionScope.CurrentUser);
            try { return _metadata with { AccessToken = Encoding.UTF8.GetString(plain) }; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }
    /// <summary>Who is signed in and until when - never the token - for the menu.</summary>
    public (string Account, DateTimeOffset UntilUtc)? Status()
    {
        lock (_gate)
        {
            Expire();
            return _disposed || _metadata is null ? null : (_metadata.Account, _metadata.SessionUntilUtc);
        }
    }
    public ExchangeSessionSnapshot Store(string account, string tenantId, string token, DateTimeOffset tokenExpiresUtc)
    {
        if (string.IsNullOrWhiteSpace(account) || !Guid.TryParse(tenantId, out _) || token.Length is < 32 or > 24000)
            throw new InvalidOperationException("Invalid Exchange session metadata.");
        var now = DateTimeOffset.UtcNow;
        var until = now.AddMinutes(30);
        if (tokenExpiresUtc.AddMinutes(-1) < until) until = tokenExpiresUtc.AddMinutes(-1);
        if (until <= now) throw new InvalidOperationException("The Exchange token has already expired or is too close to expiry.");
        var plain = Encoding.UTF8.GetBytes(token);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ClearCore();
                _protectedToken = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                _metadata = new(Guid.NewGuid().ToString("N"), account, tenantId, "", tokenExpiresUtc, until);
                return _metadata;
            }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Clear() { lock (_gate) ClearCore(); }
    public bool IsValid(string sessionId) { lock (_gate) { Expire(); return !_disposed && _metadata is not null && _metadata.SessionId == sessionId; } }
    private void Expire() { if (_metadata is not null && DateTimeOffset.UtcNow >= _metadata.SessionUntilUtc) ClearCore(); }
    private void ClearCore()
    {
        if (_protectedToken is not null) CryptographicOperations.ZeroMemory(_protectedToken);
        _protectedToken = null; _metadata = null;
    }
    public void Dispose() { _expiry.Dispose(); lock (_gate) { _disposed = true; ClearCore(); } }
}

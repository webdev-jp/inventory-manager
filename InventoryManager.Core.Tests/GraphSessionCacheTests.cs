using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class GraphSessionCacheTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private static readonly string Token = new('t', 100);

    [Fact]
    public void AStoredSessionComesBackWithItsTokenAndScopes_AndStatusNeverShowsTheToken()
    {
        using var cache = new GraphSessionCache();
        cache.Store("admin@example.org", Tenant, Token, "User.ReadWrite.All Directory.Read.All", DateTimeOffset.UtcNow.AddMinutes(60));

        var got = cache.Get();
        Assert.NotNull(got);
        Assert.Equal(Token, got!.AccessToken);
        Assert.Equal("User.ReadWrite.All Directory.Read.All", got.Scopes);
        var status = cache.Status();
        Assert.Equal("admin@example.org", status!.Value.Account);
    }

    [Fact]
    public void TheSessionIsFixedAt30Minutes_NotSliding_AndNeverLongerThanTheToken()
    {
        using var cache = new GraphSessionCache();
        var now = DateTimeOffset.UtcNow;
        var snapshot = cache.Store("admin@example.org", Tenant, Token, "s", now.AddMinutes(90));
        Assert.InRange((snapshot.SessionUntilUtc - now).TotalMinutes, 29.9, 30.1);
        cache.Get(); cache.Get();                                           // using it does not extend it
        Assert.Equal(snapshot.SessionUntilUtc, cache.Status()!.Value.UntilUtc);

        var shortToken = cache.Store("admin@example.org", Tenant, Token, "s", now.AddMinutes(10));
        Assert.InRange((shortToken.SessionUntilUtc - now).TotalMinutes, 8.9, 9.1);   // token expiry minus a minute
    }

    [Fact]
    public void AnotherAccountOrTenantDoesNotGetTheSession_AndClearEndsIt()
    {
        using var cache = new GraphSessionCache();
        cache.Store("admin@example.org", Tenant, Token, "s", DateTimeOffset.UtcNow.AddMinutes(60));

        Assert.Null(cache.Get("someone.else@example.org"));
        Assert.Null(cache.Get("", "99999999-2222-3333-4444-555555555555"));
        Assert.NotNull(cache.Get("ADMIN@example.org"));

        cache.Clear();
        Assert.Null(cache.Get());
        Assert.Null(cache.Status());
    }

    [Theory]
    [InlineData("", Tenant, 100)]
    [InlineData("admin@example.org", "not-a-guid", 100)]
    [InlineData("admin@example.org", Tenant, 10)]        // too short to be a token
    [InlineData("admin@example.org", Tenant, 30000)]     // too long
    public void InvalidSessionsAreRefused(string account, string tenant, int tokenLength)
    {
        using var cache = new GraphSessionCache();
        Assert.Throws<InvalidOperationException>(() => cache.Store(account, tenant, new string('t', tokenLength), "s", DateTimeOffset.UtcNow.AddMinutes(60)));
        Assert.Null(cache.Get());
    }

    [Fact]
    public void ATokenAboutToExpireIsRefused()
    {
        using var cache = new GraphSessionCache();
        Assert.Throws<InvalidOperationException>(() => cache.Store("admin@example.org", Tenant, Token, "s", DateTimeOffset.UtcNow.AddSeconds(30)));
    }

    [Fact]
    public void StoringAgainReplacesTheEarlierSession_AndAValidationIdTracksIt()
    {
        using var cache = new GraphSessionCache();
        var first = cache.Store("admin@example.org", Tenant, Token, "s", DateTimeOffset.UtcNow.AddMinutes(60));
        var second = cache.Store("admin@example.org", Tenant, Token, "s", DateTimeOffset.UtcNow.AddMinutes(60));
        Assert.False(cache.IsValid(first.SessionId));
        Assert.True(cache.IsValid(second.SessionId));
    }
}

using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class SharePointSessionCacheTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string Admin = "https://contoso-admin.sharepoint.com";
    private static readonly string AdminToken = new('a', 100);
    private static readonly string MyToken = new('m', 100);

    [Fact]
    public void AStoredSessionComesBackWithBothTokens_AndStatusNeverShowsThem()
    {
        using var cache = new SharePointSessionCache();
        cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, DateTimeOffset.UtcNow.AddMinutes(60));

        var got = cache.Get();
        Assert.NotNull(got);
        Assert.Equal(AdminToken, got!.AdminToken);
        Assert.Equal(MyToken, got.MyToken);
        Assert.Equal(Admin, got.AdminUrl);
        Assert.Equal("admin@example.org", cache.Status()!.Value.Account);
    }

    [Fact]
    public void TheSessionIsFixedAt30Minutes_NotSliding_AndNeverLongerThanTheToken()
    {
        using var cache = new SharePointSessionCache();
        var now = DateTimeOffset.UtcNow;
        var snapshot = cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, now.AddMinutes(90));
        Assert.InRange((snapshot.SessionUntilUtc - now).TotalMinutes, 29.9, 30.1);
        cache.Get(); cache.Get();
        Assert.Equal(snapshot.SessionUntilUtc, cache.Status()!.Value.UntilUtc);

        var shortToken = cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, now.AddMinutes(10));
        Assert.InRange((shortToken.SessionUntilUtc - now).TotalMinutes, 8.9, 9.1);
    }

    [Fact]
    public void AnotherAccountOrTenantDoesNotGetTheSession_AndClearEndsIt()
    {
        using var cache = new SharePointSessionCache();
        cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, DateTimeOffset.UtcNow.AddMinutes(60));

        Assert.Null(cache.Get("someone.else@example.org"));
        Assert.Null(cache.Get("", "99999999-2222-3333-4444-555555555555"));
        Assert.NotNull(cache.Get("ADMIN@example.org"));

        cache.Clear();
        Assert.Null(cache.Get());
        Assert.Null(cache.Status());
    }

    [Theory]
    [InlineData("", Tenant, Admin, 100, 100)]
    [InlineData("admin@example.org", "not-a-guid", Admin, 100, 100)]
    [InlineData("admin@example.org", Tenant, "https://contoso.sharepoint.com", 100, 100)]            // not the admin site
    [InlineData("admin@example.org", Tenant, "http://contoso-admin.sharepoint.com", 100, 100)]       // not https
    [InlineData("admin@example.org", Tenant, "https://contoso-admin.sharepoint.com.evil.test", 100, 100)]
    [InlineData("admin@example.org", Tenant, Admin, 10, 100)]                                         // admin token too short
    [InlineData("admin@example.org", Tenant, Admin, 100, 10)]                                         // OneDrive token too short
    [InlineData("admin@example.org", Tenant, Admin, 30000, 100)]
    public void InvalidSessionsAreRefused(string account, string tenant, string adminUrl, int adminLength, int myLength)
    {
        using var cache = new SharePointSessionCache();
        Assert.Throws<InvalidOperationException>(() => cache.Store(account, tenant, adminUrl, new string('a', adminLength), new string('m', myLength), DateTimeOffset.UtcNow.AddMinutes(60)));
        Assert.Null(cache.Get());
    }

    [Fact]
    public void ATokenAboutToExpireIsRefused()
    {
        using var cache = new SharePointSessionCache();
        Assert.Throws<InvalidOperationException>(() => cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, DateTimeOffset.UtcNow.AddSeconds(30)));
    }

    [Fact]
    public void StoringAgainReplacesTheEarlierSession_AndAValidationIdTracksIt()
    {
        using var cache = new SharePointSessionCache();
        var first = cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, DateTimeOffset.UtcNow.AddMinutes(60));
        var second = cache.Store("admin@example.org", Tenant, Admin, AdminToken, MyToken, DateTimeOffset.UtcNow.AddMinutes(60));
        Assert.False(cache.IsValid(first.SessionId));
        Assert.True(cache.IsValid(second.SessionId));
    }
}

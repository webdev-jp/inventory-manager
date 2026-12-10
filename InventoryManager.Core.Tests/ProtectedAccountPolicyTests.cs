using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class ProtectedAccountPolicyTests
{
    // Synthetic account names for policy tests.
    private static readonly string[] AllAccounts =
        ["exampleowner", "suexampleowner", "sampleoperator", "susampleoperator", "SummersV", "SuttonA", "collaboration-admin", "content-admin",
         "Administrator", "LegacyAdmin", "exampletech4", "exampleperson7", "calendars"];

    private static ProtectedAccountPolicy Policy(params string[] privileged) =>
        ProtectedAccountPolicy.Create(privileged, AllAccounts);

    [Theory]
    [InlineData("collaboration-admin")]
    [InlineData("content-admin")]
    [InlineData("Administrator")]
    [InlineData("LegacyAdmin")]
    [InlineData("suexampleowner")]
    [InlineData("SUexampleowner")]
    [InlineData("susampleoperator")]
    public void AdminStyleNames_AreProtected(string sam)
    {
        Assert.True(Policy().IsProtected(sam));
    }

    [Theory]
    [InlineData("SummersV")]   // starts with "su", but "arezV" isn't an account
    [InlineData("SuttonA")]
    [InlineData("exampleperson7")]
    [InlineData("calendars")]
    [InlineData("exampleowner")]
    public void OrdinaryAccounts_AreNotProtected(string sam)
    {
        Assert.False(Policy().IsProtected(sam));
    }

    [Fact]
    public void PrivilegedGroupMember_IsProtected_EvenWithOrdinaryName()
    {
        var policy = Policy("exampletech4");

        Assert.Equal("member of a privileged AD group", policy.GetProtectionReason("EXAMPLETECH4"));
    }

    [Fact]
    public void BlankUsername_IsNotProtected()
    {
        Assert.Null(Policy().GetProtectionReason(""));
        Assert.Null(Policy().GetProtectionReason(null));
    }

    [Fact]
    public void FailClosed_ProtectsEveryAccount()
    {
        var policy = ProtectedAccountPolicy.FailClosed("AD down");

        Assert.True(policy.IsProtected("exampleperson7"));
        Assert.Equal("AD down", policy.GetProtectionReason("calendars"));
    }

    [Fact]
    public void Load_UsesAdPrivilegedListAndAccountList()
    {
        var ad = new FakeAdService();
        ad.PrivilegedUsers.Add("exampletech4");
        ad.AllUsers.Add(new AdUserMatchInfo("exampleowner", "Jean", "Maintainer", true));
        ad.AllUsers.Add(new AdUserMatchInfo("suexampleowner", "", "", true));

        var policy = ProtectedAccountPolicy.Load(ad, ad.DomainSid);

        Assert.True(policy.IsProtected("exampletech4"));
        Assert.True(policy.IsProtected("suexampleowner"));
        Assert.False(policy.IsProtected("exampleowner"));
    }

    [Fact]
    public void Load_ThrowsWhenAdUnavailable_SoCallerCanFailClosed()
    {
        var ad = new FakeAdService { FailPrivilegedLookup = true };

        Assert.Throws<InvalidOperationException>(() => ProtectedAccountPolicy.Load(ad, ad.DomainSid));
    }
}

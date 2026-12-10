using InventoryManager.Core.Ad;
using static InventoryManager.Core.Ad.LdapCredentialValidator;

namespace InventoryManager.Core.Tests;

/// <summary>The decision logic of the real credential check (the live LDAP bind itself is exercised by hand against the DC).
/// Regression for the 2026-11-23 finding that the old ADSI check accepted any password.</summary>
public class LdapCredentialValidatorTests
{
    private const string Domain = "example.test";

    private static bool Run(string user, string password, Func<int, BindOutcome> byPort, List<(string User, int Port)>? calls = null) =>
        Validate(Domain, user, password, () => "dc1.example.test", (server, u, _, port) =>
        {
            Assert.Equal("dc1.example.test", server);
            calls?.Add((u, port));
            return byPort(port);
        });

    [Theory]
    [InlineData("", "pw")]
    [InlineData("   ", "pw")]
    [InlineData("suadmin", "")]
    public void BlankUsernameOrPasswordIsRefusedWithoutAskingTheServer(string user, string password)
    {
        var calls = new List<(string, int)>();
        Assert.False(Run(user, password, _ => BindOutcome.Accepted, calls));
        Assert.Empty(calls);   // an empty simple bind is an anonymous bind - never attempted
    }

    [Fact]
    public void AServerAcceptanceOverLdapsIsTheOnlyWayToPass_AndNothingElseIsTried()
    {
        var calls = new List<(string, int)>();
        Assert.True(Run("suadmin", "pw", _ => BindOutcome.Accepted, calls));
        Assert.Equal([("suadmin@example.test", 636)], calls);
    }

    [Fact]
    public void ARejectedCredentialIsFinal_NeverRetriedAnotherWay()
    {
        var calls = new List<(string, int)>();
        Assert.False(Run("suadmin", "wrong", port => port == 636 ? BindOutcome.Rejected : BindOutcome.Accepted, calls));
        Assert.Equal([("suadmin@example.test", 636)], calls);   // the permissive fallback must not rescue a refused password
    }

    [Fact]
    public void OnlyWhenLdapsCannotBeUsedDoesItFallBackToASignedNegotiateBind()
    {
        var calls = new List<(string, int)>();
        Assert.True(Run("suadmin", "pw", port => port == 636 ? BindOutcome.Unavailable : BindOutcome.Accepted, calls));
        Assert.Equal([("suadmin@example.test", 636), ("suadmin@example.test", 389)], calls);
        Assert.False(Run("suadmin", "wrong", port => port == 636 ? BindOutcome.Unavailable : BindOutcome.Rejected));
        Assert.False(Run("suadmin", "pw", _ => BindOutcome.Unavailable));   // nothing could be verified: fail closed
    }

    [Theory]
    [InlineData("Contoso\\suadmin", "Contoso\\suadmin")]
    [InlineData("suadmin@example.test", "suadmin@example.test")]
    [InlineData("suadmin", "suadmin@example.test")]
    public void UsernamesAreQualifiedLikeTheOldCheck(string typed, string sent)
    {
        var calls = new List<(string User, int Port)>();
        Run(typed, "pw", _ => BindOutcome.Accepted, calls);
        Assert.Equal(sent, calls[0].User);
    }

    [Theory]
    [InlineData(49, BindOutcome.Rejected)]   // invalid credentials (wrong password, locked, disabled, expired)
    [InlineData(48, BindOutcome.Rejected)]
    [InlineData(50, BindOutcome.Rejected)]
    [InlineData(81, BindOutcome.Unavailable)] // server down
    [InlineData(91, BindOutcome.Unavailable)] // connect error / TLS trouble
    [InlineData(85, BindOutcome.Unavailable)] // timeout
    [InlineData(53, BindOutcome.Unavailable)] // unwilling to perform
    public void LdapErrorCodesMapToRejectedOrUnavailable(int code, BindOutcome expected) =>
        Assert.Equal(expected, ClassifyBindError(code));
}

using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class PasswordResetServiceTests
{
    private static (FakeAdService Ad, RecordingSecurityAudit Audit, PasswordResetService Service) Setup()
    {
        var ad = new FakeAdService { Credentials = AdCredentialContext.FromPlainText("Contoso\\support", "operator-test-secret") };
        ad.Users["jdoe"] = new("jdoe", "CN=Doe,OU=Staff,DC=example,DC=local", "Jane", "Doe", true, null, "", "", "");
        ad.UserSids["jdoe"] = "S-1-5-21-1-2-3-1100";
        var audit = new RecordingSecurityAudit();
        return (ad, audit, new PasswordResetService(ad, audit, "support"));
    }

    [Fact]
    public void ResetAndUnlockAreConfirmedAndAuditedWithoutPassword()
    {
        var (ad, audit, service) = Setup();
        var result = service.Reset(service.Resolve("jdoe"), "Temporary-Example1!", "Temporary-Example1!", true, "ticket-123");
        Assert.True(result.Unlocked); Assert.True(result.MustChangeApplied); Assert.Null(result.Warning);
        Assert.Equal("Temporary-Example1!", ad.ResetPasswords["jdoe"]);
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.PasswordResetRequested && e.Detail.Contains("ticket-123"));
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.PasswordResetCompleted);
        Assert.All(audit.Events, e => Assert.DoesNotContain("Temporary-Example1!", e.Detail));
    }

    [Theory]
    [InlineData("", "", "123")]
    [InlineData("One!", "Two!", "123")]
    [InlineData("One!", "One!", "")]
    public void InvalidInputsNeverWriteToAd(string password, string confirmation, string ticket)
    {
        var (ad, _, service) = Setup(); var target = service.Resolve("jdoe");
        Assert.Throws<ArgumentException>(() => service.Reset(target, password, confirmation, true, ticket));
        Assert.Empty(ad.ResetPasswords);
    }

    [Fact]
    public void MissingExplicitCredentialsNeverUseWindowsIdentity()
    {
        var (ad, _, service) = Setup(); ad.Credentials = null;
        Assert.Throws<InvalidOperationException>(() => service.Resolve("jdoe")); Assert.Empty(ad.ResetPasswords);
    }

    [Fact]
    public void DisabledUserCannotBeResetOrEnabled()
    {
        var (ad, _, service) = Setup(); ad.Users["jdoe"] = ad.Users["jdoe"] with { Enabled = false };
        Assert.Throws<InvalidOperationException>(() => service.Resolve("jdoe")); Assert.False(ad.Users["jdoe"].Enabled); Assert.Empty(ad.ResetPasswords);
    }

    [Fact]
    public void NewlyPrivilegedTargetIsBlockedAtSubmit()
    {
        var (ad, audit, service) = Setup(); var target = service.Resolve("jdoe"); ad.PrivilegedUsers.Add("jdoe");
        Assert.Throws<InvalidOperationException>(() => service.Reset(target, "One!", "One!", true, "123"));
        Assert.Empty(ad.ResetPasswords); Assert.Contains(audit.Events, e => e.Type == SecurityEventType.ProtectedAccountRefused);
    }

    [Fact]
    public void UnavailableProtectionLookupFailsClosed()
    {
        var (ad, _, service) = Setup(); ad.FailPrivilegedLookup = true;
        Assert.Throws<InvalidOperationException>(() => service.Resolve("jdoe")); Assert.Empty(ad.ResetPasswords);
    }

    [Fact]
    public void RecreatedAccountIsNotResetUsingAnOldSelection()
    {
        var (ad, _, service) = Setup(); var target = service.Resolve("jdoe"); ad.UserSids["jdoe"] = "S-1-5-21-1-2-3-2200";
        Assert.Throws<InvalidOperationException>(() => service.Reset(target, "One!", "One!", true, "123")); Assert.Empty(ad.ResetPasswords);
    }

    [Fact]
    public void UnderlyingExceptionCannotLeakPasswordToAuditOrCaller()
    {
        var (ad, audit, service) = Setup(); var target = service.Resolve("jdoe");
        ad.HelpdeskResetOverride = (_, _, password, _) => throw new Exception("Rejected " + password);
        var ex = Assert.Throws<InvalidOperationException>(() => service.Reset(target, "DoNotLogThis!", "DoNotLogThis!", true, "123"));
        Assert.DoesNotContain("DoNotLogThis!", ex.ToString()); Assert.All(audit.Events, e => Assert.DoesNotContain("DoNotLogThis!", e.Detail));
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.PasswordResetFailed);
    }

    [Fact]
    public void PartialResetDoesNotClaimUnlockSucceededOrRetry()
    {
        var (ad, audit, service) = Setup(); int calls = 0;
        ad.HelpdeskResetOverride = (_, _, _, _) => { calls++; return new(false, false, "Password reset; unlock failed."); };
        var result = service.Reset(service.Resolve("jdoe"), "One!", "One!", true, "123");
        Assert.Equal(1, calls); Assert.False(result.Unlocked); Assert.NotNull(result.Warning);
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.PasswordResetCompleted && e.Severity == SecuritySeverity.Warning);
    }

    [Fact]
    public void ChangeAtNextSignInCanBeUncheckedButUnlockRemainsAutomatic()
    {
        var (_, _, service) = Setup(); var result = service.Reset(service.Resolve("jdoe"), "One!", "One!", false, "123");
        Assert.True(result.Unlocked); Assert.False(result.MustChangeApplied);
    }

    [Fact]
    public void RequiringChangeClearsNeverExpiresDuringReset()
    {
        var (ad, _, service) = Setup(); ad.Users["jdoe"] = ad.Users["jdoe"] with { PasswordNeverExpires = true };
        var target = service.Resolve("jdoe"); Assert.True(target.PasswordNeverExpires);
        var result = service.Reset(target, "One!", "One!", true, "123");
        Assert.True(result.MustChangeApplied); Assert.True(result.Unlocked);
        Assert.False(ad.Users["jdoe"].PasswordNeverExpires);
    }
}

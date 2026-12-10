using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class AccountUnlockServiceTests
{
    private static (FakeAdService Ad, RecordingSecurityAudit Audit, AccountUnlockService Service) Setup()
    {
        var ad = new FakeAdService { Credentials = AdCredentialContext.FromPlainText("Contoso\\support", "operator-test-secret") };
        ad.Users["jdoe"] = new("jdoe", "CN=Doe,OU=Staff,DC=example,DC=local", "Jane", "Doe", true, null, "", "", "");
        ad.UserSids["jdoe"] = "S-1-5-21-1-2-3-1100";
        var audit = new RecordingSecurityAudit();
        return (ad, audit, new AccountUnlockService(ad, audit, "support"));
    }

    [Fact]
    public void AlwaysPushesUnlockWithoutResettingPassword()
    {
        var (ad, audit, service) = Setup(); var target = service.Resolve("jdoe");
        service.Unlock(target, "123"); service.Unlock(target, "124");
        Assert.Equal(2, ad.UnlockCalls.Count);
        Assert.Empty(ad.ResetPasswords); Assert.True(ad.Users["jdoe"].Enabled);
        Assert.Equal(2, audit.Events.Count(e => e.Type == SecurityEventType.AccountUnlockCompleted));
    }

    [Fact]
    public void ChangedIdentityOrNewlyProtectedAccountCannotBeUnlocked()
    {
        var (ad, _, service) = Setup(); var target = service.Resolve("jdoe");
        ad.UserSids["jdoe"] = "S-1-5-21-1-2-3-9999";
        Assert.Throws<InvalidOperationException>(() => service.Unlock(target, "123"));
        ad.UserSids["jdoe"] = target.Sid; ad.PrivilegedUsers.Add("jdoe");
        Assert.Throws<InvalidOperationException>(() => service.Unlock(target, "123"));
        Assert.Empty(ad.UnlockCalls);
    }

    [Fact]
    public void MissingCredentialsDisabledAccountAndMissingTicketNeverWrite()
    {
        var (ad, _, service) = Setup(); var target = service.Resolve("jdoe");
        Assert.Throws<ArgumentException>(() => service.Unlock(target, ""));
        ad.Users["jdoe"] = ad.Users["jdoe"] with { Enabled = false };
        Assert.Throws<InvalidOperationException>(() => service.Unlock(target, "123"));
        ad.Users["jdoe"] = ad.Users["jdoe"] with { Enabled = true }; ad.Credentials = null;
        Assert.Throws<InvalidOperationException>(() => service.Unlock(target, "123"));
        Assert.Empty(ad.UnlockCalls);
    }

    [Fact]
    public void FailureDoesNotClaimSuccessOrRetry()
    {
        var (ad, audit, service) = Setup(); var target = service.Resolve("jdoe");
        ad.UnlockOverride = (_, _) => throw new UnauthorizedAccessException("Denied");
        Assert.Throws<UnauthorizedAccessException>(() => service.Unlock(target, "123"));
        Assert.Single(ad.UnlockCalls);
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.AccountUnlockFailed);
        Assert.DoesNotContain(audit.Events, e => e.Type == SecurityEventType.AccountUnlockCompleted);
    }

    [Fact]
    public void PowerShellExportIsBoundToSidAndEscapesInputWithoutExecuting()
    {
        var (ad, audit, service) = Setup(); var target = service.Resolve("jdoe");
        var command = service.PowerShellCommand(target, "Ticket '123'", "example.local", @"\\server\share\Logs\AccountUnlock");
        Assert.DoesNotContain('\n', command); Assert.Contains("-NoProfile -EncodedCommand ", command);
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(command.Split("-EncodedCommand ")[1]));
        Assert.Contains(target.Sid, script); Assert.Contains("Ticket ''123''", script);
        Assert.Contains("Unlock-ADAccount -Identity $unlockSid -Server $unlockDc -Credential $unlockCredential", script);
        Assert.Contains("Start-Transcript", script); Assert.Contains("Microsoft.PowerShell.Security\\Get-Credential", script);
        Assert.True(script.IndexOf("Start-Transcript", StringComparison.Ordinal) < script.IndexOf("Import-Module ActiveDirectory", StringComparison.Ordinal));
        Assert.DoesNotContain("Set-ADAccountPassword", script); Assert.DoesNotContain("operator-test-secret", script);
        Assert.Empty(ad.UnlockCalls);
        Assert.Contains(audit.Events, e => e.Type == SecurityEventType.AccountUnlockCommandCopied);
    }
}

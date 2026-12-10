using System.Diagnostics;
using System.Text.Json;
using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tests;

public class CloudMembershipTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static CloudMembershipResult Valid => new("run", "newhire@contoso.example", CloudMembershipResultEvaluator.DistributionSmtp,
        "Verified", true, Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Added", true, Now);
    private static CloudMembershipResult Check(CloudMembershipResult value) => CloudMembershipResultEvaluator.RequireVerified(JsonSerializer.Serialize(value), "run", "newhire@contoso.example", Now.AddMinutes(-1), Now);

    [Theory]
    [InlineData("Added", true)] [InlineData("AlreadyMember", false)] [InlineData("VerifiedAfterWriteError", true)]
    public void MatchingVerifiedResultsSucceed(string outcome, bool attempted) => Assert.Equal(outcome, Check(Valid with { Outcome = outcome, WriteAttempted = attempted }).Outcome);

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("null")] [InlineData("{}")] [InlineData("not json")]
    public void ExitWithoutValidResultCannotSucceed(string? json) => Assert.Throws<InvalidOperationException>(() => CloudMembershipResultEvaluator.RequireVerified(json, "run", "newhire@contoso.example", Now.AddMinutes(-1), Now));

    [Fact]
    public void MismatchedIncompleteOrStaleResultsCannotSucceed()
    {
        var value = Valid;
        foreach (var bad in new[] {
            value with { RunId = "other" }, value with { UserPrincipalName = "other@contoso.example" },
            value with { DistributionSmtp = "other@contoso.example" }, value with { Status = "Failed" },
            value with { MembershipVerified = false }, value with { RecipientGuid = "" }, value with { GroupGuid = Guid.Empty.ToString() },
            value with { Outcome = "Accepted" }, value with { WriteAttempted = false }, value with { Outcome = "AlreadyMember" },
            value with { VerifiedAtUtc = Now.AddHours(-1) }, value with { VerifiedAtUtc = Now.AddHours(1) } })
            Assert.Throws<InvalidOperationException>(() => Check(bad));
    }

    [Theory]
    [InlineData("success", true, 1, "Added")]
    [InlineData("existing", true, 0, "AlreadyMember")]
    [InlineData("delayedRecipient", true, 1, "Added")]
    [InlineData("delayedReadback", true, 1, "Added")]
    [InlineData("race", true, 1, "VerifiedAfterWriteError")]
    [InlineData("missing", false, 0, "")]
    [InlineData("ambiguous", false, 0, "")]
    [InlineData("wrongList", false, 0, "")]
    [InlineData("synced", false, 0, "")]
    [InlineData("unknownSource", false, 0, "")]
    [InlineData("dynamic", false, 0, "")]
    [InlineData("drift", false, 0, "")]
    [InlineData("denied", false, 1, "")]
    [InlineData("unconfirmed", false, 1, "")]
    [InlineData("wrongReadback", false, 0, "")]
    [InlineData("cloudIdentity", true, 1, "Added")]
    [InlineData("cloudIdentityMismatch", false, 0, "")]
    [InlineData("unlicensedMailUser", true, 1, "Added")]
    [InlineData("noLicenseMissing", false, 0, "")]
    public async Task ActualPowerShellMembershipFunctionHandlesExchangeResponses(string scenario, bool success, int writes, string outcome)
    {
        // Extract only the actual function AST. Never load authentication/bootstrap or contact Exchange.
        var code = """
            $ErrorActionPreference='Stop'
            $tokens=$null;$parseErrors=$null
            $ast=[System.Management.Automation.Language.Parser]::ParseFile($env:TEST_CLOUD_SCRIPT,[ref]$tokens,[ref]$parseErrors)
            if($parseErrors.Count){throw 'Source parse failed'}
            $function=$ast.Find({param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-OnboardingDistributionMembership'},$true)
            . ([scriptblock]::Create($function.Extent.Text))
            $script:writes=0;$script:lookups=0;$script:reads=0
            $script:group=[pscustomobject]@{Guid='11111111-1111-1111-1111-111111111111';PrimarySmtpAddress='exampleallstaff@contoso.example';IsDirSynced=$false;RecipientTypeDetails='MailUniversalDistributionGroup'}
            $script:recipient=[pscustomobject]@{Guid='22222222-2222-2222-2222-222222222222';DistinguishedName='CN=Mock Recipient,DC=example,DC=test';EmailAddresses=@('SMTP:newhire@contoso.example')}
            $script:recipient | Add-Member ExternalDirectoryObjectId '44444444-4444-4444-4444-444444444444'
            if($env:TEST_SCENARIO -eq 'cloudIdentity'){$script:recipient.EmailAddresses=@('smtp:different-alias@example.test')}
            if($env:TEST_SCENARIO -eq 'cloudIdentityMismatch'){$script:recipient.ExternalDirectoryObjectId='55555555-5555-5555-5555-555555555555'}
            switch($env:TEST_SCENARIO){
                wrongList {$script:group.PrimarySmtpAddress='other@example.test'}
                synced {$script:group.IsDirSynced=$true}
                unknownSource {$script:group.IsDirSynced=$null}
                dynamic {$script:group.RecipientTypeDetails='DynamicDistributionGroup'}
            }
            function Start-Sleep {param($Seconds)}
            function Get-Recipient {
                param($Filter,$ResultSize,$Identity,$ErrorAction)
                if($Identity){
                    if($Identity -ne $script:recipient.Guid){throw 'Unexpected recipient identity'}
                    if($env:TEST_SCENARIO -eq 'drift'){$script:recipient.EmailAddresses=@('smtp:other@example.test')}
                    return $script:recipient
                }
                $script:lookups++
                $expectedFilter=if($env:TEST_SCENARIO -in @('cloudIdentity','cloudIdentityMismatch','unlicensedMailUser')){"ExternalDirectoryObjectId -eq '44444444-4444-4444-4444-444444444444'"}else{"EmailAddresses -eq 'smtp:newhire@contoso.example'"}
                if($Filter -ne $expectedFilter){throw 'Unexpected recipient filter'}
                if($env:TEST_SCENARIO -in @('missing','noLicenseMissing')){return}
                if($env:TEST_SCENARIO -eq 'delayedRecipient' -and $script:lookups -lt 3){return}
                if($env:TEST_SCENARIO -eq 'ambiguous'){return @($script:recipient,$script:recipient)}
                return $script:recipient
            }
            function Get-DistributionGroup {
                param($Identity,$Filter,$ErrorAction)
                if($Identity){return $script:group}
                if($Filter -notlike "PrimarySmtpAddress -eq 'exampleallstaff@contoso.example' -and Members -eq '*'"){throw 'Unexpected membership filter'}
                $script:reads++
                if($env:TEST_SCENARIO -eq 'wrongReadback'){return [pscustomobject]@{Guid='33333333-3333-3333-3333-333333333333'}}
                if($env:TEST_SCENARIO -eq 'existing'){return $script:group}
                if($env:TEST_SCENARIO -in @('denied','unconfirmed')){return}
                if($script:writes -eq 0){return}
                if($env:TEST_SCENARIO -eq 'delayedReadback' -and $script:reads -lt 4){return}
                return $script:group
            }
            function Add-DistributionGroupMember {
                param($Identity,$Member,[switch]$BypassSecurityGroupManagerCheck,$Confirm,$ErrorAction)
                if($Identity -ne $script:group.Guid -or $Member -ne $script:recipient.Guid){throw 'Unexpected write identities'}
                $script:writes++
                if($env:TEST_SCENARIO -in @('denied','race')){throw 'Mock access denied or racing addition'}
            }
            try {
                $extra=@{}
                if($env:TEST_SCENARIO -in @('cloudIdentity','cloudIdentityMismatch','unlicensedMailUser')){$extra.CloudUserId='44444444-4444-4444-4444-444444444444'}
                if($env:TEST_SCENARIO -in @('unlicensedMailUser','noLicenseMissing')){$extra.NoLicenseRequired=$true}
                $result=Invoke-OnboardingDistributionMembership -UserPrincipalName 'newhire@contoso.example' @extra
                [pscustomobject]@{Success=$true;Writes=$script:writes;Outcome=$result.Outcome;Verified=$result.MembershipVerified} | ConvertTo-Json -Compress
            } catch {
                [pscustomobject]@{Success=$false;Writes=$script:writes;Outcome='';Verified=$false;Error=$_.Exception.Message} | ConvertTo-Json -Compress
            }
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["TEST_CLOUD_SCRIPT"] = Path.Combine(AppContext.BaseDirectory, "OnboardingCloud.ps1");
        start.Environment["TEST_SCENARIO"] = scenario;
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(code)) }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var outputTask = process.StandardOutput.ReadToEndAsync(); var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(); throw; }
        var output = await outputTask; var errors = await errorTask;
        Assert.True(process.ExitCode == 0, errors);
        using var json = JsonDocument.Parse(output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Last());
        Assert.True(json.RootElement.GetProperty("Success").GetBoolean() == success, output + errors);
        Assert.Equal(writes, json.RootElement.GetProperty("Writes").GetInt32());
        Assert.Equal(outcome, json.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(success, json.RootElement.GetProperty("Verified").GetBoolean());
    }
}

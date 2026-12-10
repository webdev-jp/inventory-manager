using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Ad;
namespace InventoryManager.Core.Tests;
public class ProfileRepairTests
{
    private static readonly DateTimeOffset Now=DateTimeOffset.UtcNow;
    private static readonly ProfileRepairPlan Plan=new("run","suexampleowner","person","SID","person@contoso.example","admin@contoso.example","IT00001",Now.AddMinutes(-1));
    private static readonly ProfileRepairResult Valid=new("run","SID",Plan.UserPrincipalName,Guid.NewGuid().ToString(),Guid.NewGuid().ToString(),"Verified",[new("EnableOWA","Verified","Read back")],"",Now);
    [Theory][InlineData("suexampletech")][InlineData("exampleowner")][InlineData("administrator")][InlineData("suexampleowner-extra")][InlineData("")]
    public void OtherAccountsCannotRunRepair(string actor)=>Assert.Throws<UnauthorizedAccessException>(()=>ProfileRepairPolicy.CheckOwner(actor));
    [Fact]public void MatchingVerifiedResultAccepted()=>Assert.Equal(Valid,ProfileRepairPolicy.ReadResult(JsonSerializer.Serialize(Valid),Plan,Now) with{Steps=Valid.Steps});
    [Theory][InlineData("")][InlineData("{}")][InlineData("null")][InlineData("broken")]
    public void NoValidResultCannotClaimSuccess(string json)=>Assert.Throws<InvalidOperationException>(()=>ProfileRepairPolicy.ReadResult(json,Plan,Now));
    [Fact]public void IdentityAndPartialResultCannotClaimSuccess()
    {
        foreach(var bad in new[]{Valid with{ExpectedSid="other"},Valid with{RunId="other"},Valid with{UserPrincipalName="other@contoso.example"},Valid with{CloudUserId=""},Valid with{MailboxGuid=""},Valid with{VerifiedAtUtc=Now.AddDays(-1)},Valid with{Steps=[]},Valid with{Steps=[new("EnableOWA","Failed","denied")]},Valid with{Steps=[new("AssignLicense","Verified","")]}})
            Assert.Throws<InvalidOperationException>(()=>ProfileRepairPolicy.ReadResult(JsonSerializer.Serialize(bad),Plan,Now));
    }
    [Fact]
    public void ArchivedRepairSeparatesChangesAndDeduplicatesTicketAcrossMachines()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var id = Guid.NewGuid().ToString("N");
            var folder = root.CreateSubdirectory(id).FullName;
            var plan = Plan with { RunId = id, Ticket = "BYPASS-" + Guid.NewGuid().ToString("N") };
            var result = Valid with { RunId = id, Steps = [new("EnableOWA", "Verified", ""), new("ConvertRegular", "Verified", "")] };
            void Save(string file, object value) => File.WriteAllText(Path.Combine(folder, file), JsonSerializer.Serialize(value));
            Save("plan.json", plan);
            Save("result.json", result);
            string Snapshot(string action, bool enabled) => JsonSerializer.Serialize(new
            {
                plan.RunId, plan.ExpectedSid, Action = action, State = "Read", Detail = new { OWA = enabled, MailboxType = "UserMailbox" }
            });
            File.WriteAllLines(Path.Combine(folder, "actions.jsonl"), [Snapshot("Scan", false), Snapshot("After", true)]);
            var run = Assert.IsType<SuccessfulProfileRepair>(ProfileRepairHistory.ReadRun(folder, plan.Actor));
            Assert.Contains("Changes verified in Exchange\r\n• Outlook on the web enabled", run.Summary);
            Assert.Contains("Additional settings verified in Exchange\r\n• Regular user mailbox", run.Summary);
            var queue = new InventoryManager.Core.Tickets.TicketUpdateStore(Path.Combine(root.FullName, "queue.json"));
            queue.Add(run.CreateTicket(plan.Actor, "PC1"));
            queue.Add(run.CreateTicket(plan.Actor, "PC2"));
            var job = Assert.Single(queue.Load());
            Assert.True(job.CreateNew);
            Assert.Equal("PC1", job.Machine);
            Assert.Equal(result.VerifiedAtUtc, job.At);
            Assert.Equal("", job.Ticket);
            Assert.Throws<UnauthorizedAccessException>(() => run.CreateTicket("otherUser", "PC1"));
            foreach (var reference in new[] { "IT00012715", "NEW-" + Guid.NewGuid().ToString("N") })
            {
                Save("plan.json", plan with { Ticket = reference });
                var existing = Assert.IsType<SuccessfulProfileRepair>(ProfileRepairHistory.ReadRun(folder, plan.Actor));
                Assert.Throws<InvalidOperationException>(() => existing.CreateTicket(plan.Actor, "PC1"));
            }
            foreach (var status in new[] { "Incomplete", "Reviewed" })
            {
                Save("result.json", result with { Status = status, Steps = [] });
                Assert.Null(ProfileRepairHistory.ReadRun(folder, plan.Actor));
            }
        }
        finally { root.Delete(true); }
    }
    [Theory]
    [InlineData("ShowInAddressLists","normal",true,1)]
    [InlineData("ShowInAddressLists","adManaged",false,0)]
    [InlineData("ClearForwarding","normal",true,1)]
    [InlineData("EnableOWA","normal",true,1)]
    [InlineData("EnableActiveSync","normal",true,1)]
    [InlineData("EnableMAPI","normal",true,1)]
    [InlineData("DisableAutoReply","normal",true,1)]
    [InlineData("ConvertRegular","normal",true,1)]
    [InlineData("ConvertRegular","noLicense",false,0)]
    [InlineData("ConvertRegular","alreadyRegular",true,0)]
    [InlineData("DeleteUser","normal",false,0)]
    [InlineData("EnableOWA","denied",false,1)]
    [InlineData("EnableOWA","stale",false,1)]
    [InlineData("EnableOWA","identityDrift",false,0)]
    public async Task ActualRepairFunctionWritesOnlySelectedSettingAndVerifies(string action,string scenario,bool success,int writes)
    {
        var script="""
            $ErrorActionPreference='Stop'
            $t=$null;$e=$null;$ast=[Management.Automation.Language.Parser]::ParseFile($env:TEST_REPAIR_SCRIPT,[ref]$t,[ref]$e)
            if($e.Count){throw 'Repair helper syntax invalid'}
            $function=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-ProfileRepairAction'},$true)
            . ([scriptblock]::Create($function.Extent.Text))
            $script:mailboxLicenseVerified=$env:TEST_SCENARIO -ne 'noLicense';$script:writes=0
            $script:m=[pscustomobject]@{Guid='11111111-1111-1111-1111-111111111111';HiddenFromAddressListsEnabled=$true;IsDirSynced=$true;IsExchangeCloudManaged=($env:TEST_SCENARIO -ne 'adManaged');ForwardingAddress='manager';ForwardingSmtpAddress='';DeliverToMailboxAndForward=$true;RecipientTypeDetails='SharedMailbox'}
            if($env:TEST_SCENARIO -eq 'alreadyRegular'){$script:m.RecipientTypeDetails='UserMailbox'}
            $script:cas=[pscustomobject]@{OWAEnabled=$false;ActiveSyncEnabled=$false;MAPIEnabled=$false;ImapEnabled=$false;PopEnabled=$false}
            $script:reply=[pscustomobject]@{AutoReplyState='Enabled'}
            function Read-RepairMailbox {if($env:TEST_SCENARIO -eq 'identityDrift'){throw 'Mailbox identity changed'};return $script:m}
            function Get-CASMailbox {param($Identity,$ErrorAction);return $script:cas}
            function Get-MailboxAutoReplyConfiguration {param($Identity,$ErrorAction);return $script:reply}
            function Start-Sleep {param($Seconds)}
            function AssertWrite($id){if($id -ne $script:m.Guid){throw 'Wrong write identity'};$script:writes++;if($env:TEST_SCENARIO -eq 'denied'){throw 'Access denied'}}
            function Set-Mailbox {param($Identity,$HiddenFromAddressListsEnabled,$ForwardingAddress,$ForwardingSmtpAddress,$DeliverToMailboxAndForward,$Type,$ErrorAction)
                AssertWrite $Identity
                if($PSBoundParameters.ContainsKey('HiddenFromAddressListsEnabled')){$script:m.HiddenFromAddressListsEnabled=$HiddenFromAddressListsEnabled}
                if($PSBoundParameters.ContainsKey('ForwardingAddress')){$script:m.ForwardingAddress=$ForwardingAddress;$script:m.ForwardingSmtpAddress=$ForwardingSmtpAddress;$script:m.DeliverToMailboxAndForward=$DeliverToMailboxAndForward}
                if($Type -eq 'Regular'){$script:m.RecipientTypeDetails='UserMailbox'}
            }
            function Set-CASMailbox {param($Identity,$OWAEnabled,$ActiveSyncEnabled,$MAPIEnabled,$ErrorAction)
                AssertWrite $Identity;if($env:TEST_SCENARIO -eq 'stale'){return}
                foreach($name in @('OWAEnabled','ActiveSyncEnabled','MAPIEnabled')){if($PSBoundParameters.ContainsKey($name)){$script:cas.$name=$PSBoundParameters[$name]}}
            }
            function Set-MailboxAutoReplyConfiguration {param($Identity,$AutoReplyState,$ErrorAction);AssertWrite $Identity;$script:reply.AutoReplyState=$AutoReplyState}
            try{Invoke-ProfileRepairAction $env:TEST_ACTION $script:m.Guid;$ok=$true}catch{$ok=$false}
            if($script:cas.ImapEnabled -or $script:cas.PopEnabled){throw 'Legacy protocols were enabled'}
            [pscustomobject]@{Success=$ok;Writes=$script:writes}|ConvertTo-Json -Compress
            """;
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.Environment["TEST_REPAIR_SCRIPT"]=Path.Combine(AppContext.BaseDirectory,"ProfileRepairCloud.ps1");start.Environment["TEST_SCENARIO"]=scenario;start.Environment["TEST_ACTION"]=action;
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(script))})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));try{await process.WaitForExitAsync(timeout.Token);}catch{process.Kill();throw;}
        Assert.True(process.ExitCode==0,await error);using var json=JsonDocument.Parse(await output);Assert.Equal(success,json.RootElement.GetProperty("Success").GetBoolean());Assert.Equal(writes,json.RootElement.GetProperty("Writes").GetInt32());
    }
}

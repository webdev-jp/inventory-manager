using System.Diagnostics;
using System.Text.Json;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Onboarding;

public sealed partial class OnboardingJobForm
{
    private string? _exchangeAdmin;

    private async Task RunInteractiveExchangeAsync(string cloudUserId,OnboardingRunLog log,CancellationToken stop)
    {
        if(!Guid.TryParse(cloudUserId,out var expectedCloudId)||expectedCloudId==Guid.Empty)
            throw new InvalidOperationException("A verified Microsoft 365 identity is required before Exchange setup.");
        using(var prompt=new Form{Text="Exchange administrator — finish onboarding",ClientSize=new(610,180),
            StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false})
        {
            var note=new Label{Location=new(15,15),Size=new(580,50),Text="Sign in with an Exchange administrator who can manage All Staff. Mailbox provisioning and membership verification will run in the onboarding window."};
            var admin=new TextBox{Location=new(15,75),Width=580,Text=_exchangeAdmin??HappyFoxTicketRouting.Assignee(_actor)+"@contoso.example"};
            var signIn=new Button{Text="Sign in to Exchange",Location=new(310,125),Size=new(170,30)};
            var later=new Button{Text="Do this later",Location=new(490,125),Size=new(105,30),DialogResult=DialogResult.Cancel};
            signIn.Click+=(_,_)=>{if(!admin.Text.Trim().Contains('@')){MessageBox.Show(prompt,"Enter the Exchange administrator's email address.");return;}prompt.DialogResult=DialogResult.OK;};
            prompt.Controls.AddRange([note,admin,signIn,later]);prompt.AcceptButton=signIn;prompt.CancelButton=later;
            if(prompt.ShowDialog(this)!=DialogResult.OK)throw new OperationCanceledException("Exchange sign-in deferred. Open this onboarding and continue when ready; Exchange work will not run in the background.");
            _exchangeAdmin=admin.Text.Trim();
        }
        stop.ThrowIfCancellationRequested();
        _jobs.Step(_job,"All Staff membership","Running","Exchange sign-in and mailbox provisioning are being checked in this window.");Render();
        var script=Path.Combine(AppContext.BaseDirectory,"OnboardingCloud.ps1");
        using var held=new FileStream(script,FileMode.Open,FileAccess.Read,FileShare.Read);
        var signature=ScriptSignatureVerifier.Verify(script,OffboardingScriptSigning.AllowedSignerThumbprints);
        if(!signature.IsValid)throw new InvalidOperationException("Onboarding Exchange script signature refused: "+signature.Detail);
        var runId=Guid.NewGuid().ToString("N");var started=DateTimeOffset.UtcNow;
        var resultPath=Path.Combine(log.Folder,"Exchange-"+runId+".result.json");
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe"))
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var argument in new[]{"-NoProfile","-STA","-ExecutionPolicy","Bypass","-File",script,"-UserPrincipalName",
            _job.Plan.SamAccountName+"@"+_job.Plan.UpnSuffix,"-RunId",runId,"-ResultPath",resultPath,
            "-ExpectedAdminUpn",_exchangeAdmin,"-ExpectedCloudUserId",expectedCloudId.ToString()})start.ArgumentList.Add(argument);
        if(_job.Plan.NoCloudLicenseRequired)start.ArgumentList.Add("-NoLicenseRequired");
        Append("Sign in to Exchange as "+_exchangeAdmin+". Keep this onboarding window open; Pause stops this attempt.");
        var last="Exchange did not return verified All Staff membership.";
        using var process=OperatorProcessIdentity.Start(start);
        using var lifetime=OperatorProcessIdentity.BindLifetime(process);
        var error=await HelperOutputReader.ReadAsync(process,line=>{last=OnboardingRunLog.Sanitize(line);Append(last);log.Write("Exchange","Progress",last);},stop);
        stop.ThrowIfCancellationRequested();
        if(process.ExitCode!=0||!File.Exists(resultPath))
            throw new InvalidOperationException(last+(string.IsNullOrWhiteSpace(error)?"":" "+OnboardingRunLog.Sanitize(error)));
        var json=await File.ReadAllTextAsync(resultPath,stop);
        CloudMembershipResultEvaluator.RequireVerified(json,runId,_job.Plan.SamAccountName+"@"+_job.Plan.UpnSuffix,started,DateTimeOffset.UtcNow);
        using var result=JsonDocument.Parse(json);
        if(result.RootElement.GetProperty("CloudUserId").GetString()!=expectedCloudId.ToString())
            throw new InvalidOperationException("Exchange verified a different Microsoft 365 identity. Membership was not accepted.");
        _jobs.Step(_job,"All Staff membership","Verified","All Staff membership verified after interactive Exchange sign-in.");
        log.Write("Exchange","Verified","All Staff membership verified for the saved Microsoft 365 identity.");
        Append("All Staff membership verified. Finishing onboarding.");
    }
}

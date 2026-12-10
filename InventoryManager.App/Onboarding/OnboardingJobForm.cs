using System.Diagnostics;
using System.Text.Json;
using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.App.Onboarding;

public sealed partial class OnboardingJobForm : Form
{
    private readonly IAdService _ad;
    private readonly string _inventoryPath,_actor;
    private readonly ISecurityAudit _audit;
    private readonly Action<string,AppLogLevel> _log;
    private readonly Action? _changed;
    private readonly OnboardingJobStore _jobs;
    private OnboardingJob _job;
    internal string JobId => _job.Id;
    private string? _initialPassword;
    private bool _running;
    private CancellationTokenSource? _stop;
    private readonly TextBox _summary=new(){Dock=DockStyle.Top,Height=200,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    private readonly TextBox _output=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both};
    private readonly Button _retry=new(){Text="Continue onboarding",AutoSize=true};
    private readonly Button _finish=new(){Text="Close",AutoSize=true,Enabled=false};
    private readonly Button _stopButton=new(){Text="Stop after current step",AutoSize=true,Enabled=false};
    public OnboardingJobForm(IAdService ad,string inventoryPath,string actor,ISecurityAudit audit,Action<string,AppLogLevel> log,
        string jobId,string? initialPassword=null,Action? changed=null,bool autoRun=true)
    {
        _ad=ad;_inventoryPath=inventoryPath;_actor=actor;_audit=audit;_log=log;_changed=changed;
        _jobs=new(inventoryPath);_job=_jobs.Get(jobId);_initialPassword=initialPassword;
        Text="Onboarding — "+_job.Plan.SamAccountName;Size=new(920,620);MinimumSize=new(650,430);StartPosition=FormStartPosition.CenterParent;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=48};bar.Controls.AddRange([_retry,_stopButton]);
        var sync=new Button{Text="Push delta sync...",AutoSize=true};
        sync.Click+=(_,_)=>new DeltaSyncDialog(_ad,_actor,_audit,_log).Show(this);bar.Controls.Add(sync);
        bar.Controls.Add(_finish);_finish.Click+=(_,_)=>{if(!_running)Close();};
        Controls.Add(_output);Controls.Add(_summary);Controls.Add(bar);
        _retry.Click+=async(_,_)=>await RunAsync();
        _stopButton.Click+=(_,_)=>{if(_waitingForAutomation)Close();else {_stop?.Cancel();Append("Pause requested. Completed steps remain saved.");}};
        FormClosing+=(_,e)=>{if(_running){e.Cancel=!_waitingForAutomation;_stop?.Cancel();Append(_waitingForAutomation?"Synchronization and licensing remain queued. Exchange requires this window and a sign-in.":"Stopping this attempt. Verified steps are saved; Exchange will not continue in the background.");}};
        Shown+=async(_,_)=>{if(autoRun && _job.Status!="Completed")await RunAsync();else await RefreshSavedStatusAsync();};
        StartStatusMonitor(autoRun);
        Render();
    }
    private void Render()
    {
        _summary.Text=$"{_job.Plan.LastName}, {_job.Plan.FirstName} ({_job.Plan.SamAccountName}) — {(_running?"In progress":_job.Status)}\r\n"+
            $"Ticket: {InventoryManager.Core.Tickets.TicketRequirement.Display(_job.Plan.TicketNumber)}\r\n"+
            "SYNC-SERVER handles synchronization and licensing. Exchange sign-in and All Staff membership are completed in this window.\r\n"+
            string.Join("\r\n",_job.Steps.Select(s=>$"{s.Key}: {s.Value.State} — {s.Value.Detail}"))+
            (_job.LastError.Length>0?"\r\nLast attempt: "+_job.LastError:"");
        _retry.Enabled=!_running && !_job.Complete;
        _retry.Visible=!_running && !_job.Complete;
        _stopButton.Visible=_running;
        _finish.Visible=!_running;
        _stopButton.Text = _waitingForAutomation ? "Close — continue in background" : "Pause";
        _finish.Enabled=!_running;
    }
    private void Append(string line)
    {
        line=OnboardingRunLog.Sanitize(line);
        if(IsDisposed)return;
        if(InvokeRequired){try{BeginInvoke((Action)(()=>Append(line)));}catch(InvalidOperationException){}return;}
        _output.AppendText(line+Environment.NewLine);
    }
    private string? AskPassword()
    {
        using var dialog=new Form{Text="Temporary password for queued AD setup",Size=new(500,235),StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false};
        var note=new Label{Text="AD creation/setup has not been verified. Enter a temporary password to resume. It is not saved in the queue.",Dock=DockStyle.Top,Height=48};
        var first=new TextBox{UseSystemPasswordChar=true,Location=new(155,62),Width=300};
        var second=new TextBox{UseSystemPasswordChar=true,Location=new(155,98),Width=300};
        var ok=new Button{Text="Continue",Location=new(270,145),DialogResult=DialogResult.None};
        var cancel=new Button{Text="Cancel",Location=new(375,145),DialogResult=DialogResult.Cancel};
        dialog.Controls.AddRange([note,new Label{Text="Temporary password",Location=new(12,65),Width=140},first,new Label{Text="Confirm password",Location=new(12,101),Width=140},second,ok,cancel]);
        ok.Click+=(_,_)=>{if(first.Text.Length>0 && first.Text==second.Text)dialog.DialogResult=DialogResult.OK;else MessageBox.Show(dialog,"Enter matching passwords.");};
        dialog.AcceptButton=ok;dialog.CancelButton=cancel;
        return dialog.ShowDialog(this)==DialogResult.OK?first.Text:null;
    }
    private AdCredentialContext? AskForGroupAdmin(string username, string groupName)
    {
        if (InvokeRequired)
            return (AdCredentialContext?)Invoke(() => AskForGroupAdmin(username, groupName));
        if (_stop?.IsCancellationRequested == true) return null;
        using var dialog = new Login.CredentialPromptDialog("AD group permission denied",
            $"AD denied adding {username} to {groupName}. Enter an account delegated to manage this group, or choose Cancel to skip this group.", null);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result is not {} entered) return null;
        if (string.IsNullOrWhiteSpace(entered.Username) || entered.Password.Length == 0)
            throw new InvalidOperationException("A delegated username and password are required to retry this group.");
        return AdCredentialContext.FromPlainText(entered.Username, entered.Password);
    }
    private async Task RunAsync()
    {
        if(_running)return;
        var needsCloud=_job.Steps["Cloud usage location"].State!="Verified" || _job.Steps["Microsoft 365 license"].State is not ("Verified" or "Not required") || _job.Steps["All Staff membership"].State!="Verified";
        if (!_job.Complete && needsCloud)
        {
            try {
                OnboardingAutomation.RequireService(_inventoryPath);
                if(OnboardingAutomation.IsExcluded(_job.Plan.OrganizationalUnitDn,OnboardingAutomation.ExcludedOus(_inventoryPath)))
                    throw new InvalidOperationException("This account's OU is excluded from Microsoft 365 synchronization. An administrator must choose a cloud-synced OU before onboarding can finish.");
            }
            catch (Exception ex) { Append(ex.Message); return; }
        }
        using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(_job.Plan.TicketNumber);
        _running=true;_retry.Enabled=false;_stopButton.Enabled=true;_stop?.Dispose();_stop=new();
        var password=_initialPassword??"";_initialPassword=null;
        IDisposable? lease=null;OnboardingRunLog? log=null;
        try
        {
            try{lease=_jobs.Acquire(_job.Id);}catch(IOException){throw new IOException("Another Inventory Manager session is running this onboarding. Wait for that attempt to finish.");}
            _job=_jobs.Get(_job.Id);
            _jobs.EnsureSetupSteps(_job);
            if(_job.Complete){Render();return;}
            log=new(_inventoryPath,_job.Plan.SamAccountName,_actor);
            _job.Status="Running";_job.LastError="";_jobs.Save(_job);Render();
            log.Write("Queue","Started","Job "+_job.Id+"; resuming verified checkpoints.");
            _audit.Record(SecurityEventType.OnboardingStarted,SecuritySeverity.Info,_actor,_job.Plan.SamAccountName,"Queued onboarding attempt "+_job.Id+"; log "+log.LogPath);
            var runner=new OnboardingJobRunner(_ad,_jobs,_inventoryPath,_actor,_audit,log,AskForGroupAdmin);
            if(_job.LegacyIdentityConfirmationRequired)
            {
                var user=await Task.Run(()=>_ad.GetUser(_job.Plan.SamAccountName));
                if(user is null)throw new InvalidOperationException("The previously created account is missing.");
                var sid=await Task.Run(()=>_ad.GetUserSid(_job.Plan.SamAccountName));
                var prompt=$"Resume this previous incomplete onboarding?\r\n\r\nAccount: {user.SamAccountName}\r\nName: {user.GivenName} {user.Surname}\r\nUPN: {user.UserPrincipalName}\r\nAD SID: {sid}\r\nOriginal log: {_job.SourceLog}\r\n\r\nThe existing account will be bound to this queue entry. Creation and password setup will be skipped after profile verification.";
                if(MessageBox.Show(this,prompt,"Confirm previous onboarding identity",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)throw new OperationCanceledException("Previous account identity was not confirmed. Job remains queued.");
                await Task.Run(()=>runner.VerifyLegacyIdentity(_job));
            }
            try{await Task.Run(()=>runner.RunLocal(_job,password,Append,_stop.Token));}
            catch(OnboardingPasswordRequiredException)
            {
                var entered=AskPassword();if(entered is null)throw new OperationCanceledException("Temporary password not supplied; onboarding remains queued.");
                password=entered;
                await Task.Run(()=>runner.RunLocal(_job,password,Append,_stop.Token));
            }
            _stop.Token.ThrowIfCancellationRequested();
            Render();
            if(needsCloud) await RunAutomatedCloudAsync(log, _stop.Token);
            OnboardingCompletion.TryComplete(_jobs, _job, _inventoryPath, _actor, _audit);
            _job.Status=_job.Complete?"Completed":"Incomplete";_jobs.Save(_job);
            if(_job.Complete)
            {
                log.Write("Run","Succeeded","All required onboarding steps verified.");
                _log($"Onboarding completed and verified: {_job.Plan.LastName}, {_job.Plan.FirstName} ({_job.Plan.SamAccountName}).",AppLogLevel.Info);
                var skipped = _job.Steps.Where(s => s.Value.State == "Skipped" && s.Key.StartsWith("Group: ", StringComparison.Ordinal))
                    .Select(s => s.Key["Group: ".Length..]).ToArray();
                Append(skipped.Length == 0 ? "Completed: every required step is verified."
                    : "Onboarding completed. AD denied these group assignments: " + string.Join(", ", skipped) + ". See the skipped steps above.");
            }
            else
            {
                var pending=string.Join("; ",_job.Steps.Where(s=>!OnboardingJob.IsSettled(s)).Select(s=>s.Key+": "+s.Value.Detail));
                _job.LastError=pending;_jobs.Save(_job);
                _log($"Onboarding remains queued for {_job.Plan.SamAccountName}: {pending}",AppLogLevel.Warning);
                _audit.Record(SecurityEventType.OnboardingFailed,SecuritySeverity.Warning,_actor,_job.Plan.SamAccountName,"Queued onboarding has incomplete steps: "+pending+"; queued job "+_job.Id+"; ticket "+_job.Plan.TicketNumber+".");
                Append("Incomplete — remains in Onboarding Queue. "+pending);
                log.Write("Run","Incomplete",pending);
            }
        }
        catch(OperationCanceledException) when(_stop?.IsCancellationRequested == true)
        {
            if(lease is not null)
            {
                _job.Status="Incomplete";_job.LastError="Paused locally. Synchronization/licensing may continue on the server. Exchange must be completed in the onboarding window.";
                try{_jobs.Save(_job);}catch(IOException){}
            }
        }
        catch(Exception ex)
        {
            var message=OnboardingRunLog.Sanitize(ex.GetBaseException().Message);
            if(password.Length>0)message=message.Replace(password,"[redacted]",StringComparison.Ordinal);
            Append("Incomplete — "+message);
            if(lease is not null)
            {
                _job.Status="Incomplete";_job.LastError=message;
                foreach(var key in _job.Steps.Where(s=>s.Value.State=="Running").Select(s=>s.Key).ToArray())_job.Steps[key]=new("Unconfirmed",message,DateTimeOffset.UtcNow);
                try{_jobs.Save(_job);log?.Write("Run","Incomplete",message);}catch(IOException){Append("Shared queue/log update failed. Existing checkpoints remain; reopen the queue before retrying.");}
                _audit.Record(SecurityEventType.OnboardingFailed,SecuritySeverity.Warning,_actor,_job.Plan.SamAccountName,"Queued onboarding incomplete: "+message+"; queued job "+_job.Id+"; ticket "+_job.Plan.TicketNumber+".");
                _log($"Onboarding remains queued for {_job.Plan.SamAccountName}: {message}",AppLogLevel.Warning);
            }
        }
        finally
        {
            password="";lease?.Dispose();_running=false;_stopButton.Enabled=false;Render();log?.FlushShared();
            try{_changed?.Invoke();}catch(IOException ex){Append("Could not refresh the main inventory view: "+ex.Message);}
        }
    }
}

using System.Diagnostics;
using System.Text.Json;
using InventoryManager.App.Onboarding;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public sealed class ReturnToWorkDialog : Form
{
    private readonly IAdService _ad;
    private readonly ISecurityAudit _audit;
    private readonly string _actor,_username;
    private readonly ReturnToWorkStore _store;
    private ReturnToWorkJob? _job;
    private UserReactivationSnapshot? _before;
    private ReturnAccessPlan _access=new();
    private readonly Action _pending;
    private readonly Func<ReturnToWorkJob,bool> _device;
    private readonly FlowLayoutPanel _setup=new(){Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=true,Padding=new Padding(15)};
    private readonly TextBox _ticket=new(){Width=480},_description=new(){Width=680},_admin=new(){Width=400,Text="service-admin@contoso.example"};
    private readonly TextBox _password=new(){Width=330,UseSystemPasswordChar=true},_confirm=new(){Width=330,UseSystemPasswordChar=true};
    private readonly ComboBox _ou=new(){Width=680,DropDownStyle=ComboBoxStyle.DropDownList,DisplayMember=nameof(AdOrganizationalUnitInfo.DistinguishedName),DropDownWidth=1000};
    private readonly CheckBox _move=new(){Text="Move to an active OU",Checked=true,AutoSize=true};
    private readonly CheckBox _unlock=new(){Text="Unlock account",Checked=true,AutoSize=true};
    private readonly CheckBox _expiration=new(){Text="Clear old account expiration (no end date)",Checked=true,AutoSize=true};
    private readonly CheckBox _reset=new(){Text="Set a temporary password and require change at next sign-in",Checked=true,AutoSize=true};
    private readonly CheckBox _manager=new(){Text="Remove the reviewed manager mailbox grants added during offboarding",AutoSize=true};
    private readonly CheckBox _needsDevice=new(){Text="A current, enabled device assignment is required before finishing",Checked=true,AutoSize=true};
    private readonly CheckBox _reviewCloud=new(){Text="Review saved cloud license/list selections again on this retry",AutoSize=true};
    private readonly CheckedListBox _groups=new(){Width=680,Height=190,CheckOnClick=true,DisplayMember=nameof(ReturnGroup.Name)};
    private readonly Label _account=new(){Text="Loading the person...",AutoSize=true,MaximumSize=new Size(680,0)};
    private readonly Label _history=new(){AutoSize=true,MaximumSize=new Size(680,0)};
    private readonly TextBox _status=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    private readonly Button _run=new(){Text="Start return to work",AutoSize=true,Enabled=false};
    private readonly Button _close=new(){Text="Close",DialogResult=DialogResult.Cancel,AutoSize=true};
    private bool _busy,_saved;
    private bool _reviewCloudRequested;
    public bool Attempted{get;private set;}

    public ReturnToWorkDialog(IAdService ad,ISecurityAudit audit,string actor,string username,ReturnToWorkStore store,Action pending,Func<ReturnToWorkJob,bool> device,ReturnToWorkJob? existing=null)
    {
        _ad=ad;_audit=audit;_actor=actor;_username=username;_store=store;_pending=pending;_device=device;_job=existing;_saved=existing is not null;
        Icon=AppIcon.Shared;Text="Return to work — "+username;Size=new Size(780,790);MinimumSize=new Size(740,620);StartPosition=FormStartPosition.CenterParent;
        var tabs=new TabControl{Dock=DockStyle.Fill};var configure=new TabPage("Review returning employee");var results=new TabPage("Progress / retry");
        configure.Controls.Add(_setup);results.Controls.Add(_status);tabs.TabPages.AddRange([configure,results]);
        void Label(string text)=>_setup.Controls.Add(new Label{Text=text,AutoSize=true,MaximumSize=new Size(680,0),Margin=new Padding(3,12,3,3)});
        _setup.Controls.Add(_account);Label("Ticket #");_setup.Controls.Add(_ticket);RequiredTicketField.Attach(_ticket);
        _setup.Controls.Add(_move);_setup.Controls.Add(_ou);_setup.Controls.Add(_unlock);_setup.Controls.Add(_expiration);
        Label("Microsoft 365 administrator");_setup.Controls.Add(_admin);
        Label("Reviewed job title / AD description");_setup.Controls.Add(_description);
        _setup.Controls.Add(_reset);Label("Temporary password");_setup.Controls.Add(_password);Label("Confirm temporary password");_setup.Controls.Add(_confirm);
        _setup.Controls.Add(_history);
        var historyButton=new Button{Text="Choose offboarding history...",AutoSize=true};_setup.Controls.Add(historyButton);
        Label("Restore checked AD groups (includes synchronized distribution lists). Uncheck access the returning employee no longer needs.");_setup.Controls.Add(_groups);
        var addGroups=new Button{Text="Add groups...",AutoSize=true};_setup.Controls.Add(addGroups);
        var sync=new Button{Text="Push sync...",AutoSize=true};_setup.Controls.Add(sync);
        sync.Click+=(_,_)=>{if(!_busy)new DeltaSyncDialog(_ad,_actor,_audit,(m,_)=>Append(m)).ShowDialog(this);};
        _setup.Controls.Add(_manager);_setup.Controls.Add(_needsDevice);_setup.Controls.Add(_reviewCloud);
        Label("The run will prompt you to review Microsoft 365 licenses and cloud distribution lists. It converts the mailbox to a regular user mailbox, enables cloud sign-in, shows it in address lists, clears forwarding and automatic replies, and restores mailbox access protocols. Successful steps are saved in the shared queue. Devices are assigned through Transfer device / Transfer User; this workflow verifies the assignment when required.");
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=58,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(12)};
        buttons.Controls.AddRange([_close,_run]);Controls.Add(tabs);Controls.Add(buttons);CancelButton=_close;
        _move.CheckedChanged+=(_,_)=>_ou.Enabled=_move.Checked&&!_saved;
        _reset.CheckedChanged+=(_,_)=>_password.Enabled=_confirm.Enabled=_reset.Checked&&!_busy;
        historyButton.Click+=async(_,_)=>
        {
            if(_busy||_before is null)return;
            using var choose=new OpenFileDialog{Filter="Offboarding history|invmgr-offboard-session-*.json",InitialDirectory=Path.GetDirectoryName(_store.LogRoot)};
            if(choose.ShowDialog(this)==DialogResult.OK)try{await ImportHistory(choose.FileName);}catch(Exception ex){MessageBox.Show(this,ex.Message,"History was not imported");}
        };
        addGroups.Click+=(_,_)=>
        {
            if(_busy)return;
            using var picker=new GroupPickerDialog(_ad,PrivilegedGroupGrantPolicy.IsAllowed(_actor));
            if(picker.ShowDialog(this)==DialogResult.OK)foreach(var selected in picker.SelectedGroups)
            {
                var group=_ad.GetGroupByDistinguishedName(selected.DistinguishedName);
                if(group?.Sid is null)continue;
                AddGroup(new(group.Name,group.DistinguishedName,group.Sid,group.Mail));
            }
        };
        Shown+=async(_,_)=>
        {
            SetBusy(true);
            try
            {
                var loaded=await Task.Run(()=>(_ad.GetUserReactivationSnapshot(_username),_ad.ListOrganizationalUnits()));
                new UserReactivationService(_ad,_audit,_actor).CheckAccess(_username);
                _before=_job?.Before??loaded.Item1;
                if(_job is null&&loaded.Item1.Enabled)throw new InvalidOperationException("This person is already enabled. Open their pending job in Return to work queue, or use their normal account controls.");
                _account.Text=$"{loaded.Item1.Identity.Names.DisplayName} ({_username})\r\n{loaded.Item1.Identity.DistinguishedName}";
                _ou.Items.AddRange(loaded.Item2.OrderBy(o=>o.DistinguishedName).Cast<object>().ToArray());_ou.SelectedIndex=-1;
                if(_job is not null)
                {
                    _access=_job.Access;RequiredTicketField.Set(_ticket,_job.Ticket);_admin.Text=_job.CloudAdmin;_description.Text=_access.Description;
                    _move.Checked=_job.DestinationOu.Length>0;_ou.SelectedItem=_ou.Items.Cast<AdOrganizationalUnitInfo>().FirstOrDefault(o=>o.DistinguishedName.Equals(_job.DestinationOu,StringComparison.OrdinalIgnoreCase));
                    _unlock.Checked=_job.Unlock;_expiration.Checked=_job.ClearExpiration;_reset.Checked=_job.ResetPassword;_manager.Checked=_job.RemoveManagerAccess;_needsDevice.Checked=_job.DeviceRequired;
                    foreach(var group in _job.Groups)AddGroup(group);_run.Text="Retry incomplete return";
                    _history.Text="Saved reviewed plan. "+_access.SourceHistory;Append(_job.Error);ShowSteps(_job);
                    _password.Enabled=_confirm.Enabled=_job.ResetPassword&&_job.Steps.GetValueOrDefault("Password")!="Verified";
                }
                else
                {
                    _description.Text=_ad.GetUser(_username)?.Description??"";
                    var paths=await Task.Run(()=>_store.Histories(Path.GetDirectoryName(_store.LogRoot)!,_before));
                    var prior=new List<ReturnAccessPlan>();var skipped=0;
                    foreach(var path in paths)try{var access=ReturnAccessPlan.Read(await File.ReadAllTextAsync(path),_before);access.SourceHistory=path;prior.Add(access);}catch(InvalidDataException){skipped++;}
                    if(prior.Count>0)try{await ImportPlan(ReturnAccessPlan.Merge(prior));_history.Text+=$"\r\nCombined {prior.Count} matching offboarding histories; {skipped} unverified/test histories excluded.";}catch(Exception ex){_history.Text="History could not be imported: "+ex.Message;}
                    else _history.Text="No verified saved offboarding history found. Choose the groups now; cloud licenses and distribution lists are selected during the run.";
                }
                _run.Enabled=_job?.Status!="Completed";
            }
            catch(Exception ex){Append(ex.Message);_before=null;tabs.SelectedTab=results;}
            finally{SetBusy(false);}
        };
        _run.Click+=async(_,_)=>
        {
            if(_busy||_before is null)return;
            try
            {
                if(!_saved)
                {
                    var ticket=RequiredTicketField.Read(_ticket);
                    if(_move.Checked&&_ou.SelectedItem is not AdOrganizationalUnitInfo)throw new InvalidOperationException("Choose the returning employee's active OU.");
                    if(!_admin.Text.Trim().EndsWith("@contoso.example",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Enter the Microsoft 365 administrator email address.");
                    if(_description.Text.StartsWith("Offboarded",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Replace the old offboarding description with the returning employee's job title/description.");
                    _access.Description=_description.Text.Trim();
                    _job=new(){Before=_before,Ticket=ticket,DestinationOu=_move.Checked?((AdOrganizationalUnitInfo)_ou.SelectedItem!).DistinguishedName:"",
                        Unlock=_unlock.Checked,ClearExpiration=_expiration.Checked,ResetPassword=_reset.Checked,DeviceRequired=_needsDevice.Checked,RemoveManagerAccess=_manager.Checked,
                        CloudAdmin=_admin.Text.Trim(),Actor=_actor,Access=_access,Groups=_groups.CheckedItems.Cast<ReturnGroup>().ToArray()};
                }
                if(_job is null)return;
                if(_saved)
                {
                    _job.Ticket=RequiredTicketField.Read(_ticket);_job.Access=_access;_job.Access.Description=_description.Text.Trim();
                    _job.Groups=_groups.CheckedItems.Cast<ReturnGroup>().ToArray();_job.RemoveManagerAccess=_manager.Checked;
                    _job.DeviceRequired=_needsDevice.Checked;_job.CloudAdmin=_admin.Text.Trim();_job.ResetPassword=_reset.Checked;_job.Unlock=_unlock.Checked;
                    _job.ClearExpiration=_expiration.Checked;
                }
                if(_job.ResetPassword&&_job.Steps.GetValueOrDefault("Password")!="Verified"&&(string.IsNullOrWhiteSpace(_password.Text)||_password.Text!=_confirm.Text))throw new InvalidOperationException("Enter and confirm the temporary password.");
                _pending();
                var managerList=_job.RemoveManagerAccess?string.Join("\r\n",_job.Access.ManagerGrants.Select(g=>$"  {g.Manager}: {g.Right}")):"Manager mailbox grants will be retained.";
                if(MessageBox.Show(this,$"Run return to work for {_username}?\r\n\r\nOU: {(_job.DestinationOu.Length>0?_job.DestinationOu:_job.Before.ParentDn)}\r\nRestore {_job.Groups.Length} reviewed AD groups.\r\nClear account expiration: {_job.ClearExpiration}. Reset password: {_job.ResetPassword}.\r\nReview licenses and distribution lists in the sign-in windows.\r\nConvert shared mailbox back to a regular user mailbox and clear offboarding mail settings.\r\n{managerList}\r\n\r\nTicket: {TicketRequirement.Display(_job.Ticket)}", "Confirm return to work",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                if(!_saved){_store.Create(_job);_saved=true;}
                else{using var edit=_store.Acquire(_job.Id);var latest=_store.Get(_job.Id);if(latest.Status=="Completed")throw new InvalidOperationException("This return to work has already completed.");_job.Steps=latest.Steps;_job.Status=latest.Status;_store.Save(_job);}
                var password=_password.Text;var confirmation=_confirm.Text;_reviewCloudRequested=_reviewCloud.Checked;SetBusy(true);Attempted=true;tabs.SelectedTab=results;
                _status.Clear();Append("Starting the reviewed return-to-work attempt. Previous outcomes remain in the shared audit history.");
                try
                {
                    await Task.Run(()=>new ReturnToWorkRunner(_ad,_audit,_actor,_store).Run(_job.Id,password,confirmation,RunCloud,_device,_pending));
                    Append("Return to work completed. All selected tasks were verified.");
                }
                finally{password=confirmation="";_password.Clear();_confirm.Clear();_job=_store.Get(_job.Id);ShowSteps(_job);SetBusy(false);}
            }
            catch(Exception ex){Append("Incomplete: "+ex.Message+"\r\nUse File > Return to work queue to retry after resolving it.");}
        };
        FormClosing+=(_,e)=>{if(_busy)e.Cancel=true;};FormClosed+=(_,_)=>{_password.Clear();_confirm.Clear();};
    }

    private void AddGroup(ReturnGroup group)
    {
        if(!_groups.Items.Cast<ReturnGroup>().Any(g=>g.Sid==group.Sid))_groups.Items.Add(group,true);
    }
    private async Task ImportHistory(string path)
    {
        var plan=ReturnAccessPlan.Read(await File.ReadAllTextAsync(path),_before!);plan.SourceHistory=path;
        await ImportPlan(plan);
    }
    private async Task ImportPlan(ReturnAccessPlan plan)
    {
        var groups=await Task.Run(()=>plan.GroupDns.Select(dn=>_ad.GetGroupByDistinguishedName(dn)??throw new InvalidOperationException("Recorded AD group unavailable: "+dn))
            .Concat(plan.SyncedGroupGuids.Select(g=>_ad.GetReturnGroupByGuid(g)??throw new InvalidOperationException("Recorded synchronized group unavailable: "+g))).ToArray());
        _access=plan;_description.Text=plan.Description;_groups.Items.Clear();
        foreach(var group in groups){if(group.Sid is null)throw new InvalidOperationException("Recorded group has no verified SID: "+group.Name);AddGroup(new(group.Name,group.DistinguishedName,group.Sid,group.Mail));}
        _history.Text=$"Prior access loaded. Review {_groups.Items.Count} AD groups, {plan.Distributions.Length} cloud distribution lists and {plan.SkuIds.Length} prior licenses.\r\nRecorded manager grants: "+string.Join(", ",plan.ManagerGrants.Select(g=>$"{g.Manager} ({g.Right})"));
    }
    private void SetBusy(bool value)
    {
        _busy=value;_close.Enabled=!value;_run.Enabled=!value&&_before is not null&&_job?.Status!="Completed";
        _setup.Enabled=!value&&_job?.Status!="Completed";
        if(_saved){_move.Enabled=false;_ou.Enabled=false;}
        if(_saved){_password.Enabled=_confirm.Enabled=!value&&_job?.ResetPassword==true&&_job.Steps.GetValueOrDefault("Password")!="Verified";}
    }
    private void Append(string text)
    {
        if(IsDisposed)return;if(InvokeRequired){BeginInvoke(()=>Append(text));return;}
        _status.AppendText(text+Environment.NewLine);
    }
    private void ShowSteps(ReturnToWorkJob job){foreach(var step in job.Steps)Append(step.Key+": "+step.Value);}
    private async Task RunCloud(ReturnToWorkJob job)
    {
        var folder=Path.Combine(_store.LogRoot,job.Id);Directory.CreateDirectory(folder);var runId=Guid.NewGuid().ToString("N");
        var resultPath=Path.Combine(folder,runId+".result.json");var logPath=Path.Combine(folder,runId+".log");
        var script=Path.Combine(AppContext.BaseDirectory,"ReturnToWorkCloud.ps1");
        using var held=new FileStream(script,FileMode.Open,FileAccess.Read,FileShare.Read);
        var signature=ScriptSignatureVerifier.Verify(script,OffboardingScriptSigning.AllowedSignerThumbprints);
        if(!signature.IsValid)throw new InvalidOperationException("Return-to-work cloud helper signature refused: "+signature.Detail);
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe"))
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"-NoProfile","-STA","-ExecutionPolicy","Bypass","-File",script,"-PlanPath",Path.Combine(_store.Root,job.Id+".json"),"-StatePath",Path.Combine(folder,"cloud-selections.json"),"-ResultPath",resultPath,"-RunId",runId})start.ArgumentList.Add(arg);
        if(_reviewCloudRequested)start.ArgumentList.Add("-ReviewSelections");
        using var process=OperatorProcessIdentity.Start(start);var started=DateTimeOffset.UtcNow;
        using var lifetime=OperatorProcessIdentity.BindLifetime(process);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var cancel=timeout.Token.Register(()=>{try{if(!process.HasExited)process.Kill();}catch{}});
        using var log=new StreamWriter(logPath,false){AutoFlush=true};
        var error=process.StandardError.ReadToEndAsync();
        while(await process.StandardOutput.ReadLineAsync() is {} line){await log.WriteLineAsync(line);Append(line);}
        await process.WaitForExitAsync();var errors=await error;if(errors.Length>0){await log.WriteLineAsync(errors);Append(errors);}
        timeout.Token.ThrowIfCancellationRequested();
        if(!File.Exists(resultPath))throw new InvalidOperationException("No cloud verification result was returned. The job remains queued.");
        using var json=JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));var result=json.RootElement;
        string S(string name)=>result.GetProperty(name).GetString()??"";
        if(S("RunId")!=runId||S("JobId")!=job.Id||S("ExpectedSid")!=job.Before.Identity.Sid)throw new InvalidOperationException("Cloud result identity did not match this attempt.");
        if(process.ExitCode!=0||S("Status")!="Verified")throw new InvalidOperationException(S("Error"));
        if(!Guid.TryParse(S("UserId"),out var id)||id==Guid.Empty||!DateTimeOffset.TryParse(S("VerifiedAtUtc"),out var at)||at<started.AddSeconds(-5)||at>DateTimeOffset.UtcNow.AddSeconds(5))throw new InvalidOperationException("Cloud verification was stale or incomplete.");
        var steps=result.GetProperty("Steps").EnumerateArray().Select(x=>x.GetString()).ToHashSet();
        if(!new[]{"Microsoft 365 licenses","Microsoft 365 sign-in","Regular user mailbox","Address lists, forwarding and automatic replies","Mailbox access protocols","Distribution lists"}.All(steps.Contains))throw new InvalidOperationException("Not all required cloud actions were verified.");
    }
}

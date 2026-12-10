using System.Diagnostics;
using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
namespace InventoryManager.App.Dialogs;

public sealed class ProfileRepairDialog:Form
{
    private readonly IAdService _ad;private readonly IRequiredSecurityAudit _audit;private readonly string _actor,_username,_root;private readonly Action _checkPending;
    private readonly TextBox _admin=new(){Width=400},_ticket=new(){Width=260};
    private readonly TextBox _output=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both};
    private readonly Button _scan=new(){Text="Inspect and review repairs…",AutoSize=true},_close=new(){Text="Close",AutoSize=true};
    private readonly Label _status=new(){AutoSize=true,Text="Ready to inspect.",Margin=new(6,8,3,3)};
    private readonly ProgressBar _progress=new(){Width=80,Height=18,Visible=false,Style=ProgressBarStyle.Marquee,Margin=new(6,6,3,3)};
    private readonly System.Windows.Forms.Timer _clock=new(){Interval=1000};
    private readonly Stopwatch _elapsed=new();
    private string _stage="Ready to inspect.";
    private bool _busy;
    public ProfileRepairDialog(IAdService ad,IRequiredSecurityAudit audit,string actor,string username,string dataPath,Action checkPending,Action<IWin32Window> showHistory)
    {
        ProfileRepairPolicy.CheckOwner(actor);_ad=ad;_audit=audit;_actor=actor;_username=username;_root=Path.Combine(Path.GetDirectoryName(dataPath)!,"Logs","ProfileRepairs");_checkPending=checkPending;
        Icon=AppIcon.Shared;Text="Repair Microsoft 365 profile — "+username;Size=new(800,570);MinimumSize=new(650,480);StartPosition=FormStartPosition.CenterParent;
        _admin.Text=HappyFoxTicketRouting.Assignee(actor)+"@contoso.example";
        var setup=new FlowLayoutPanel{Dock=DockStyle.Top,Height=195,FlowDirection=FlowDirection.TopDown,Padding=new(12),WrapContents=false};
        setup.Controls.Add(new Label{Text="Inspect this person's mailbox and license, then review the settings to restore. Available only to suexampleowner.",AutoSize=true,MaximumSize=new(580,0)});
        setup.Controls.Add(new Label{Text="Microsoft 365 administrator",AutoSize=true});setup.Controls.Add(_admin);
        setup.Controls.Add(new Label{Text="Ticket #",AutoSize=true});
        var ticketRow=new FlowLayoutPanel{Width=580,Height=40,WrapContents=false};ticketRow.Controls.Add(_ticket);RequiredTicketField.Attach(_ticket);setup.Controls.Add(ticketRow);
        var history=new Button{Text="Successful repairs…",AutoSize=true};
        history.Click+=(_,_)=>showHistory(this);
        var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=75,Padding=new(10,4,0,0)};bar.Controls.AddRange([_scan,history,_close,_progress,_status]);
        bar.SetFlowBreak(_close,true);
        _clock.Tick+=(_,_)=>RefreshStatus();
        Disposed+=(_,_)=>_clock.Dispose();
        Controls.Add(_output);Controls.Add(setup);Controls.Add(bar);_close.Click+=(_,_)=>Close();_scan.Click+=async(_,_)=>await RunAsync();
        FormClosing+=(_,e)=>{if(_busy){e.Cancel=true;Append("Finish or cancel the Microsoft sign-in/review window first. Repair results will be verified before closing.");}};
    }
    private void Append(string text){if(IsDisposed)return;if(InvokeRequired){BeginInvoke(()=>Append(text));return;}_output.AppendText(OnboardingRunLog.Sanitize(text)+Environment.NewLine);}
    private void RefreshStatus()=>_status.Text=_busy?$"{_stage} ({_elapsed.Elapsed:mm\\:ss})":_stage;
    private void SetStage(string text)
    {
        if(IsDisposed)return;
        if(InvokeRequired){BeginInvoke(()=>SetStage(text));return;}
        _stage=text;
        _progress.Visible=_busy && !text.StartsWith("Waiting for your review",StringComparison.Ordinal);
        RefreshStatus();
    }
    private async Task RunAsync()
    {
        if(_busy)return;
        try
        {
            ProfileRepairPolicy.CheckOwner(_actor);OperatorProcessIdentity.AssertAdCredentials(_ad.Credentials);_checkPending();
            var credentialName=(_ad.Credentials?.Username??"").Split('\\').Last().Split('@')[0];
            ProfileRepairPolicy.CheckOwner(credentialName);
            var ticket=RequiredTicketField.Read(_ticket);
            if(!System.Text.RegularExpressions.Regex.IsMatch(_admin.Text.Trim(),@"\A[^\s@]+@[^\s@]+\.[^\s@]+\z"))throw new InvalidOperationException("Enter the administrator's full sign-in address.");
            _busy=true;_scan.Enabled=false;_close.Enabled=false;_admin.Enabled=false;_ticket.Enabled=false;
            _elapsed.Restart();_clock.Start();
            SetStage("Checking the selected Active Directory account…");
            Append(_stage);
            var snapshot=await Task.Run(()=>{new UserReactivationService(_ad,_audit,_actor).CheckAccess(_username);return _ad.GetUserReactivationSnapshot(_username);});
            if(!snapshot.Enabled)throw new InvalidOperationException("This AD account is disabled. Use Return to work to restore it before repairing mailbox settings.");
            var id=Guid.NewGuid().ToString("N");var userFolder=Path.Combine(_root,Guid.Parse(snapshot.Identity.ObjectGuid).ToString("N"));Directory.CreateDirectory(userFolder);
            using var lease=new FileStream(Path.Combine(userFolder,"repair.runlock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var folder=Path.Combine(userFolder,id);Directory.CreateDirectory(folder);
            var plan=new ProfileRepairPlan(id,_actor,_username,snapshot.Identity.Sid,snapshot.Identity.UserPrincipalName,_admin.Text.Trim(),ticket,DateTimeOffset.UtcNow);
            var planPath=Path.Combine(folder,"plan.json");var resultPath=Path.Combine(folder,"result.json");
            File.WriteAllText(planPath,JsonSerializer.Serialize(plan,new JsonSerializerOptions{WriteIndented=true}));
            using var taskTicket=TicketRequirement.Begin(ticket);
            _audit.RecordRequired(SecurityEventType.ProfileRepairRequested,SecuritySeverity.Warning,_actor,_username,$"Profile repair inspection {id}; AD SID {plan.ExpectedSid}; ticket {ticket}; shared log {folder}. Settings require explicit review in the repair window.");
            var script=Path.Combine(AppContext.BaseDirectory,"ProfileRepairCloud.ps1");using var held=new FileStream(script,FileMode.Open,FileAccess.Read,FileShare.Read);
            var sig=ScriptSignatureVerifier.Verify(script,OffboardingScriptSigning.AllowedSignerThumbprints);if(!sig.IsValid)throw new InvalidOperationException("Profile repair script signature refused: "+sig.Detail);
            _checkPending();
            var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"-NoProfile","-STA","-ExecutionPolicy","Bypass","-File",script,"-PlanPath",planPath,"-ResultPath",resultPath,"-JournalPath",Path.Combine(folder,"actions.jsonl")})start.ArgumentList.Add(arg);
            start.ArgumentList.Add("-OwnerHandle");
            start.ArgumentList.Add(Handle.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
            Append("Microsoft sign-in will open. Review the inspected settings before choosing Apply selected repairs.\r\nShared log: "+folder);
            using var process=OperatorProcessIdentity.Start(start);using var lifetime=OperatorProcessIdentity.BindLifetime(process);
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(20));using var cancel=timeout.Token.Register(()=>{try{if(!process.HasExited)process.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}});
            using var log=new StreamWriter(Path.Combine(folder,"progress.log")){AutoFlush=true};
            const string progressPrefix="Repair progress: ";
            var errors=await HelperOutputReader.ReadAsync(process,line=>
            {
                log.WriteLine(line);
                if(line.StartsWith(progressPrefix,StringComparison.Ordinal))
                {
                    var stage=line[progressPrefix.Length..];
                    SetStage(stage);
                    Append(stage);
                }
                else Append(line);
            },timeout.Token);
            if(errors.Length>0){log.WriteLine(errors);Append(errors);}
            timeout.Token.ThrowIfCancellationRequested();
            if(!File.Exists(resultPath))throw new InvalidOperationException("No repair verification was returned. Review the shared log before retrying; changes may have applied.");
            var result=ProfileRepairPolicy.ReadResult(await File.ReadAllTextAsync(resultPath),plan,DateTimeOffset.UtcNow);
            foreach(var step in result.Steps)Append(ProfileRepairPolicy.Label(step.Action)+": "+step.State+" — "+step.Detail);
            if(result.Status=="Reviewed"){SetStage("Inspection complete.");Append("Inspection complete. No repairs applied.");return;}
            if(process.ExitCode!=0 || result.Status!="Verified")throw new InvalidOperationException(result.Error.Length>0?result.Error:"Some selected repairs failed or remain unconfirmed. Review individual results and inspect again before retrying.");
            _audit.RecordRequired(SecurityEventType.ProfileRepairCompleted,SecuritySeverity.Info,_actor,_username,$"Profile repair {id}: "+string.Join(", ",result.Steps.Select(s=>s.Action))+" verified; ticket "+ticket+". Teams search visibility is not independently verified.");
            var summary="Microsoft 365 profile repair completed for "+_username+". Verified settings: "+string.Join(", ",result.Steps.Select(s=>ProfileRepairPolicy.Label(s.Action)))+". Teams search may need time to refresh; Teams search results have not been independently verified.";
            _audit.RecordRequired(SecurityEventType.TicketActionReported,SecuritySeverity.Info,_actor,_username,JsonSerializer.Serialize(new TicketActionPayload("Microsoft 365 profile repair completed",summary,ticket)));
            Append("Selected repairs verified. Sign out of Teams and sign back in, then test people search. A separate incomplete Return to work job remains incomplete until its own steps verify.");
            SetStage("Selected repairs verified.");
        }
        catch(Exception ex){SetStage("Check the log above for details.");Append(ex.Message);_audit.Record(SecurityEventType.ProfileRepairFailed,SecuritySeverity.Warning,_actor,_username,"Profile repair failed/unconfirmed: "+OnboardingRunLog.Sanitize(ex.Message));}
        finally{_busy=false;_clock.Stop();_elapsed.Stop();_progress.Visible=false;RefreshStatus();_scan.Enabled=true;_close.Enabled=true;_admin.Enabled=true;_ticket.Enabled=true;}
    }
}

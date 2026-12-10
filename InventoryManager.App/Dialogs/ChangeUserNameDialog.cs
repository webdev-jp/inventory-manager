using InventoryManager.App.Onboarding;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public sealed class ChangeUserNameDialog : Form
{
    private readonly TextBox _first=new(){Width=350,MaxLength=64};
    private readonly TextBox _last=new(){Width=350,MaxLength=64};
    private readonly TextBox _display=new(){Width=350,MaxLength=256};
    private readonly TextBox _ticket=new(){Width=350};
    private readonly TextBox _before=new(){Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Top,Height=125};
    private readonly Label _status=new(){Dock=DockStyle.Fill,Padding=new Padding(12),Text="Loading verified AD account…"};
    private readonly Button _apply=new(){Text="Preview & apply name change",AutoSize=true,Enabled=false};
    private readonly Button _sync=new(){Text="Push Microsoft 365 sync…",AutoSize=true,Enabled=false};
    private readonly Button _verify=new(){Text="Verify Microsoft 365",AutoSize=true,Enabled=false};
    private readonly Button _sessions=new(){Text="Sign out of sessions…",AutoSize=true,Enabled=false};
    private readonly Button _pushTicket=new(){Text="Name change successful — push update to ticket",AutoSize=true,Enabled=false};
    private readonly UserNameChangeService _service;
    private readonly IAdService _ad;
    private readonly ISecurityAudit _audit;
    private readonly string _actor,_username;
    private readonly Func<string> _token;
    private readonly Func<UserNameSnapshot,UserNameSnapshot,string,string> _completed;
    private readonly Func<string,Task<string>> _push;
    private string _ticketUpdateId="";
    private UserNameSnapshot? _snapshot;
    private bool _busy;
    private string _appliedTicket="";
    public bool Changed {get;private set;}

    public ChangeUserNameDialog(IAdService ad,ISecurityAudit audit,string actor,string username,Func<string> token,Func<UserNameSnapshot,UserNameSnapshot,string,string> completed,Func<string,Task<string>> push,Action? signIn=null,IReadOnlyList<string>? devices=null,Func<UserNameSnapshot,NameChangeTicketDraft?>? loadDraft=null)
    {
        if(!UserNameChangePolicy.CanChange(actor))throw new UnauthorizedAccessException("Name changes are currently available only to suexampleowner.");
        _ad=ad;_audit=audit;_actor=actor;_username=username;_token=token;_completed=completed;_push=push;_service=new(ad,audit,actor);
        Text="Change person's name — "+username;ClientSize=new Size(730,530);MinimumSize=Size;StartPosition=FormStartPosition.CenterParent;ShowInTaskbar=false;
        var fields=new TableLayoutPanel{Dock=DockStyle.Top,ColumnCount=2,RowCount=4,Height=150,Padding=new Padding(12)};fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,150));fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        void Field(string label,Control control,int row){fields.Controls.Add(new Label{Text=label,AutoSize=true,Padding=new Padding(0,5,0,0)},0,row);fields.Controls.Add(control,1,row);}
        Field("First name:",_first,0);Field("Last name:",_last,1);Field("Display name:",_display,2);Field("Ticket #:",_ticket,3);
        // Ticket control needs its own panel so Create ticket sits beside the textbox.
        fields.Controls.Remove(_ticket);var ticketPanel=new FlowLayoutPanel{AutoSize=true,WrapContents=false,Dock=DockStyle.Fill};_ticket.Width=220;ticketPanel.Controls.Add(_ticket);RequiredTicketField.Attach(_ticket);fields.Controls.Add(ticketPanel,1,3);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=78,Padding=new Padding(10)};var close=new Button{Text="Close",AutoSize=true};close.Click+=(_,_)=>Close();buttons.Controls.AddRange([_apply,_sync,_verify,close]);
        buttons.Controls.Add(_sessions);buttons.Height=90;
        buttons.Controls.Add(_pushTicket);buttons.Height=120;
        _pushTicket.Click+=async(_,_)=>{
            if(_busy||_snapshot is null||_ticketUpdateId.Length==0)return;
            _busy=true;_pushTicket.Enabled=false;
            try{
                var current=await Task.Run(()=>_service.Load(_username));
                if(!UserNameChangePolicy.SameIdentityAndEmail(_snapshot,current)||_snapshot.Names!=current.Names)throw new InvalidOperationException("The account changed since this name update. Reload and review before pushing the ticket.");
                _status.Text=await _push(_ticketUpdateId);
            }catch(Exception ex){_status.Text="Ticket update needs attention: "+ex.Message;_pushTicket.Enabled=true;}
            finally{_busy=false;}
        };
        _sessions.Click+=(_,_)=>{if(_busy||_snapshot is null)return;try{var reference=_appliedTicket.Length>0?_appliedTicket:RequiredTicketField.Read(_ticket);using var sessionDialog=new NameChangeSignOutDialog(_ad,_audit,_actor,_snapshot,reference,_token,devices??[]);sessionDialog.ShowDialog(this);}catch(Exception ex){_status.Text=ex.Message;}};
        if(signIn is not null){var connect=new Button{Text="Sign in to Entra…",AutoSize=true};connect.Click+=(_,_)=>{if(!_busy)signIn();};buttons.Controls.Add(connect);buttons.Height=120;}
        Controls.Add(_status);Controls.Add(_before);Controls.Add(fields);Controls.Add(buttons);
        _apply.Click+=async(_,_)=>await ApplyAsync();
        _sync.Click+=(_,_)=>{if(_busy)return;using var scope=TicketRequirement.Begin(_appliedTicket);using var sync=new DeltaSyncDialog(_ad,_actor,_audit,(_,_)=>{});sync.ShowDialog(this);};
        _verify.Click+=async(_,_)=>await VerifyAsync();
        foreach(var field in new[]{_first,_last,_display})field.TextChanged+=(_,_)=>_sessions.Enabled=false;
        Shown+=async(_,_)=>{
            _busy=true;try{_snapshot=await Task.Run(()=>_service.Load(_username));_first.Text=_snapshot.Names.FirstName;_last.Text=_snapshot.Names.LastName;_display.Text=_snapshot.Names.DisplayName;
                _before.Text=$"Current AD name: {_snapshot.Names.FirstName} {_snapshot.Names.LastName}\r\nCurrent display name: {_snapshot.Names.DisplayName}\r\nEmail (unchanged): {_snapshot.Mail}\r\nSign-in (unchanged): {_snapshot.UserPrincipalName}\r\nAD username (unchanged): {_snapshot.Username}";
                _status.Text="Update the name fields, then review the before/after preview. The existing account, email addresses, usernames and AD object location are preserved.";_apply.Enabled=_verify.Enabled=true;
                if(loadDraft?.Invoke(_snapshot) is {} draft){_ticketUpdateId=draft.Id;_appliedTicket=draft.Ticket;RequiredTicketField.Set(_ticket,draft.Ticket);_ticket.Enabled=false;_first.ReadOnly=_last.ReadOnly=_display.ReadOnly=true;_apply.Enabled=false;_sync.Enabled=_pushTicket.Enabled=true;_status.Text="Name change successful. The ticket update is saved and has not been pushed. Use the push update button when ready.";}
            }catch(Exception ex){_status.Text=ex.Message;}finally{_busy=false;}
        };
        FormClosing+=(_,e)=>{if(_busy){e.Cancel=true;_status.Text="Wait for the current request to finish before closing.";}};
    }
    private async Task ApplyAsync()
    {
        if(_busy||_snapshot is null)return;
        var submitted=false;
        try{
            var values=UserNameChangePolicy.Validate(new(_first.Text,_last.Text,_display.Text));var ticket=RequiredTicketField.Read(_ticket);
            var preview=$"Account: {_snapshot.Username}\r\nTicket: {TicketRequirement.Display(ticket)}\r\n\r\nFirst name: {_snapshot.Names.FirstName} → {values.FirstName}\r\nLast name: {_snapshot.Names.LastName} → {values.LastName}\r\nDisplay name: {_snapshot.Names.DisplayName} → {values.DisplayName}\r\n\r\nEmail remains: {_snapshot.Mail}\r\nSign-in remains: {_snapshot.UserPrincipalName}\r\n\r\nApply these name fields to the existing AD account?";
            if(MessageBox.Show(this,preview,"Confirm name-only change",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            submitted=true;_busy=true;_apply.Enabled=_verify.Enabled=_sessions.Enabled=false;
            var original=_snapshot;var result=await Task.Run(()=>_service.Apply(original,values,ticket));
            _snapshot=result;Changed=true;_appliedTicket=ticket;_sync.Enabled=true;_first.ReadOnly=_last.ReadOnly=_display.ReadOnly=true;_ticket.Enabled=false;
            _status.Text="AD name verified. Email, aliases, sign-in, username, SID, object GUID, sync anchor and AD location were verified unchanged. Microsoft 365 is pending synchronization. Push a delta sync, then verify Microsoft 365. Teams may retain its cached name.";
            _ticketUpdateId=_completed(original,result,ticket);_pushTicket.Enabled=!TicketRequirement.IsBypass(ticket);
            if(TicketRequirement.IsBypass(ticket))_status.Text+=" Ticket skipped by owner; no ticket email will be sent.";
            _status.Text+="\r\nName change successful. Ticket update saved; use the push update button when ready.";
        }catch(Exception ex){_status.Text=ex.Message;_apply.Enabled=!submitted&&!Changed;}
        finally{_busy=false;_verify.Enabled=_snapshot is not null;}
    }
    private async Task VerifyAsync()
    {
        if(_busy||_snapshot is null)return;
        _sessions.Enabled=false;
        if(new UserNameValues(_first.Text.Trim(),_last.Text.Trim(),_display.Text.Trim())!=_snapshot.Names){_status.Text="Apply the entered name change in AD before verifying Microsoft 365 or signing out sessions.";return;}
        _busy=true;_verify.Enabled=false;
        try{
            _audit.Record(SecurityEventType.UserNameChangeCloudCheckRequested,SecuritySeverity.Info,_actor,_username,"Requested read-only Microsoft 365 name/identity verification; no cloud write.");
            var verified=await UserNameCloudVerifier.VerifyAsync(_snapshot,_snapshot.Names,_token());
            _sessions.Enabled=verified;
            _status.Text=verified?"Microsoft 365 directory name verified for the same synchronized AD identity. Teams and Outlook clients may still show cached names.":"Microsoft 365 still shows a different name. The AD update is retained; synchronization or cloud processing is pending.";
            if(verified)_audit.Record(SecurityEventType.UserNameChangeCloudVerified,SecuritySeverity.Info,_actor,_username,"Microsoft 365 given name, surname and display name verified against the same synchronized AD SID and unchanged sign-in/email.");
            else _audit.Record(SecurityEventType.UserNameChangeCloudUnconfirmed,SecuritySeverity.Info,_actor,_username,"Microsoft 365 name is not yet confirmed to match AD. No cloud write was performed.");
        }catch(Exception ex){_audit.Record(SecurityEventType.UserNameChangeCloudCheckFailed,SecuritySeverity.Warning,_actor,_username,"Microsoft 365 name verification could not complete. AD changes retained; no cloud write.");_status.Text=ex.Message;}finally{_busy=false;_verify.Enabled=true;}
    }
}

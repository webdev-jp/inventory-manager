using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Security;
using InventoryManager.App.Login;
using System.Security;
namespace InventoryManager.App.Onboarding;

public sealed class DeltaSyncDialog : Form
{
    public event Action<DeltaSyncResult>? SyncAccepted;
    private readonly IAdService _ad;
    private readonly string _actor;
    private readonly ISecurityAudit _audit;
    private readonly Action<string,AppLogLevel> _log;
    private readonly Label _status=new(){Dock=DockStyle.Fill,Padding=new(12),Text="Request a delta synchronization cycle on SYNC-SERVER. Use your signed-in SU account, or choose a different account for this request. The cycle processes all pending directory changes; cloud provisioning may continue afterward."};
    private readonly CheckBox _different=new(){Text="Use a different account for this sync",Dock=DockStyle.Top,Height=34,Padding=new(12,0,0,0)};
    private readonly Button _start=new(){Text="Push sync",AutoSize=true};
    private readonly Button _cancel=new(){Text="Cancel request",AutoSize=true,Enabled=false};
    private CancellationTokenSource? _stop;
    private bool _running;
    public DeltaSyncDialog(IAdService ad,string actor,ISecurityAudit audit,Action<string,AppLogLevel> log)
    {
        _ad=ad;_actor=actor;_audit=audit;_log=log;
        Text="Push sync — SYNC-SERVER";Size=new(650,280);MinimumSize=new(500,260);StartPosition=FormStartPosition.CenterParent;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=42};bar.Controls.AddRange([_start,_cancel]);Controls.Add(_status);Controls.Add(_different);Controls.Add(bar);
        _start.Click+=async(_,_)=>await PushAsync();_cancel.Click+=(_,_)=>_stop?.Cancel();
        FormClosing+=(_,e)=>{if(_running){e.Cancel=true;_stop?.Cancel();_status.Text="Stopping the request. A sync cycle may already have started on the server.";}};
    }
    private async Task PushAsync()
    {
        if(_running)return;
        SecureString? alternateSecret=null;
        try
        {
            AdCredentialContext? alternate=null;
            if(_different.Checked)
            {
                using var prompt=new CredentialPromptDialog("Sync — different account",
                    "Enter DOMAIN\\username or user@domain for an account allowed to run sync on SYNC-SERVER. Credentials are used for this request only.",null);
                if(prompt.ShowDialog(this)!=DialogResult.OK || prompt.Result is not {} entered)return;
                if(string.IsNullOrWhiteSpace(entered.Username)||entered.Password.Length==0)throw new InvalidOperationException("Enter a username and password for the alternate account.");
                alternateSecret=new SecureString();foreach(var ch in entered.Password)alternateSecret.AppendChar(ch);alternateSecret.MakeReadOnly();
                alternate=new AdCredentialContext(entered.Username.Trim(),alternateSecret);
            }
            var account=alternate?.Username??_ad.Credentials?.Username??_actor;
            if(MessageBox.Show(this,$"Start a delta sync cycle on SYNC-SERVER?\r\n\r\nRun as: {account}\r\n\r\nThis processes all pending AD changes. Cloud provisioning may continue afterward.","Confirm delta sync",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            _running=true;_start.Enabled=false;_different.Enabled=false;_cancel.Enabled=true;_stop?.Dispose();_stop=new();
            _status.Text="Requesting delta sync on SYNC-SERVER as "+account+"...";
            _log("Delta sync requested on SYNC-SERVER by app operator "+_actor+"; requested account "+account+".",AppLogLevel.Info);
            var result=await Task.Run(()=>DeltaSyncService.PushAsync(_ad,_actor,_audit,_stop.Token,alternate,SyncCyclePolicy.Delta));
            _status.Text=result.State+": "+result.Detail+"\r\nRemote account: "+result.RemoteActor;
            _log("Delta sync on "+result.Server+": "+result.State+". "+result.Detail,AppLogLevel.Info);
            if(result.State is "Started" or "Already running")SyncAccepted?.Invoke(result);
        }
        catch(Exception ex){_status.Text=ex.Message;_log("Delta sync failed or is unconfirmed: "+ex.Message,AppLogLevel.Warning);}
        finally{alternateSecret?.Dispose();_running=false;_start.Enabled=true;_different.Enabled=true;_cancel.Enabled=false;}
    }
}

using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using System.Text.Json;

namespace InventoryManager.App.Dialogs;

public sealed class NameChangeSignOutDialog : Form
{
    private readonly CheckBox _cloud=new(){Text="Require a fresh Microsoft 365 sign-in",Checked=true,AutoSize=true};
    private readonly CheckBox _windows=new(){Text="Log off this person's Windows sessions on selected devices",Checked=true,AutoSize=true};
    private readonly CheckedListBox _devices=new(){Dock=DockStyle.Top,Height=135,CheckOnClick=true};
    private readonly TextBox _results=new(){Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical};
    private readonly Button _run=new(){Text="Review and sign out…",AutoSize=true};
    private bool _busy;
    public NameChangeSignOutDialog(IAdService ad,ISecurityAudit audit,string actor,UserNameSnapshot target,string ticket,Func<string> token,IReadOnlyList<string> devices)
    {
        if(!UserNameChangePolicy.CanChange(actor))throw new UnauthorizedAccessException("This feature is currently available only to suexampleowner.");
        Text="Sign out after name change — "+target.Username;ClientSize=new Size(710,460);StartPosition=FormStartPosition.CenterParent;
        var top=new FlowLayoutPanel{Dock=DockStyle.Top,Height=105,Padding=new Padding(10),FlowDirection=FlowDirection.TopDown,WrapContents=false};
        top.Controls.AddRange([new Label{Text="New Microsoft 365 name: "+target.Names.DisplayName,AutoSize=true},_cloud,_windows,new Label{Text="Windows logoff closes applications and can lose unsaved work.",AutoSize=true,ForeColor=Color.DarkRed}]);
        foreach(var device in devices.Distinct(StringComparer.OrdinalIgnoreCase))_devices.Items.Add(device,true);
        if(_devices.Items.Count==0){_windows.Checked=false;_windows.Enabled=false;}
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=44,Padding=new Padding(8)};var close=new Button{Text="Close",AutoSize=true};close.Click+=(_,_)=>Close();buttons.Controls.AddRange([_run,close]);
        Controls.Add(_results);Controls.Add(_devices);Controls.Add(top);Controls.Add(buttons);
        _results.Text="Microsoft 365 sign-out requests reauthentication; it does not guarantee immediate app disconnection or clear Teams' cached name.\r\n\r\nWindows sign-out requires WinRM access and permission to log off sessions on each selected PC. Only sessions matching this person's AD SID are targeted. Devices listed here come from their current inventory assignment.";
        _run.Click+=async(_,_)=>{
            if(_busy)return;var selected=_windows.Checked?_devices.CheckedItems.Cast<string>().ToArray():[];
            if(!_cloud.Checked&&selected.Length==0){MessageBox.Show(this,"Select a sign-out action and, for Windows, at least one device.");return;}
            var warning=$"Person: {target.Names.DisplayName} ({target.Username})\r\nMicrosoft 365: {(_cloud.Checked?"Require sign-in again":"Not selected")}\r\nWindows devices: {string.Join(", ",selected)}\r\n\r\nWindows logoff closes their applications. UNSAVED WORK CAN BE LOST.\r\n\r\nProceed with the selected sign-outs?";
            if(MessageBox.Show(this,warning,"Confirm user sign-out",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            _busy=true;_run.Enabled=false;
            try{
                var accessToken=token();
                if(!await UserNameCloudVerifier.VerifyAsync(target,target.Names,accessToken)){_results.AppendText("\r\nThe Microsoft 365 name is not yet verified. No sign-outs were requested.");return;}
                var service=new NameChangeSessionService(ad,audit,actor);
                var outcomes=new List<string>();var failed=false;
                if(_cloud.Checked){try{await service.RevokeMicrosoft365Async(target,accessToken,ticket);outcomes.Add("Microsoft 365 session revocation was accepted; reauthentication may be delayed.");_results.AppendText("\r\nMicrosoft 365: revocation accepted. Reauthentication may take time.");_cloud.Checked=false;_cloud.Enabled=false;}catch(Exception ex){failed=true;outcomes.Add("Microsoft 365 session revocation could not be confirmed.");_results.AppendText("\r\nMicrosoft 365: "+ex.Message);}}
                foreach(var device in selected){
                    try{var result=await service.SignOutWindowsAsync(target,device,ticket);outcomes.Add($"Windows {device}: {result.State}; matching sessions: {result.Sessions}.");_results.AppendText($"\r\n{device}: {result.State}; matching Windows sessions: {result.Sessions}.");_devices.SetItemChecked(_devices.Items.IndexOf(device),false);if(result.State=="Requested")failed=true;}
                    catch(Exception ex){failed=true;outcomes.Add($"Windows sign-out on {device} could not be confirmed.");_results.AppendText("\r\n"+device+": "+ex.Message);}
                }
                audit.Record(SecurityEventType.TicketActionReported,failed?SecuritySeverity.Warning:SecuritySeverity.Info,actor,target.Username,
                    JsonSerializer.Serialize(new TicketActionPayload(failed?"Name-change session sign-out failed":"Name-change session sign-out",string.Join("\r\n",outcomes),TicketRequirement.IsCreate(ticket)?"":ticket)));
                if(TicketRequirement.IsCreate(ticket))_results.AppendText("\r\nLink the created helpdesk ticket in File > Ticket email updates to send these follow-up results. No additional ticket was requested.");
            }catch(Exception ex){_results.AppendText("\r\nSign-out could not proceed: "+ex.Message);}
            finally{_busy=false;_run.Enabled=true;}
        };
        FormClosing+=(_,e)=>{if(_busy){e.Cancel=true;_results.AppendText("\r\nWait for sign-out requests to finish before closing.");}};
    }
}

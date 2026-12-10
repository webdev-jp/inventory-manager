using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Security;

namespace InventoryManager.App;
public sealed partial class MainForm
{
    private void SendDeviceForRepair(InventoryItem selected)
    {
        try
        {
            _store.Load();var expected=_store.Items.Single(i=>i.Id==selected.Id).Clone();
            if(expected.Status=="Limbo"){OpenRepairOrder(expected);return;}
            if(InventorySchema.IsNoDevice(expected.DeviceName))throw new InvalidOperationException("Select a device to send for repair.");
            if(LoanerAssignment.Get(expected) is not null)throw new InvalidOperationException("This device already belongs to a loaner arrangement. Open its existing repair order.");
            using var dialog=new Form{Text="Send to repair — "+expected.DeviceName,ClientSize=new Size(620,410),MinimumSize=new Size(636,449),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false,MaximizeBox=false};
            var body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,Padding=new Padding(12)};
            foreach(var height in new[]{45,65,23,85,23,85,40})body.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            body.Controls.Add(new Label{UseMnemonic=false,Dock=DockStyle.Fill,Text="Move this device into Loaners & Repairs. Its assigned person and AD enabled/disabled state will be preserved."},0,0);
            var ticketRow=new FlowLayoutPanel{Dock=DockStyle.Fill};var ticket=new TextBox{Width=210};ticketRow.Controls.Add(new Label{Text="Ticket #",AutoSize=true});ticketRow.Controls.Add(ticket);Dialogs.RequiredTicketField.Attach(ticket);if (!Dialogs.RequiredTicketField.CanOfferSkip) Dialogs.RequiredTicketField.Set(ticket,TicketRequirement.NewRequest());body.Controls.Add(ticketRow,0,1);
            var problem=new TextBox{Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Vertical,MaxLength=12000};var plan=new TextBox{Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Vertical,MaxLength=12000};
            body.Controls.Add(new Label{Text="What is wrong with the device?",AutoSize=true},0,2);body.Controls.Add(problem,0,3);
            body.Controls.Add(new Label{Text="Repairs planned or in progress",AutoSize=true},0,4);body.Controls.Add(plan,0,5);
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel};var save=new Button{Text="Send to repair",AutoSize=true};buttons.Controls.AddRange([cancel,save]);body.Controls.Add(buttons,0,6);dialog.Controls.Add(body);dialog.CancelButton=cancel;
            string reference="";
            save.Click+=(_,_)=>{try{DeviceRepairs.Validate(problem.Text,plan.Text);reference=Dialogs.RequiredTicketField.Read(ticket);dialog.DialogResult=DialogResult.OK;dialog.Close();}catch(Exception ex){MessageBox.Show(dialog,ex.Message,"Repair order");}};
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            using var required=TicketRequirement.Begin(reference);
            _store.StartDeviceRepair(expected,reference,problem.Text.Trim(),plan.Text.Trim(),_suUsername);
            _audit.Record(SecurityEventType.InventoryFieldChanged,SecuritySeverity.Info,_suUsername,expected.DeviceName,"Standalone repair order opened; prior section "+expected.Status+"; ticket "+reference+". AD state unchanged.");
            RefreshAllTabs();_ = ProcessTicketUpdatesAsync();
            OpenRepairOrder(_store.Items.Single(i=>i.Id==expected.Id));
        }
        catch(Exception ex){Log("Could not send device for repair: "+ex.Message,AppLogLevel.Warning);MessageBox.Show(this,ex.Message,"Send to repair");}
    }
    private async Task CompleteStandaloneDeviceRepairAsync(InventoryItem selected)
    {
        try
        {
            _store.Load();var expected=_store.Items.Single(i=>i.Id==selected.Id).Clone();var order=DeviceRepairs.Current(expected);
            if(order is not {Standalone:true,ClosedAt:null})throw new InvalidOperationException("Select an open standalone repair. Linked loaner repairs use Return Loaner / Restore Original.");
            using var dialog=new Form{Text="Mark repaired — "+expected.DeviceName,ClientSize=new Size(530,300),MinimumSize=new Size(546,339),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false,MaximizeBox=false};
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=3};
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,65));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));
            layout.Controls.Add(new Label{Dock=DockStyle.Fill,Text="Describe the repairs performed. Completing this repair moves the device to Disabled Devices."},0,0);
            var comment=new TextBox{Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Vertical,MaxLength=12000};layout.Controls.Add(comment,0,1);
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};var complete=new Button{Text="Mark repaired",AutoSize=true};buttons.Controls.AddRange([cancel,complete]);layout.Controls.Add(buttons,0,2);dialog.Controls.Add(layout);dialog.CancelButton=cancel;
            complete.Click+=(_,_)=>{if(string.IsNullOrWhiteSpace(comment.Text)){MessageBox.Show(dialog,"Describe the repairs performed.","Repair comment required");comment.Focus();return;}dialog.DialogResult=DialogResult.OK;dialog.Close();};
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            var choice = Dialogs.RequiredTicketField.ChooseLinkedAction(this, order.Ticket, "Mark repaired");
            if (choice is null) return;
            var skip = TicketRequirement.IsBypass(choice);
            var fields = !skip && OwnerToolsVisible && AssetTicketEditsStore.StaffTicketUrl(order.Ticket) is not null
                ? await PromptForHappyFoxClosureFieldsAsync(this, order.Ticket) : "";
            if (fields is null || IsDisposed) return;
            using var scope = skip && Dialogs.RequiredTicketField.CanOfferSkip ? TicketRequirement.Begin(choice) : null;
            _store.FinishDeviceRepair(expected,order.Id,_suUsername,comment.Text.Trim(),sendTicketUpdate: scope is null, closureFieldsJson: fields);
            _audit.Record(SecurityEventType.InventoryFieldChanged,SecuritySeverity.Info,_suUsername,expected.DeviceName,"Standalone repair completed; order "+order.Id+"; ticket "+choice+".");
            RefreshAllTabs();_ = ProcessTicketUpdatesAsync();
            if(!skip&&TicketRequirement.IsCreate(order.Ticket)&&MessageBox.Show(this,"Repair completed. Link its generated ticket number now to queue the completion update in HappyFox? No second ticket will be created. You can also link it later through Repair order / history.","Repair completed",MessageBoxButtons.YesNo,MessageBoxIcon.Question)==DialogResult.Yes)
                _ = LinkStandaloneRepairTicketAsync(_store.Items.Single(i=>i.Id==expected.Id));
        }
        catch(Exception ex){Log("Could not complete repair: "+ex.Message,AppLogLevel.Warning);MessageBox.Show(this,ex.Message,"Complete repair");}
    }
    private Task<InventoryItem> LinkStandaloneRepairTicketAsync(InventoryItem expected)
    {
        var order=DeviceRepairs.Current(expected)??throw new InvalidOperationException("No repair order exists.");
        using var prompt=new Dialogs.SimpleTextPromptDialog("Link repair ticket","Enter the existing HappyFox ticket number created for this repair:");
        if(prompt.ShowDialog(this)==DialogResult.OK)
        {
            var reference=LoanerTicketMessage.Ticket(prompt.Value);
            _store.LinkDeviceRepairTicket(expected,order.Id,reference,_suUsername);
            _audit.Record(SecurityEventType.InventoryFieldChanged,SecuritySeverity.Info,_suUsername,expected.DeviceName,"Repair order "+order.Id+" linked to ticket "+reference+".");
            RefreshAllTabs();_ = ProcessTicketUpdatesAsync();
        }
        _store.Load();return Task.FromResult(_store.Items.Single(i=>i.Id==expected.Id).Clone());
    }
}
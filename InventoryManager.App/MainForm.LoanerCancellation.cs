using InventoryManager.Core;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private async void CancelLoanerForPerson()
    {
        if(!OwnerToolsVisible)return;
        if(_loanerChangeRunning || SelectedPeoplePerson() is not {} person)return;
        try
        {
            _store.Load();
            var linked=_store.Items.Where(i=>LoanerAssignment.Get(i)?.Username.Equals(person.Username,StringComparison.OrdinalIgnoreCase)==true).ToArray();
            var sessions=linked.Select(i=>LoanerAssignment.Get(i)!).DistinctBy(l=>l.SessionId).ToArray();
            if(sessions.Length!=1)throw new InvalidOperationException("Select a person with exactly one active loaner arrangement. Refresh All Staff before retrying.");
            var link=sessions[0];
            var expected=linked.Select(i=>i.Clone()).ToArray();
            var original=expected.FirstOrDefault(i=>i.Id==link.OriginalId);
            var loaner=expected.FirstOrDefault(i=>i.Id==link.LoanerId);
            using var dialog=new Form{Text="Cancel loaner arrangement",ClientSize=new(640,415),StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false};
            var description=new Label{Location=new(15,15),Size=new(610,190),Text=
                $"Person: {person.FirstName} {person.LastName} ({person.Username})\r\nOriginal: {original?.DeviceName??"Missing inventory record"}\r\nTemporary loaner: {loaner?.DeviceName??"Missing inventory record"}\r\nTicket: {TicketRequirement.Display(link.Ticket)}\r\n\r\nThis removes the loaner link and clears the temporary loaner's user assignment. The original returns to Device Inventory with its user retained. If the original is missing, the person stays in All Staff without a device.\r\n\r\nBoth device records are retained. AD enabled states stay unchanged. Equipment return and repair completion are not confirmed by this action."};
            var label=new Label{Text="Reason for cancellation (required):",Location=new(15,210),AutoSize=true};
            var reason=new TextBox{Location=new(15,235),Size=new(610,105),Multiline=true,ScrollBars=ScrollBars.Vertical,MaxLength=4000};
            var cancel=new Button{Text="Cancel arrangement",Location=new(355,365),Size=new(145,30)};
            var back=new Button{Text="Go back",Location=new(510,365),Size=new(115,30),DialogResult=DialogResult.Cancel};
            cancel.Click+=(_,_)=>{if(string.IsNullOrWhiteSpace(reason.Text)){MessageBox.Show(dialog,"Enter a cancellation reason.");return;}dialog.DialogResult=DialogResult.OK;};
            dialog.Controls.AddRange([description,label,reason,cancel,back]);dialog.CancelButton=back;
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            var reference = Dialogs.RequiredTicketField.ChooseLinkedAction(this, link.Ticket, "Loaner cancellation ticket");
            if (reference is null) return;
            using var ticket = TicketRequirement.Begin(reference);
            _loanerChangeRunning=true;
            var cancellationReason=reason.Text.Trim();
            await Task.Run(()=>LoanerEmailQueue().CancelSession(link.SessionId,()=>
                new InventoryManager.Core.Persistence.InventoryStore(_store.DataFilePath).CancelLoaner(expected,link.SessionId,person.Username,_suUsername,link.Ticket,cancellationReason)));
            _store.Load();
            if(_store.Items.Any(i=>LoanerAssignment.Get(i)?.SessionId==link.SessionId))throw new IOException("The cancellation could not be verified. Refresh All Staff before retrying.");
            LoanerRefresh();
            var summary=$"Loaner arrangement cancelled for {person.FirstName} {person.LastName} ({person.Username}).\r\nOriginal device: {original?.DeviceName??"missing record"}. Temporary loaner: {loaner?.DeviceName??"missing record"}.\r\nReason: {cancellationReason}\r\nTemporary assignment cleared; inventory device records retained. AD enabled states unchanged. Equipment return and repair completion were not confirmed.";
            ReportTicketAction("Loaner arrangement cancelled",person.Username,summary,reference);
            Log($"Cancelled loaner arrangement for {person.Username}; session {link.SessionId}; ticket {link.Ticket}. Reason: {cancellationReason}");
            MessageBox.Show(this,"The loaner arrangement was cancelled. Refresh All Staff to review the assignments.","Loaner cancellation completed");
        }
        catch(Exception ex)
        {
            Log("Loaner cancellation needs review: "+ex.Message,AppLogLevel.Warning);
            try{_store.Load();LoanerRefresh();}catch{}
            MessageBox.Show(this,ex.Message+"\r\nReview the current assignments before retrying; cancellation may already have been saved.","Loaner cancellation",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally{_loanerChangeRunning=false;}
    }
}

using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Logging;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _ticketLinkRunning;
    private void LinkPersonRecordTicket()
    {
        if(!OwnerToolsVisible)return;
        if(SelectedPeoplePerson() is not { } person)return;
        try{var record=ResolvePeopleRecord(person);if(record is not null)_=LinkRecordTicketAsync(record);}
        catch(Exception ex){Log("Could not select record for ticket link: "+ex.Message,AppLogLevel.Warning);MessageBox.Show(this,ex.Message,"Link to ticket");}
    }

    private async Task LinkRecordTicketAsync(InventoryItem selected)
    {
        if(!OwnerToolsVisible||_ticketLinkRunning)return;
        var snapshot=selected.Clone();var actor=_suUsername;
        try
        {
            var active=LoanerAssignment.Get(snapshot);
            using var dialog=new Form{Text=$"Link to ticket — {snapshot.DeviceName}",ClientSize=new Size(700,330),StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false};
            var explanation=new Label{Text=active is null?"Attach a ticket reference to this record. Linking does not create a ticket or send an email.":"Link both loaner records and use this ticket for future return emails. Linking alone does not send an email. Already-submitted replies retain their history.",Location=new Point(15,15),Size=new Size(670,45)};
            var current=new TextBox{Text="Linked tickets: "+(InventoryTicketLinks.Display(snapshot) is {Length:>0} text?text:"None"),ReadOnly=true,Multiline=true,Location=new Point(15,65),Size=new Size(670,55),ScrollBars=ScrollBars.Vertical};
            var label=new Label{Text=active is null?"Ticket number:":"Primary loaner ticket:",Location=new Point(15,140),AutoSize=true};
            var ticket=new TextBox{Text=active?.Ticket??"",Location=new Point(180,137),Size=new Size(330,25),PlaceholderText="Exact number from the ticket email subject"};
            var find=new Button{Text="Find in Outlook",Location=new Point(525,134),Size=new Size(160,30)};
            var status=new Label{Location=new Point(15,183),Size=new Size(670,85),ForeColor=Color.DarkRed};
            var save=new Button{Text="Link ticket",Location=new Point(465,285),Size=new Size(105,30)};
            var close=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,Location=new Point(580,285),Size=new Size(105,30)};
            var searching=false;
            find.Click+=async(_,_)=>
            {
                try
                {
                    var reference=InventoryManager.App.Dialogs.RequiredTicketField.Read(ticket);
                    if(InventoryManager.Core.Tickets.TicketRequirement.IsCreate(reference)){status.Text="A new helpdesk ticket will be requested when this link is saved.";return;}
                    searching=true;find.Enabled=save.Enabled=close.Enabled=ticket.Enabled=false;status.Text="Searching your configured Outlook ticket folder...";
                    var folder=await Task.Run(()=>LoadLoanerEmailFolder(actor));
                    var matches=await OutlookLoanerTicketReply.FindAsync(reference,folder);
                    status.ForeColor=matches.Count>0?Color.DarkGreen:Color.DarkOrange;
                    status.Text=matches.Count==0?"No matching email was found. You can still save the ticket reference; nothing will be created or emailed.":$"Found {matches.Count} matching email(s). Latest: {matches.OrderByDescending(m=>m.Received).First().Subject}";
                }
                catch(Exception ex){status.ForeColor=Color.DarkRed;status.Text=ex.Message;}
                finally{searching=false;find.Enabled=save.Enabled=close.Enabled=ticket.Enabled=true;}
            };
            save.Click+=(_,_)=>{try{ticket.Text=InventoryManager.App.Dialogs.RequiredTicketField.Read(ticket);dialog.DialogResult=DialogResult.OK;}catch(Exception ex){status.Text=ex.Message;}};
            dialog.FormClosing+=(_,e)=>{if(searching)e.Cancel=true;};
            dialog.Controls.AddRange([explanation,current,label,ticket,find,status,save,close]);dialog.AcceptButton=save;dialog.CancelButton=close;
            InventoryManager.App.Dialogs.RequiredTicketField.Attach(ticket);
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            var reference=ticket.Text;_ticketLinkRunning=true;
            using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(reference);
            _audit.Record(SecurityEventType.InventoryTicketLinkRequested,SecuritySeverity.Info,actor,snapshot.DeviceName,$"Link ticket {reference}; inventory record {snapshot.Id}; loaner session {active?.SessionId??"none"}; previous primary {active?.Ticket??"none"}.");
            await Task.Run(()=>
            {
                var store=new InventoryStore(_store.DataFilePath);
                void Save()=>store.LinkRecordTicket(snapshot.Id,snapshot.DeviceName,snapshot.Username,active?.SessionId,reference,actor);
                if(active is null)Save();else LoanerEmailQueue().LinkActiveLoanerTicket(active.SessionId,reference,Save);
                store.Load();var verified=store.Items.Single(i=>i.Id==snapshot.Id);
                if(!InventoryTicketLinks.Get(verified).Any(t=>LoanerTicketMessage.SameTicket(t.Ticket,reference))
                    ||active is not null&&!LoanerTicketMessage.SameTicket(LoanerAssignment.Get(verified)?.Ticket??"",reference))throw new InvalidOperationException("The ticket link could not be verified. Refresh the record before retrying.");
            });
            _store.Load();RefreshAllTabs();
            _audit.Record(SecurityEventType.InventoryTicketLinked,SecuritySeverity.Info,actor,snapshot.DeviceName,$"Linked ticket {reference}; record {snapshot.Id}; session {active?.SessionId??"none"}. Automatic ticket update will be queued.");
            Log(active is null?$"Linked '{snapshot.DeviceName}' to ticket {reference}.":$"Linked both loaner records to ticket {reference}. Future return updates use this ticket. Pending assignment emails can be reviewed/retried.");
        }
        catch(Exception ex)
        {
            _audit.Record(SecurityEventType.InventoryTicketLinkFailed,SecuritySeverity.Warning,actor,snapshot.DeviceName,ex.Message);
            Log("Ticket link was not fully confirmed: "+ex.Message,AppLogLevel.Warning);
            if(!IsDisposed)MessageBox.Show(this,ex.Message+"\r\nRefresh the record to review any saved changes.","Link to ticket",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally{_ticketLinkRunning=false;}
    }
}

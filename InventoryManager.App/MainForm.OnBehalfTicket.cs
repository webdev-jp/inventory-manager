using InventoryManager.Core.Logging;
using InventoryManager.Core.Security;

namespace InventoryManager.App;
public sealed partial class MainForm
{
    private void ShowCreateOnBehalfTicket()
    {
        if(!OwnerToolsVisible)return;
        using var dialog=new Dialogs.OnBehalfTicketDialog(_adService, _suUsername, () => HappyFoxCredentials().Load());
        if(dialog.ShowDialog(this)!=DialogResult.OK||dialog.Request is not {} job||!OwnerToolsVisible)return;
        try{
            TicketUpdates().Add(job);
            _audit.Record(SecurityEventType.TicketUpdateRequested,SecuritySeverity.Info,_suUsername,job.Target,$"Owner queued ticket on behalf; update {job.Id}; requester {job.RequesterEmail}; requested HappyFox category {job.HappyFoxOptions?.CategoryId}, assignee {job.HappyFoxOptions?.AssigneeId}, status {job.HappyFoxOptions?.StatusId}.");
            Log($"HappyFox ticket queued for {job.RequesterName}.");
            _ = ProcessTicketUpdatesAsync();
            _ = NotifyIfNewTicketStillQueuedAsync(job.Id);
        }catch(Exception ex){Log("Ticket request could not be queued: "+ex.Message,AppLogLevel.Warning);MessageBox.Show(this,ex.Message+"\r\nCheck Ticket email updates before trying again.","Create ticket");}
    }

    private async Task NotifyIfNewTicketStillQueuedAsync(string id)
    {
        try{
            await Task.Delay(TimeSpan.FromSeconds(15));
            if(IsDisposed||Disposing||!OwnerToolsVisible)return;
            var job=await Task.Run(()=>TicketUpdates().Load().SingleOrDefault(j=>j.Id==id));
            if(IsDisposed||Disposing||!OwnerToolsVisible||job is null||job.State is "Submitted" or "Cancelled")return;
            MessageBox.Show(this,"HappyFox has not confirmed the ticket yet. Check File > Ticket email updates for its status before creating another request.","Ticket still queued",MessageBoxButtons.OK,MessageBoxIcon.Information);
        }catch(Exception ex){if(!IsDisposed)Log("Could not check new ticket queue status: "+ex.Message,AppLogLevel.Warning);}
    }
}

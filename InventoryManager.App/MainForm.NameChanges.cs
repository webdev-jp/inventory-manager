using InventoryManager.App.Dialogs;
using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using System.Text.Json;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private void ChangePersonName(string username)
    {
        if(!UserNameChangePolicy.CanChange(_suUsername)||string.IsNullOrWhiteSpace(username))return;
        var ad=new AdService(_adDomainFqdn,_suAdCredentials);
        using var dialog=new ChangeUserNameDialog(ad,_audit,_suUsername,username,()=>_graphSession.Get()?.AccessToken??"",
            (before,after,ticket)=>{
                var summary=UserNameChangeTicketMessage.Create(before.Names,after.Names);
                var payload=new TicketActionPayload("User name changed",summary,ticket,UserNameChangeTicketMessage.Fingerprint(after));
                var recorded=_audit.Record(SecurityEventType.TicketActionReported,SecuritySeverity.Info,_suUsername,username,JsonSerializer.Serialize(payload));
                var draft=TicketRequirement.IsBypass(ticket)?null:TicketUpdateEvidence.From(recorded,[])??throw new InvalidOperationException("The ticket draft could not be prepared.");
                if(draft is not null)HappyFoxAccountReplies.Queue(_store.DataFilePath).Add(HappyFoxAccountReplies.Prepare(draft));
                Log("Name changed for "+username+(draft is null?". Owner selected Skip ticket; no ticket update queued.":". Ticket update saved, awaiting manual push."));
                try{
                    var names=ad.GetUserNameSnapshot(username).Names;
                    RefreshFromDiskIfChanged();
                    var matches=_store.Items.Where(i=>!i.IsSharedGeneric&&i.Username.Equals(username,StringComparison.OrdinalIgnoreCase)).ToArray();
                    if(matches.Length>0){using var sync=Core.Tickets.TicketRequirement.BeginAdReconciliation();foreach(var item in matches){item.FirstName=names.FirstName;item.LastName=names.LastName;}SaveAndRefresh();}
                }catch(Exception ex){Log("Name changed in AD. Inventory name refresh needs AD Sync: "+ex.Message,Core.Logging.AppLogLevel.Warning);}
                return draft?.Id??"";
            },id=>{
                var queue=HappyFoxAccountReplies.Queue(_store.DataFilePath);var row=queue.Load().Single(r=>r.Id==id&&r.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase));
                if(row.State=="Submitted")return Task.FromResult("Ticket update was already posted in HappyFox. No duplicate was sent.");
                if(row.State is "Sending" or "Unknown")throw new InvalidOperationException("Check HappyFox before retrying an unconfirmed submission.");
                _audit.Record(SecurityEventType.TicketUpdateRequested,SecuritySeverity.Info,_suUsername,username,$"Operator approved name-change ticket update {id} for submission.");
                if (row.Ticket.Length == 0)
                    return Task.FromResult("Name change successful. Enter the existing ticket number in File > HappyFox action updates.");
                if(row.State!="Pending"||!row.OperatorApproved)queue.Configure(id,_suUsername,row.Ticket,false);
                return Task.FromResult("Name change successful. The reply is queued for HappyFox. Check File > HappyFox action updates for confirmation.");
            },()=>ViewAccessForUser(username),_store.Items.Where(i=>i.Status=="Current"&&!i.IsSharedGeneric&&!InventorySchema.IsNoDevice(i.DeviceName)&&i.Username.Equals(username,StringComparison.OrdinalIgnoreCase)).Select(i=>i.DeviceName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),snapshot=>{
                var fingerprint=UserNameChangeTicketMessage.Fingerprint(snapshot);
                var row=HappyFoxAccountReplies.Queue(_store.DataFilePath).Load().Where(r=>r.Action=="User name changed"&&r.State=="WaitingForTicket"&&r.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase)&&r.Target.Equals(username,StringComparison.OrdinalIgnoreCase)&&r.ApprovalFingerprint==fingerprint).OrderByDescending(r=>r.At).FirstOrDefault();
                return row is null?null:new NameChangeTicketDraft(row.Id,row.CreateNew?TicketRequirement.NewRequest():row.Ticket,row.Summary);
            });
        dialog.ShowDialog(this);
        if(dialog.Changed)LoadAdPeople();
    }
}

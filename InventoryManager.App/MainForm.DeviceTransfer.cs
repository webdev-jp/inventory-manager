using InventoryManager.App.Dialogs;
using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Models;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _deviceTransferRunning;
    private async void AssignLaptopForPerson()
    {
        if(_deviceTransferRunning || SelectedPeoplePerson() is not {} person || string.IsNullOrWhiteSpace(person.Username))return;
        if(person.Devices.Count>0)return;
        if(RefuseIfProtectedAccount(person.Username,"Assign Laptop"))return;
        try
        {
            _store.Load();
            if(_store.Items.Any(i=>!InventorySchema.IsNoDevice(i.DeviceName) && i.Username.Equals(person.Username,StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this,"This person already has a device assigned. Use Transfer User to change their device.","Assign Laptop");return;
            }
            var candidates=_store.Items.Where(DeviceTransfer.IsAvailableForAssignment).ToList();
            if(candidates.Count==0){MessageBox.Show(this,"No unassigned devices are available in Device Inventory, IT Stock or Disabled Devices.","Assign Laptop");return;}
            using var picker=new Transfer.TransferTargetDialog(candidates,-1,$"Assign Laptop — {person.FirstName} {person.LastName} ({person.Username})",candidateFilter:DeviceTransfer.IsAvailableForAssignment);
            if(picker.ShowDialog(this)!=DialogResult.OK || picker.Selected is not {} device)return;
            await TransferDeviceToPersonAsync(device,person.Username);
        }
        catch(Exception ex){Log("Assign Laptop: "+ex.Message,AppLogLevel.Error);MessageBox.Show(this,ex.Message,"Assign Laptop",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
    private void TransferDevice(string statusKey)
    {
        if(GetSelectedItem(statusKey) is {} selected) TransferDeviceRecord(selected);
    }
    private async void TransferDeviceRecord(InventoryItem selected)=>await TransferDeviceToPersonAsync(selected);

    private async Task TransferDeviceToPersonAsync(InventoryItem selected,string? recipientUsername=null)
    {
        if(_deviceTransferRunning)return;
        var action=recipientUsername is null?"Transfer device":"Assign Laptop";
        string? claim=null; InventoryItem? expected=null;
        try
        {
            expected=selected.Clone();
            if(!string.IsNullOrWhiteSpace(expected.Username)&&RefuseIfProtectedAccount(expected.Username,"Transfer device"))return;
            _deviceTransferRunning=true;
            string? selectedTicket=null;
            if(recipientUsername is null)
            {
                using var picker=new DeviceRecipientDialog(expected.DeviceName,_adService.SearchUsersByName);
                if(picker.ShowDialog(this)!=DialogResult.OK||picker.Result is not {} choice)return;
                recipientUsername=choice.SamAccountName;
                selectedTicket=picker.Ticket;
            }
            else if(!DeviceTransfer.IsAvailableForAssignment(expected))throw new InvalidOperationException("This device is no longer available. Refresh and choose another laptop.");
            if(RefuseIfProtectedAccount(recipientUsername,action))return;
            var ticket=TicketRequirement.Require(selectedTicket);
            using var requiredTicket=TicketRequirement.Begin(ticket);
            var person=await Task.Run(()=>_adService.GetUser(recipientUsername))??throw new InvalidOperationException("Person was not found in AD.");
            var sid=await Task.Run(()=>_adService.GetUserSid(person.SamAccountName));
            if(!person.Enabled||string.IsNullOrWhiteSpace(sid))throw new InvalidOperationException("Choose an enabled AD account.");
            var old=string.IsNullOrWhiteSpace(expected.FullName)?"Unassigned":expected.FullName;
            var explanation=action=="Assign Laptop"?"Assign "+expected.DeviceName+" to "+person.Surname+", "+person.GivenName+" ("+person.SamAccountName+")?":"Transfer "+expected.DeviceName+" from "+old+" to "+person.Surname+", "+person.GivenName+" ("+person.SamAccountName+")?\r\nThe previous person stays in All Staff.";
            if(MessageBox.Show(this,explanation+"\r\n\r\nThe recipient's other devices stay assigned. The device will be active in Device Inventory and its AD description will be updated. Disabled devices will be enabled and moved back to the Laptop OU.\r\n\r\nTicket: "+TicketRequirement.Display(ticket),action,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            var actor=_suUsername;var ad=_adService;
            var detail=$"Record {expected.Id}; previous {expected.Username}; new {person.SamAccountName}; ticket {ticket}."+(action=="Assign Laptop"?" Assignment only.":"");
            _audit.Record(SecurityEventType.DeviceTransferRequested,SecuritySeverity.Warning,actor,expected.DeviceName,detail);
            claim=_store.ReserveDeviceTransfer(expected,actor,person.SamAccountName);
            await Task.Run(()=>{
                var fresh=ad.GetUser(person.SamAccountName);
                if(fresh is null||!fresh.Enabled||ad.GetUserSid(person.SamAccountName)!=sid)throw new InvalidOperationException("The selected AD identity changed. Start again.");
                LoanerActivation.EnableAndVerify(ad,expected,DisabledComputersOuDn,LaptopOuDn);
                if(expected["Domain"]!="Off-Domain")
                {
                    ad.SetComputerDescription(expected.DeviceName,DeviceTransfer.Description(person));
                    var computer=ad.GetComputer(expected.DeviceName);
                    if(computer is null||!computer.Enabled||computer.Description!=DeviceTransfer.Description(person))throw new InvalidOperationException("AD device description or enabled state could not be verified.");
                }
            });
            _store.CommitDeviceTransfer(expected,person,actor,ticket,claim);
            _audit.Record(SecurityEventType.DeviceTransferred,SecuritySeverity.Info,actor,expected.DeviceName,detail+" Recipient's existing devices retained. AD device state verified (off-domain devices use inventory only).");
            LoanerRefresh();Log($"{action} completed: {expected.DeviceName} assigned to {person.Surname}, {person.GivenName}. Ticket {TicketRequirement.Display(ticket)}.");
            MessageBox.Show(this,$"{expected.DeviceName} is now assigned to {person.GivenName} {person.Surname} in Device Inventory.",action+" completed",MessageBoxButtons.OK,MessageBoxIcon.Information);
        }
        catch(Exception ex)
        {
            _audit.Record(SecurityEventType.DeviceTransferFailed,SecuritySeverity.Warning,_suUsername,expected?.DeviceName??"",ex.Message+" AD updates may have applied before inventory confirmation.");
            Log(action+" failed: "+ex.Message,AppLogLevel.Error);
            if(!IsDisposed)MessageBox.Show(this,ex.Message+"\r\n\r\nIf AD updates had started, some may have applied. Inventory assignment was not confirmed; review before retrying.",action,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally
        {
            if(claim is not null)try{_store.ReleaseLoanerReservation(claim);}catch(Exception ex){Log("Device transfer reservation needs review: "+ex.Message,AppLogLevel.Warning);}
            _deviceTransferRunning=false;
            try{_store.Load();LoanerRefresh();}catch(Exception ex){Log("Transfer refresh failed: "+ex.Message,AppLogLevel.Warning);}
        }
    }
}

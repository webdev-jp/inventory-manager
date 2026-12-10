using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public static class DeviceTransfer
{
    public static bool IsAvailableForAssignment(InventoryItem item)=>
        !InventorySchema.IsNoDevice(item.DeviceName) && !string.IsNullOrWhiteSpace(item.DeviceName) &&
        item.Status is "Current" or "ITStock" or "DisabledDevices" &&
        !item.IsSharedGeneric && LoanerAssignment.Get(item) is null &&
        string.IsNullOrWhiteSpace(item.Username) && string.IsNullOrWhiteSpace(item.FirstName) &&
        string.IsNullOrWhiteSpace(item.LastName) && string.IsNullOrWhiteSpace(item.EditLockedBy);

    public static void Validate(List<InventoryItem> items, InventoryItem expected, string actor, string newUsername)
    {
        if(string.IsNullOrWhiteSpace(actor)||string.IsNullOrWhiteSpace(newUsername))throw new InvalidOperationException("Sign in and select a person.");
        var row=items.Single(i=>i.Id==expected.Id);
        if(row.DeviceName!=expected.DeviceName||row.Username!=expected.Username||row.FirstName!=expected.FirstName||row.LastName!=expected.LastName||row.Status!=expected.Status||row["SerialNumber"]!=expected["SerialNumber"])
            throw new InvalidOperationException("The device or assignment changed. Refresh and start the transfer again.");
        if(InventorySchema.IsNoDevice(row.DeviceName)||row.IsSharedGeneric||row.Status is not ("Current" or "ITStock" or "DisabledDevices")||LoanerAssignment.Get(row) is not null)
            throw new InvalidOperationException("Select an individual device in Device Inventory, IT Stock or Disabled Devices with no active loaner assignment.");
        if(row.Username.Equals(newUsername,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("This device is already assigned to that person.");
        foreach(var item in items.Where(i=>i.Id==row.Id||InventorySchema.IsNoDevice(i.DeviceName)&&i.Username.Equals(row.Username,StringComparison.OrdinalIgnoreCase)))
            if(!string.IsNullOrWhiteSpace(item.EditLockedBy))throw new InvalidOperationException("An affected record is open for editing. Close it before transferring the device.");
        if(items.Any(i=>LoanerAssignment.Get(i)?.Username.Equals(newUsername,StringComparison.OrdinalIgnoreCase)==true))
            throw new InvalidOperationException("The recipient has an active loaner. Return it before transferring another device.");
    }

    public static IReadOnlyList<int> Apply(List<InventoryItem> items, InventoryItem expected, AdUserInfo person, string actor, string ticket)
    {
        Validate(items,expected,actor,person.SamAccountName);
        if(!person.Enabled)throw new InvalidOperationException("The selected person's AD account is disabled.");
        ticket=Tickets.TicketReference.Normalize(ticket);
        if(string.IsNullOrWhiteSpace(ticket))throw new InvalidOperationException("Enter a ticket number.");
        var device=items.Single(i=>i.Id==expected.Id);
        var personal=items.FirstOrDefault(i=>i.Id!=device.Id&&i.Username.Equals(person.SamAccountName,StringComparison.OrdinalIgnoreCase));
        var phone=personal?["CellPhone"]??"";var phoneModel=personal?["DeviceModel"]??"";var staff=personal?["StaffType"]??"";
        DeviceAssignment.ClearForTransfer(items,device);
        device.Username=person.SamAccountName;device.FirstName=person.GivenName;device.LastName=person.Surname;
        device.Description=Description(person);device["CellPhone"]=phone;device["DeviceModel"]=phoneModel;device["StaffType"]=staff;
        device.Status="Current";device.ADComputerDisabled="";device.ADComputerNotFound="";device.ADFlagReason="";
        InventoryTicketLinks.Add(device,ticket,actor);
        // Return all rows because preserving the previous person may have added a All Staff-only record.
        return items.Select(i=>i.Id).ToList();
    }
    public static string Description(AdUserInfo person)=>$"{person.Surname}, {person.GivenName}***";
}

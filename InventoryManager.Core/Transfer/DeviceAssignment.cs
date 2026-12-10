using InventoryManager.Core.Models;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Transfer;

/// <summary>Inventory-only unassignment. Device status and AD computer state are never changed here.</summary>
public static class DeviceAssignment
{
    public static bool Clear(string actor, List<InventoryItem> items, InventoryItem device)
    {
        if (!InventoryActionPolicy.CanExecute(actor, RestrictedInventoryAction.ClearAssignment))
            throw new UnauthorizedAccessException("Sign in before clearing a device assignment.");
        return ClearForTransfer(items,device);
    }

    // A validated device transfer must preserve its former assignee without granting the standalone Clear assignment command.
    internal static bool ClearForTransfer(List<InventoryItem> items, InventoryItem device)
    {
        if (InventorySchema.IsNoDevice(device.DeviceName))
            throw new InvalidOperationException("Select a real device to clear its assignment.");
        if (!UserNoDevice.HasAssignmentData(device) && string.IsNullOrEmpty(device.ADFlagReason)) return false;

        if (UserNoDevice.HasAssignedUser(device) && !(device.IsSharedGeneric && string.IsNullOrWhiteSpace(device.Username)))
        {
            var description = UserNoDevice.IsDisabledNote(device.Description) ? device.Description : "";
            var preserved = UserNoDevice.MoveUserToNoDevice(items, device);
            preserved.NoDeviceRow.Status = InventorySchema.PeopleOnlyStatus;
            device.Description = description;
        }
        else
        {
            UserNoDevice.ClearAssignment(device);
            device["StaffType"] = "";
        }
        return true;
    }
}

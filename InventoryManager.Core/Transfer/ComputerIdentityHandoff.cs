using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

/// <summary>
/// Direct port of the PowerShell build's Invoke-ComputerIdentityHandoff: shared by both the old
/// computer-only Transfer and today's general Transfer User, so the actual AD-write/local-field
/// logic for moving a person's identity between two devices lives in exactly one place.
///
/// Old device: its Description cleared and its local identity fields (Username/Description/
/// FirstName/LastName/Cellphone #/Cellphone Model - these belong to the PERSON, not the laptop,
/// so they always move away regardless of anything below) wiped, unconditionally - the person is
/// leaving this device no matter what.
///
/// Every replacement retires the old computer regardless of the new computer's enabled state.
/// Required AD state is verified before either inventory assignment is changed.
///
/// New device: always takes over the identity, AD Description, and the person's own personal
/// fields - not the old device's hardware fields (Model/Serial/etc. stay whatever this device
/// actually is, since those describe the laptop itself, not whoever's using it).
/// </summary>
public static class ComputerIdentityHandoff
{
    public static void Apply(IAdService adService, InventoryItem oldItem, InventoryItem newItem, string firstName, string lastName, string username, string oldAdFlagReason, string disabledComputersOuDn)
    {
        var oldDeviceName = oldItem.DeviceName;
        var newDeviceName = newItem.DeviceName;
        var fullName = AdUserNaming.FormatName(lastName, firstName);   // "Last, First" - the org naming convention
        var cellPhone = oldItem["CellPhone"];
        var cellPhoneModel = oldItem["DeviceModel"];
        var staffType = oldItem["StaffType"];

        if (oldDeviceName.Equals(newDeviceName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a different replacement device.");
        var newComputer = adService.GetComputer(newDeviceName)
            ?? throw new InvalidOperationException($"Replacement computer '{newDeviceName}' was not found in AD. No assignment was changed.");
        if (!newComputer.Enabled) adService.SetComputerEnabled(newDeviceName, true);
        if (adService.GetComputer(newDeviceName)?.Enabled != true)
            throw new InvalidOperationException($"Replacement computer '{newDeviceName}' could not be verified enabled. No assignment was changed.");

        if (!InventorySchema.IsNoDevice(oldDeviceName))
        {
            var oldComputer = adService.GetComputer(oldDeviceName)
                ?? throw new InvalidOperationException($"Old computer '{oldDeviceName}' was not found in AD. No assignment was changed.");
            if (oldComputer.Enabled) adService.SetComputerEnabled(oldDeviceName, false);
            var disabled = adService.GetComputer(oldDeviceName);
            if (disabled is null || disabled.Enabled)
                throw new InvalidOperationException($"Old computer '{oldDeviceName}' could not be verified disabled. No assignment was changed.");
            if (!disabled.DistinguishedName.EndsWith("," + disabledComputersOuDn, StringComparison.OrdinalIgnoreCase))
                adService.MoveComputer(oldDeviceName, disabledComputersOuDn);
            var retired = adService.GetComputer(oldDeviceName);
            if (retired is null || retired.Enabled || !retired.DistinguishedName.EndsWith("," + disabledComputersOuDn, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Old computer '{oldDeviceName}' retirement was not verified. Check AD before retrying; some AD changes may already have succeeded.");
            oldItem.ADComputerDisabled = "Computer object disabled in AD";
            oldItem.Status = "DisabledDevices";
        }
        try
        {
            if (!InventorySchema.IsNoDevice(oldDeviceName)) { adService.SetComputerDescription(oldDeviceName, null); }
        }
        catch
        {
        }
        oldItem.Description = "";
        oldItem.Username = "";
        oldItem.FirstName = "";
        oldItem.LastName = "";
        oldItem["CellPhone"] = "";
        oldItem["DeviceModel"] = "";
        oldItem["StaffType"] = "";
        oldItem.ADFlagReason = "";

        var newDescription = $"{fullName}***";
        try
        {
            adService.SetComputerDescription(newDeviceName, newDescription);
        }
        catch
        {
        }
        newItem.Username = username;
        newItem.FirstName = firstName;
        newItem.LastName = lastName;
        newItem.Description = newDescription;
        newItem["CellPhone"] = cellPhone;
        newItem["DeviceModel"] = cellPhoneModel;
        newItem["StaffType"] = staffType;
        newItem.ADFlagReason = oldAdFlagReason;
        newItem.ADComputerDisabled = "";
        newItem.Status = "Current";
    }
}

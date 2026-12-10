using InventoryManager.Core.Models;

namespace InventoryManager.Core.Ad;

public static class DeviceImportPreparation
{
    public static void Prepare(IAdService ad, InventoryItem device)
    {
        if(device.Status!="DisabledDevices"||InventorySchema.IsNoDevice(device.DeviceName))return;
        if(device["Domain"]=="Off-Domain")throw new InvalidOperationException("Off-domain devices cannot be verified disabled in AD.");
        var before=ad.GetComputer(device.DeviceName)??throw new InvalidOperationException("Computer not found in AD; not imported as disabled.");
        if(before.Enabled)ad.SetComputerEnabled(device.DeviceName,false);
        var after=ad.GetComputer(device.DeviceName);
        if(after is null||after.Enabled||!string.Equals(before.DistinguishedName,after.DistinguishedName,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AD computer disabled state could not be verified; not imported as disabled.");
        device.ADComputerDisabled="Computer object disabled in AD";
    }
}


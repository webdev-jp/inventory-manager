using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public static class LoanerActivation
{
    public static void EnableAndVerify(IAdService ad, InventoryItem loaner, string disabledOu, string activeOu, string? assignmentDescription=null, bool moveBeforeEnable=false)
    {
        if(loaner["Domain"]=="Off-Domain")
        {
            if(loaner.Status=="DisabledDevices"||!string.IsNullOrEmpty(loaner.ADComputerDisabled))
                throw new InvalidOperationException("An off-domain device cannot be enabled in this AD domain. Return it to service before issuing it.");
            return;
        }
        var before=ad.GetComputer(loaner.DeviceName)??throw new InvalidOperationException("The computer was not found in AD. Check its device name and domain.");
        if(!before.Name.Equals(loaner.DeviceName,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("AD computer identity did not match the selected device.");
        var needsMove = before.DistinguishedName.EndsWith("," + disabledOu, StringComparison.OrdinalIgnoreCase);
        if (needsMove && moveBeforeEnable) ad.MoveComputer(loaner.DeviceName, activeOu);
        if (!before.Enabled) ad.SetComputerEnabled(loaner.DeviceName, true);
        if (needsMove && !moveBeforeEnable) ad.MoveComputer(loaner.DeviceName, activeOu);
        if(assignmentDescription is not null)ad.SetComputerDescription(loaner.DeviceName,assignmentDescription);
        var verified=ad.GetComputer(loaner.DeviceName);
        if(verified is null||!verified.Enabled||!verified.Name.Equals(before.Name,StringComparison.OrdinalIgnoreCase)
            ||verified.DistinguishedName.EndsWith(","+disabledOu,StringComparison.OrdinalIgnoreCase)
            ||(moveBeforeEnable && needsMove && !verified.DistinguishedName.EndsWith("," + activeOu, StringComparison.OrdinalIgnoreCase))
            ||assignmentDescription is not null&&!string.Equals(verified.Description,assignmentDescription,StringComparison.Ordinal))
            throw new InvalidOperationException("The device's enabled state, active location or assignment description could not be verified. AD changes may already have applied; review before retrying.");
    }
}

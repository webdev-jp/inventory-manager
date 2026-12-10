using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public static class LoanerReturn
{
    public static IReadOnlyList<string> DisableAndVerify(IAdService ad, InventoryItem loaner, string disabledOu, string ticket)
    {
        var link = LoanerAssignment.Get(loaner);
        if (link is null || link.LoanerId != loaner.Id || !LoanerTicketMessage.SameTicket(link.Ticket, ticket))
            throw new InvalidOperationException("This record is not the linked temporary loaner. No AD changes were attempted.");
        if (loaner["Domain"] == "Off-Domain") throw new InvalidOperationException("This loaner is off-domain and cannot be disabled through AD. Reconcile its domain status before returning it here.");
        var before = ad.GetComputer(loaner.DeviceName) ?? throw new InvalidOperationException("The loaner was not found in AD. Its return was not completed.");
        if (!before.Name.Equals(loaner.DeviceName, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The AD computer identity did not match the loaner.");
        var description = $"Disabled per ticket # {ticket}";
        var warnings = new List<string>();
        bool DisabledVerified()
        {
            var current = ad.GetComputer(loaner.DeviceName);
            return current is not null && current.Name.Equals(before.Name, StringComparison.OrdinalIgnoreCase) && !current.Enabled;
        }
        try
        {
            ad.SetComputerEnabled(loaner.DeviceName, false);
        }
        catch
        {
            // An AD error can follow a successful write. Only complete on fresh final evidence.
            if (!DisabledVerified()) throw;
        }
        if (!DisabledVerified()) throw new InvalidOperationException("The loaner's disabled state could not be verified. Its return was not completed.");

        // Filing and descriptive updates are best effort; a verified disable is required.
        try
        {
            ad.SetComputerDescription(loaner.DeviceName, description);
            if (ad.GetComputer(loaner.DeviceName)?.Description != description)
                warnings.Add("AD ticket description was not verified.");
        }
        catch (Exception ex) { warnings.Add("AD ticket description update failed: " + ex.Message); }
        try
        {
            if (!before.DistinguishedName.EndsWith("," + disabledOu, StringComparison.OrdinalIgnoreCase)) ad.MoveComputer(loaner.DeviceName, disabledOu);
            if (ad.GetComputer(loaner.DeviceName)?.DistinguishedName.EndsWith("," + disabledOu, StringComparison.OrdinalIgnoreCase) != true)
                warnings.Add("Move to Disabled Computers OU was not verified; the device may remain in its existing OU.");
        }
        catch (Exception ex) { warnings.Add("Move to Disabled Computers OU failed; the device may remain in its existing OU: " + ex.Message); }
        if (!DisabledVerified()) throw new InvalidOperationException("The loaner's disabled state could not be verified after AD updates. Its return was not completed.");
        return warnings;
    }
}

using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;

namespace InventoryManager.App;

internal static class AssignmentClearSelection
{
    private static readonly string[] AssignmentFields =
        ["DeviceName", "Username", "FirstName", "LastName", "StaffType", "CellPhone", "DeviceModel", "Description", "DeviceUse"];

    // Dialogs pump the refresh timer. Resolve IDs after confirmation, never mutate the
    // objects captured before the dialog (InventoryStore.Load/Save replaces them).
    internal static List<InventoryItem> Resolve(List<InventoryItem> current,
        IReadOnlyList<InventoryItem> confirmed, string actor, DateTime utcNow)
    {
        var resolved = new List<InventoryItem>();
        foreach (var before in confirmed)
        {
            var matches = current.Where(i => i.Id == before.Id).ToList();
            if (matches.Count != 1)
                throw new InvalidOperationException($"'{before.DeviceName}' was removed or changed. Select it again.");
            var item = matches[0];
            if (item.Status != before.Status || item.ADFlagReason != before.ADFlagReason
                || AssignmentFields.Any(field => item[field] != before[field]))
                throw new InvalidOperationException($"The assignment for '{before.DeviceName}' changed while confirmation was open. Review it and try again.");
            if (!string.Equals(item.EditLockedBy, actor, StringComparison.OrdinalIgnoreCase)
                || !DateTime.TryParse(item.EditLockedAtUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lockedAt)
                || utcNow - lockedAt.ToUniversalTime() >= RecordEditLock.StaleAfter)
                throw new InvalidOperationException($"The editing reservation for '{before.DeviceName}' expired or changed. Try again.");
            resolved.Add(item);
        }
        return resolved;
    }

    internal static void VerifySaved(IReadOnlyList<InventoryItem> saved, IReadOnlyList<InventoryItem> cleared)
    {
        foreach (var expected in cleared)
        {
            var matches = saved.Where(i => i.Id == expected.Id && i.DeviceName == expected.DeviceName).ToList();
            if (matches.Count != 1 || UserNoDevice.HasAssignmentData(matches[0])
                || !string.IsNullOrEmpty(matches[0]["StaffType"]) || !string.IsNullOrEmpty(matches[0].ADFlagReason)
                || matches[0].Status != expected.Status)
                throw new IOException($"The saved assignment for '{expected.DeviceName}' could not be confirmed as cleared. Review the record before retrying.");
        }
    }
}

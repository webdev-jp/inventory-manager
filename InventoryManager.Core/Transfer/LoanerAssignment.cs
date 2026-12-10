using System.Text.Json;
using System.Text.Json.Nodes;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public sealed record LoanerLink(string SessionId, int OriginalId, int LoanerId, string Username,
    string OriginalStatus, string LoanerStatus, string PreviousDescription, string PreviousDeviceUse,
    string Actor, string Ticket, DateTime StartedAtUtc);

public static class LoanerAssignment
{
    private static readonly string[] PersonFields = ["Username", "FirstName", "LastName", "StaffType", "CellPhone", "DeviceModel", "Description"];
    public static LoanerLink? Get(InventoryItem item)
    {
        if (string.IsNullOrWhiteSpace(item["AssetDetails"])) return null;
        try { return (JsonNode.Parse(item["AssetDetails"]) as JsonObject)?["ActiveLoaner"]?.Deserialize<LoanerLink>(); }
        catch (JsonException) when (!item["AssetDetails"].Contains("ActiveLoaner", StringComparison.Ordinal)) { return null; }
    }
    private static void Set(InventoryItem item, LoanerLink? link)
    {
        var details = string.IsNullOrWhiteSpace(item["AssetDetails"]) ? new JsonObject() : JsonNode.Parse(item["AssetDetails"])!.AsObject();
        if (link is null) details.Remove("ActiveLoaner"); else details["ActiveLoaner"] = JsonSerializer.SerializeToNode(link);
        item["AssetDetails"] = details.ToJsonString();
    }
    public static string Label(InventoryItem item)
    {
        var link = Get(item);
        return link is null ? "" : item.Id == link.OriginalId ? "Original — in repair" : "Temporary loaner";
    }
    public static bool Available(InventoryItem item) => Available(item, false);
    public static bool Available(InventoryItem item, bool includeDisabled) => !InventorySchema.IsNoDevice(item.DeviceName)
        && (item.Status is "Current" or "ITStock" || includeDisabled && item.Status == "DisabledDevices") && !item.IsSharedGeneric
        && !UserNoDevice.HasAssignedUser(item) && string.IsNullOrWhiteSpace(item["CellPhone"])
        && string.IsNullOrWhiteSpace(item["DeviceModel"]) && string.IsNullOrEmpty(item.ADFlagReason)
        && (includeDisabled || string.IsNullOrEmpty(item.ADComputerDisabled)) && Get(item) is null;

    public static string AssignmentDescription(string username,DateTimeOffset assignedAt)
    {
        var local=TimeZoneInfo.ConvertTime(assignedAt,TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
        return $"Loaner being assigned to user {username}, {local.ToString("MM/dd/yyyy h:mm:ss tt",System.Globalization.CultureInfo.InvariantCulture)}";
    }
    public static IReadOnlyList<int> Assign(List<InventoryItem> items, int originalId, int loanerId, string username, string actor, string ticket, bool activationVerified = false, DateTimeOffset? assignedAt = null)
    {
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(ticket)) throw new InvalidOperationException("Enter a ticket and sign in before assigning a loaner.");
        ticket = LoanerTicketMessage.NormalizeReference(ticket);
        var original = items.Single(i => i.Id == originalId);
        var loaner = items.Single(i => i.Id == loanerId);
        CheckLock(original, actor); CheckLock(loaner, actor);
        if (original.Id == loaner.Id || original.DeviceName.Equals(loaner.DeviceName, StringComparison.OrdinalIgnoreCase) || original.Status != "Current" || InventorySchema.IsNoDevice(original.DeviceName)
            || original.IsSharedGeneric || string.IsNullOrWhiteSpace(username) || !original.Username.Equals(username, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(original.ADFlagReason) || Get(original) is not null || !Available(loaner, activationVerified))
            throw new InvalidOperationException("The original assignment or loaner availability changed. Refresh and choose an assigned current device and an unassigned active loaner.");
        if (items.Any(i => Get(i)?.Username.Equals(username, StringComparison.OrdinalIgnoreCase) == true))
            throw new InvalidOperationException("This person already has an active loaner. Return it before issuing another.");
        var link = new LoanerLink(Guid.NewGuid().ToString("N"), original.Id, loaner.Id, username,
            original.Status, loaner.Status == "DisabledDevices" ? "Current" : loaner.Status,
            loaner.Status == "DisabledDevices" && UserNoDevice.IsDisabledNote(loaner.Description) ? "" : loaner.Description,
            loaner["DeviceUse"], actor, ticket, (assignedAt??DateTimeOffset.UtcNow).UtcDateTime);
        foreach (var field in PersonFields) loaner[field] = original[field];
        loaner.Description=AssignmentDescription(username,new DateTimeOffset(DateTime.SpecifyKind(link.StartedAtUtc,DateTimeKind.Utc)));
        loaner["DeviceUse"] = "Assigned user";
        original.Status = "Limbo"; loaner.Status = "Current";
        if(activationVerified){loaner.ADComputerDisabled="";loaner.ADComputerNotFound="";}
        Set(original, link); Set(loaner, link);
        InventoryTicketLinks.AddExistingReference(original,ticket,actor);InventoryTicketLinks.AddExistingReference(loaner,ticket,actor);
        return [original.Id, loaner.Id];
    }

    public static IReadOnlyList<int> Return(List<InventoryItem> items, int deviceId, string expectedSessionId, string actor)
    {
        var link = Get(items.Single(i => i.Id == deviceId)) ?? throw new InvalidOperationException("This device has no active loaner assignment.");
        if (link.SessionId != expectedSessionId) throw new InvalidOperationException("The loaner assignment changed. Refresh before returning it.");
        var original = items.Single(i => i.Id == link.OriginalId);
        var loaner = items.Single(i => i.Id == link.LoanerId);
        CheckLock(original, actor); CheckLock(loaner, actor);
        if (original.DeviceName.Equals(loaner.DeviceName, StringComparison.OrdinalIgnoreCase)
            || Get(original) != link || Get(loaner) != link || original.Status != "Limbo" || loaner.Status != "Current"
            || !original.Username.Equals(link.Username, StringComparison.OrdinalIgnoreCase) || !loaner.Username.Equals(link.Username, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The linked devices or assignments changed. Review both records; nothing was restored.");
        // Keep current hardware and person details; only remove the temporary assignment.
        foreach (var field in PersonFields) loaner[field] = "";
        loaner.Description = $"Disabled per ticket # {link.Ticket}"; loaner["DeviceUse"] = link.PreviousDeviceUse;
        loaner.ADFlagReason = "";
        original.Status = link.OriginalStatus; loaner.Status = "DisabledDevices";
        loaner.ADComputerDisabled = "Computer object disabled in AD";
        Set(original, null); Set(loaner, null);
        DeviceRepairs.Close(original);
        return [original.Id, loaner.Id];
    }
    private static void CheckLock(InventoryItem item, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || RecordEditLock.IsLockedByOther(item, actor, DateTime.UtcNow)
            || !string.IsNullOrWhiteSpace(item.EditLockedBy))
            throw new InvalidOperationException($"Close any editor/offboarding window for '{item.DeviceName}' before changing its loaner assignment.");
    }

    public static IReadOnlyList<int> Cancel(List<InventoryItem> items, IReadOnlyList<InventoryItem> expected,
        string sessionId, string username, string actor, string ticket, string reason)
    {
        if(!string.Equals(actor,"suexampleowner",StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Cancel loaner arrangement is available only to suexampleowner.");
        if(string.IsNullOrWhiteSpace(actor)||string.IsNullOrWhiteSpace(reason)||expected.Count==0)
            throw new InvalidOperationException("Select the loaner arrangement, sign in and enter a cancellation reason.");
        ticket=Tickets.TicketRequirement.Validate(ticket);
        var linked=items.Where(i=>Get(i)?.SessionId==sessionId).ToList();
        if(!linked.Select(i=>i.Id).Order().SequenceEqual(expected.Select(i=>i.Id).Order()))
            throw new InvalidOperationException("The loaner arrangement changed. Reopen the cancellation window.");
        var link=Get(linked[0])!;
        if(!link.Username.Equals(username,StringComparison.OrdinalIgnoreCase) || link.OriginalId==link.LoanerId || linked.Any(i=>Get(i)!=link ||
            i.Id!=link.OriginalId&&i.Id!=link.LoanerId || !string.IsNullOrWhiteSpace(i.Username)&&!i.Username.Equals(username,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The linked identities differ. Review the records before cancelling.");
        foreach(var row in linked)
        {
            var before=expected.Single(i=>i.Id==row.Id);
            if(row.DeviceName!=before.DeviceName || row.Status!=before.Status || row["AssetDetails"]!=before["AssetDetails"] ||
                row["SerialNumber"]!=before["SerialNumber"] || PersonFields.Any(f=>row[f]!=before[f]) ||
                RecordEditLock.IsLockedByOther(row,"loaner-cancellation",DateTime.UtcNow))
                throw new InvalidOperationException("A linked record changed or is being edited. Reopen the cancellation window.");
        }
        var original=linked.FirstOrDefault(i=>i.Id==link.OriginalId);
        var loaner=linked.FirstOrDefault(i=>i.Id==link.LoanerId);
        if(loaner is not null)
        {
            if(!items.Any(i=>i.Id!=loaner.Id && i.Username.Equals(username,StringComparison.OrdinalIgnoreCase)) && UserNoDevice.HasAssignedUser(loaner))
                UserNoDevice.MoveUserToNoDevice(items,loaner).NoDeviceRow.Status=InventorySchema.PeopleOnlyStatus;
            foreach(var field in PersonFields)loaner[field]="";
            loaner.Description=link.PreviousDescription;
            loaner["DeviceUse"]=link.PreviousDeviceUse;
            loaner.ADFlagReason="";
        }
        if(original is not null && original.Status=="Limbo")original.Status=link.OriginalStatus;
        foreach(var row in linked)
        {
            var details=string.IsNullOrWhiteSpace(row["AssetDetails"])?new JsonObject():JsonNode.Parse(row["AssetDetails"])!.AsObject();
            var history=details["CancelledLoaners"] as JsonArray ?? new JsonArray();
            if(history.Parent is null)details["CancelledLoaners"]=history;
            history.Add(JsonSerializer.SerializeToNode(new{Link=link,CancelledBy=actor,CancelledAtUtc=DateTimeOffset.UtcNow,
                Ticket=ticket,Reason=reason.Trim(),DeviceName=row.DeviceName,OriginalMissing=original is null,LoanerMissing=loaner is null}));
            details.Remove("ActiveLoaner");row["AssetDetails"]=details.ToJsonString();
            if(row==original)DeviceRepairs.Cancel(row,actor,ticket,reason);
        }
        return items.Select(i=>i.Id).ToArray();
    }
    public static IReadOnlyList<int> LinkTicket(List<InventoryItem> items, int deviceId, string expectedDevice, string expectedUsername,
        string? expectedSession, string ticket, string actor)
    {
        ticket=LoanerTicketMessage.Ticket(ticket);
        var selected=items.Single(i=>i.Id==deviceId);CheckLock(selected,actor);
        if(selected.DeviceName!=expectedDevice||selected.Username!=expectedUsername)throw new InvalidOperationException("The selected record changed. Refresh and select it again.");
        var link=Get(selected);
        if(link?.SessionId!=expectedSession)throw new InvalidOperationException("The loaner assignment changed. Refresh before linking a ticket.");
        if(link is null){InventoryTicketLinks.Add(selected,ticket,actor);return [selected.Id];}
        var original=items.Single(i=>i.Id==link.OriginalId);var loaner=items.Single(i=>i.Id==link.LoanerId);
        CheckLock(original,actor);CheckLock(loaner,actor);
        if(Get(original)!=link||Get(loaner)!=link)throw new InvalidOperationException("The loaner links changed. Review both records before linking a ticket.");
        var updated=link with{Ticket=ticket};
        foreach(var item in new[]{original,loaner})
        {
            InventoryTicketLinks.AddExistingReference(item,link.Ticket,actor);InventoryTicketLinks.Add(item,ticket,actor);Set(item,updated);
        }
        return [original.Id,loaner.Id];
    }
    public static void Protect(InventoryItem before, InventoryItem? after)
    {
        if (Get(before) is null) return;
        if (after is null || before.Status != after.Status || before.DeviceName != after.DeviceName
            || before["DeviceUse"] != after["DeviceUse"] || PersonFields.Any(f => before[f] != after[f]))
            throw new InvalidOperationException($"'{before.DeviceName}' has an active loaner assignment. Use Return Loaner / Restore Original before clearing, transferring, retiring or deleting either device.");
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using InventoryManager.Core.Models;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Transfer;

public sealed record RepairEntry(string Id, string Actor, string Machine, DateTimeOffset At, string Text, string Ticket, bool UpdateTicket, bool CloseTicket = false, bool SendViaApi = false, string ClosureFieldsJson = "");
public sealed record DeviceRepairOrder(string Id, string Ticket, string Problem, string PlannedRepairs,
    DateTimeOffset OpenedAt, DateTimeOffset? ClosedAt, IReadOnlyList<RepairEntry> Entries, string PreviousStatus="", bool Standalone=false);

public static partial class DeviceRepairs
{
    public static IReadOnlyList<DeviceRepairOrder> History(InventoryItem item) =>
        Metadata(item)["RepairOrders"]?.Deserialize<List<DeviceRepairOrder>>() ?? [];

    public static DeviceRepairOrder? Current(InventoryItem item) => History(item).LastOrDefault();

    private static JsonObject Metadata(InventoryItem item) => string.IsNullOrWhiteSpace(item["AssetDetails"])
        ? new JsonObject() : JsonNode.Parse(item["AssetDetails"])!.AsObject();

    public static void Validate(string problem, string plannedRepairs)
    {
        if (string.IsNullOrWhiteSpace(problem) || string.IsNullOrWhiteSpace(plannedRepairs))
            throw new ArgumentException("Describe the device problem and the repairs planned or in progress.");
    }

    private static void Write(InventoryItem item, IReadOnlyList<DeviceRepairOrder> orders)
    {
        var metadata = Metadata(item);
        metadata["RepairOrders"] = JsonSerializer.SerializeToNode(orders);
        item["AssetDetails"] = metadata.ToJsonString();
    }

    public static void Open(InventoryItem item, string id, string ticket, string problem, string planned, string actor)
    {
        Validate(problem, planned);
        var orders = History(item).ToList();
        if (orders.Any(o => o.ClosedAt is null))
            throw new InvalidOperationException("This device already has an open repair order. Review it before assigning another loaner.");
        var at = DateTimeOffset.UtcNow;
        orders.Add(new(id, ticket, problem.Trim(), planned.Trim(), at, null,
            [new(Guid.NewGuid().ToString("N"), actor, Environment.MachineName, at,
                "Repair order opened.\r\n\r\nReported problem\r\n" + problem.Trim() + "\r\n\r\nPlanned repairs\r\n" + planned.Trim(), ticket, false)]));
        Write(item, orders);
    }

    public static void Close(InventoryItem item)
    {
        var orders = History(item).ToList();
        if (orders.Count == 0 || orders[^1].ClosedAt is not null) return;
        orders[^1] = orders[^1] with { ClosedAt = DateTimeOffset.UtcNow };
        Write(item, orders);
    }

    public static void Cancel(InventoryItem item,string actor,string ticket,string reason)
    {
        var orders=History(item).ToList();
        if(orders.Count==0||orders[^1].ClosedAt is not null)return;
        var at=DateTimeOffset.UtcNow;
        var entry=new RepairEntry(Guid.NewGuid().ToString("N"),actor,Environment.MachineName,at,
            "Loaner arrangement cancelled. Repair completion and equipment return were not confirmed. Reason: "+reason.Trim(),ticket,false);
        orders[^1]=orders[^1] with{ClosedAt=at,Entries=orders[^1].Entries.Append(entry).ToArray()};
        Write(item,orders);
    }

    public static IReadOnlyList<int> Update(List<InventoryItem> items, InventoryItem expected,
        string? expectedOrderId, string ticket, string problem, string planned, string note, string actor, string entryId)
    {
        var item = items.Single(i => i.Id == expected.Id);
        if (item.DeviceName != expected.DeviceName || item.Username != expected.Username || item.Status != "Limbo" ||
            LoanerAssignment.Get(item)?.SessionId != LoanerAssignment.Get(expected)?.SessionId)
            throw new InvalidOperationException("This repair assignment changed. Reopen the repair order before saving.");
        if (!string.IsNullOrWhiteSpace(item.EditLockedBy))
            throw new InvalidOperationException("This device is being updated by another operation. Close its editor and retry.");
        var orders = History(item).ToList();
        var order = orders.LastOrDefault();
        if (order?.Id != expectedOrderId || order?.ClosedAt is not null)
            throw new InvalidOperationException("The repair order changed or was closed. Reopen it before saving.");
        if (order?.Entries.Any(e => e.Id == entryId) == true) return [];
        var link = LoanerAssignment.Get(item);
        var reference = TicketFor(item, order, ticket);
        var skip = TicketRequirement.IsBypass(ticket);
        if (skip && !TicketRequirement.IsBypassOwner(actor)) throw new UnauthorizedAccessException("Only the owner can skip the repair ticket.");
        var expectedTicket = skip ? TicketFor(expected, Current(expected), ticket) : ticket;
        if (!LoanerTicketMessage.SameTicket(reference, expectedTicket))
            throw new InvalidOperationException("The repair ticket changed. Reopen the repair order.");
        Validate(problem, planned);
        TicketRequirement.Require(ticket);
        if (order is null)
        {
            Open(item, link?.SessionId ?? Guid.NewGuid().ToString("N"), reference, problem, planned, actor);
            orders = History(item).ToList();
            order = orders[^1];
        }
        else if (problem != order.Problem || planned != order.PlannedRepairs)
        {
            // Appends from other technicians can coexist, but edited details require a fresh copy.
            var before = Current(expected);
            if (before is null || before.Problem != order.Problem || before.PlannedRepairs != order.PlannedRepairs)
                throw new InvalidOperationException("Another technician updated the repair details. Reopen the order to review their changes.");
        }
        var detailChanged = order.Problem != problem || order.PlannedRepairs != planned;
        var text = detailChanged || expectedOrderId is null
            ? "Reported problem\r\n" + problem.Trim() + "\r\n\r\nRepairs planned or in progress\r\n" + planned.Trim() : "";
        if (!string.IsNullOrWhiteSpace(note)) text += (text.Length > 0 ? "\r\n\r\n" : "") + note.Trim();
        if (text.Length == 0) return [];
        var entry = new RepairEntry(entryId, actor, Environment.MachineName, DateTimeOffset.UtcNow, text, skip ? ticket : reference, !skip, SendViaApi: !skip);
        orders[^1] = order with { Problem = problem.Trim(), PlannedRepairs = planned.Trim(), Ticket = reference, Entries = [.. order.Entries, entry] };
        Write(item, orders);
        InventoryTicketLinks.AddExistingReference(item, reference, actor);
        return [item.Id];
    }

    private static string TicketFor(InventoryItem item, DeviceRepairOrder? order, string fallback) =>
        order?.Standalone == true ? order.Ticket : LoanerAssignment.Get(item)?.Ticket
            ?? InventoryTicketLinks.Get(item).OrderByDescending(t => t.LinkedAtUtc).FirstOrDefault()?.Ticket
            ?? order?.Ticket ?? fallback;

    public static IEnumerable<TicketUpdate> TicketUpdates(InventoryItem item) => TicketUpdates(item, newApiEntriesOnly: false);

    internal static IEnumerable<TicketUpdate> TicketUpdates(InventoryItem item, bool newApiEntriesOnly)
    {
        foreach (var order in History(item))
        foreach (var entry in order.Entries.Where(e => e.UpdateTicket && !TicketRequirement.IsBypass(e.Ticket) && (!newApiEntriesOnly || e.SendViaApi)))
        {
            var reference=order.Standalone?order.Ticket:entry.Ticket;
            var first=order.Entries[0].Id==entry.Id;
            var opened=order.Standalone&&first;
            var completed = order.Standalone && entry.CloseTicket;
            var create=TicketRequirement.IsCreate(reference);
            var createRequest=create&&opened;
            yield return new("repair-" + entry.Id, entry.Actor, item.DeviceName, opened?"Repair order opened":completed?"Repair completed":"Repair order updated",
                "Device: " + item.DeviceName + "\r\n\r\n" + entry.Text,
                create ? "" : reference, entry.At, create&&!createRequest?"WaitingForTicket":"Pending",createRequest,
                Machine: entry.Machine, AllowMissingTicketCreation: opened, VerifiedForClosure: completed && entry.CloseTicket, HappyFoxClosureFieldsJson: entry.ClosureFieldsJson);
        }
    }
}

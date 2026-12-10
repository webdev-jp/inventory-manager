using InventoryManager.Core.Models;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Transfer;
public static partial class DeviceRepairs
{
    private static InventoryItem StandaloneTarget(List<InventoryItem> items,InventoryItem expected)
    {
        var item=items.Single(i=>i.Id==expected.Id);
        if(item.DeviceName!=expected.DeviceName||item.Username!=expected.Username||item.Status!=expected.Status)
            throw new InvalidOperationException("The device changed. Refresh and try again.");
        if(!string.IsNullOrWhiteSpace(item.EditLockedBy))throw new InvalidOperationException("This device is being updated by another operation.");
        if(InventorySchema.IsNoDevice(item.DeviceName)||LoanerAssignment.Get(item) is not null)
            throw new InvalidOperationException("Select a device without an active loaner arrangement. Linked devices use their existing repair/loaner workflow.");
        return item;
    }
    public static IReadOnlyList<int> StartStandalone(List<InventoryItem> items,InventoryItem expected,string ticket,string problem,string planned,string actor)
    {
        var item=StandaloneTarget(items,expected);
        if(item.Status=="Limbo")throw new InvalidOperationException("This device is already in repair.");
        if(string.IsNullOrWhiteSpace(actor))throw new InvalidOperationException("Sign in before opening a repair order.");
        ticket=TicketRequirement.Require(ticket);
        var prior=item.Status;
        Open(item,Guid.NewGuid().ToString("N"),ticket,problem,planned,actor);
        var orders=History(item).ToList();var order=orders[^1];
        orders[^1]=order with{PreviousStatus=prior,Standalone=true,Entries=[order.Entries[0] with{UpdateTicket=true}]};
        Write(item,orders);item.Status="Limbo";
        InventoryTicketLinks.AddExistingReference(item,ticket,actor);
        return [item.Id];
    }
    public static IReadOnlyList<int> FinishStandalone(List<InventoryItem> items,InventoryItem expected,string orderId,string actor,string note,bool sendTicketUpdate=true, string closureFieldsJson = "")
    {
        var item=StandaloneTarget(items,expected);var orders=History(item).ToList();var order=orders.LastOrDefault();
        if(item.Status!="Limbo"||order is null||order.Id!=orderId||!order.Standalone||order.ClosedAt is not null)
            throw new InvalidOperationException("This standalone repair changed or is already complete. Refresh the device.");
        if(string.IsNullOrWhiteSpace(actor))throw new InvalidOperationException("Sign in before completing repairs.");
        if(string.IsNullOrWhiteSpace(note))throw new ArgumentException("Describe the repairs performed before marking the device repaired.");
        if (!sendTicketUpdate && (!TicketRequirement.IsBypassOwner(actor) || !TicketRequirement.IsBypass(TicketRequirement.Require())))
            throw new UnauthorizedAccessException("Only the owner can skip the linked repair ticket.");
        var at=DateTimeOffset.UtcNow;
        var entry=new RepairEntry(Guid.NewGuid().ToString("N"),actor,Environment.MachineName,at,"Repair completed.\r\nRepairs performed: "+note.Trim()+"\r\nDevice moved to Disabled Devices and available for reuse.",order.Ticket,sendTicketUpdate,CloseTicket: sendTicketUpdate, SendViaApi: sendTicketUpdate, ClosureFieldsJson: closureFieldsJson);
        orders[^1]=order with{ClosedAt=at,Entries=[..order.Entries,entry]};Write(item,orders);
        item.Status="DisabledDevices";
        return [item.Id];
    }
    public static IReadOnlyList<int> LinkStandaloneTicket(List<InventoryItem> items,InventoryItem expected,string orderId,string ticket,string actor)
    {
        var item=StandaloneTarget(items,expected);var orders=History(item).ToList();var order=orders.LastOrDefault();
        if(order is null||order.Id!=orderId||!order.Standalone)throw new InvalidOperationException("The repair order changed.");
        ticket=LoanerTicketMessage.Ticket(ticket);orders[^1]=order with{Ticket=ticket};Write(item,orders);
        InventoryTicketLinks.AddExistingReference(item,ticket,actor);return [item.Id];
    }
}

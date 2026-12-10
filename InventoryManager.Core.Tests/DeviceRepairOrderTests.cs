using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class DeviceRepairOrderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("repair-orders-").FullName;
    private string PathName => Path.Combine(_folder, "inventory.json");
    private InventoryStore Seed(bool withOrder = true)
    {
        var store = new InventoryStore(PathName);
        store.Items.AddRange([
            new InventoryItem { Id = 1, DeviceName = "ORIGINAL", Username = "person", Status = "Current" },
            new InventoryItem { Id = 2, DeviceName = "LOANER", Status = "DisabledDevices" }
        ]);
        store.Items[0]["AssetDetails"] = "{\"Unrelated\":\"preserve\"}";
        store.Save();
        var claim = store.ReserveLoaner(1, 2, "person", "tech", "12451");
        store.CommitReservedLoaner(1, 2, "person", "tech", "12451", claim,
            withOrder ? "Damaged screen" : null, withOrder ? "Replace screen" : null);
        return store;
    }

    [Fact]
    public void LoanerCreatesRepairOrderAtomicallyAndReturnRetainsHistory()
    {
        var store = Seed();
        var original = store.Items.Single(i => i.Id == 1);
        var order = DeviceRepairs.Current(original)!;
        Assert.Equal("Damaged screen", order.Problem);
        Assert.Equal(LoanerAssignment.Get(original)!.SessionId, order.Id);
        Assert.Contains("preserve", original["AssetDetails"]);
        store.ReturnLoaner(1, order.Id, "tech");
        original = store.Items.Single(i => i.Id == 1);
        Assert.Equal("Current", original.Status);
        Assert.NotNull(DeviceRepairs.Current(original)!.ClosedAt);
        Assert.Single(DeviceRepairs.History(original));
    }

    [Fact]
    public async Task ConcurrentNotesBothPersistAndRetriesDoNotCreateExtraUpdates()
    {
        var store = Seed();
        var expected = store.Items.Single(i => i.Id == 1).Clone();
        var order = DeviceRepairs.Current(expected)!;
        await Task.WhenAll(new[] { "first", "second" }.Select(id => Task.Run(() =>
            new InventoryStore(PathName).UpdateRepairOrder(expected, order.Id, "IT00012451",
                order.Problem, order.PlannedRepairs, id + " note", "tech", id))));
        store.Load();
        store.UpdateRepairOrder(expected, order.Id, "12451", order.Problem, order.PlannedRepairs, "first note", "tech", "first");
        var original = store.Items.Single(i => i.Id == 1);
        Assert.Equal(3, DeviceRepairs.Current(original)!.Entries.Count);
        var updates = DeviceRepairs.TicketUpdates(original).ToArray();
        Assert.Equal(2, updates.Length);
        Assert.All(updates, update => {
            Assert.True(LoanerTicketMessage.SameTicket(update.Ticket, "12451"));
            Assert.False(update.CreateNew);
            Assert.False(update.AllowMissingTicketCreation);
        });
    }

    [Fact]
    public void StaleDetailsAndClosedOrderRejectUpdatesWithoutLosingHistory()
    {
        var store = Seed();
        var expected = store.Items.Single(i => i.Id == 1).Clone();
        var order = DeviceRepairs.Current(expected)!;
        store.UpdateRepairOrder(expected, order.Id, "12451", order.Problem, "Parts ordered", "", "tech", "one");
        Assert.Throws<InvalidOperationException>(() => store.UpdateRepairOrder(expected, order.Id, "12451", order.Problem,
            "Another repair", "", "other-tech", "two"));
        store.ReturnLoaner(1, order.Id, "tech");
        Assert.Throws<InvalidOperationException>(() => store.UpdateRepairOrder(expected, order.Id, "12451", order.Problem,
            order.PlannedRepairs, "Late note", "tech", "three"));
        store.Load();
        Assert.Equal(2, DeviceRepairs.Current(store.Items.Single(i => i.Id == 1))!.Entries.Count);
    }

    [Fact]
    public void ExistingLoanerCanGainAnOrderAndUsesNewlyLinkedTicket()
    {
        var store = Seed(false);
        var original = store.Items.Single(i => i.Id == 1).Clone();
        var session = LoanerAssignment.Get(original)!.SessionId;
        store.LinkRecordTicket(1, original.DeviceName, original.Username, session, "IT00013000", "tech");
        Assert.Throws<InvalidOperationException>(() => store.UpdateRepairOrder(original, null, "12451", "Battery", "Replace battery", "Checked", "tech", "old"));
        store.Load();
        original = store.Items.Single(i => i.Id == 1).Clone();
        store.UpdateRepairOrder(original, null, "13000", "Battery", "Replace battery", "Checked", "tech", "new");
        var update = Assert.Single(DeviceRepairs.TicketUpdates(store.Items.Single(i => i.Id == 1)));
        Assert.True(LoanerTicketMessage.SameTicket(update.Ticket, "13000"));
        Assert.Contains("Checked", update.Summary);
    }

    [Fact]
    public void MissingRepairDetailsAbortCommitAndKeepReservationRecoverable()
    {
        var store = Seed();
        var original = store.Items.Single(i => i.Id == 1);
        var order = DeviceRepairs.Current(original)!;
        store.ReturnLoaner(1, order.Id, "tech");
        var claim = store.ReserveLoaner(1, 2, "person", "tech", "12451");
        Assert.Throws<ArgumentException>(() => store.CommitReservedLoaner(1, 2, "person", "tech", "12451", claim, "", ""));
        store.Load();
        Assert.Equal("Current", store.Items.Single(i => i.Id == 1).Status);
        store.ReleaseLoanerReservation(claim);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}

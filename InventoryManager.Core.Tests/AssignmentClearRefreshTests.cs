using InventoryManager.App;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class AssignmentClearRefreshTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "assignment-refresh-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly DateTime _now = DateTime.UtcNow;
    private InventoryStore Create()
    {
        var store = new InventoryStore(_file);
        var item = new InventoryItem { Id = 312, DeviceName = "LAB-DEVICE-81", Status = "Current", Username = "formeruser",
            FirstName = "Former", LastName = "User", Description = "Former User", EditLockedBy = "suexampleowner", EditLockedAtUtc = _now.ToString("o") };
        item["Model"] = "Latitude 5430"; item["CellPhone"] = "555-0100";
        store.Items.Add(item);
        Assert.Equal(InventorySaveResult.Success, store.Save());
        return store;
    }

    [Fact]
    public void RefreshDuringConfirmation_ClearsLiveDeviceAndPreservesPersonAndOtherSessionEdits()
    {
        var store = Create();
        var old = store.Items.Single();
        var confirmed = new[] { old.Clone() };
        var other = new InventoryStore(_file); other.Load();
        other.Items.Add(new InventoryItem { Id = 900, DeviceName = "OTHER-PC", Status = "Current", Username = "anotheruser" });
        Assert.Equal(InventorySaveResult.Success, other.Save());
        store.Load(); // Timer reload while the confirmation dialog is displayed.
        var targets = AssignmentClearSelection.Resolve(store.Items, confirmed, "suexampleowner", _now);
        Assert.NotSame(old, targets.Single());
        Assert.True(DeviceAssignment.Clear("suexampleowner", store.Items, targets.Single()));
        Assert.Equal(InventorySaveResult.Success, store.Save());
        AssignmentClearSelection.VerifySaved(store.Items, targets);
        var device = store.Items.Single(i => i.Id == 312);
        Assert.Empty(device.Username); Assert.Empty(device.FirstName); Assert.Empty(device.LastName);
        Assert.Equal("Current", device.Status); Assert.Equal("Latitude 5430", device["Model"]);
        var person = Assert.Single(store.Items.Where(i => i.Username == "formeruser"));
        Assert.Equal(InventorySchema.PeopleOnlyStatus, person.Status); Assert.Equal("555-0100", person["CellPhone"]);
        Assert.Contains(store.Items, i => i.Id == 900 && i.Username == "anotheruser");
    }

    [Fact]
    public void StaleObjectMutation_IsDetectedInsteadOfReportingSuccess()
    {
        var store = Create(); var stale = store.Items.Single();
        store.Load();
        DeviceAssignment.Clear("suexampleowner", store.Items, stale);
        Assert.Equal(InventorySaveResult.Success, store.Save());
        Assert.Throws<IOException>(() => AssignmentClearSelection.VerifySaved(store.Items, new[] { stale }));
    }

    [Theory]
    [InlineData("assignment")]
    [InlineData("lock")]
    [InlineData("missing")]
    [InlineData("expired")]
    public void ChangedSelectionOrReservation_StopsBeforeClearing(string change)
    {
        var store = Create(); var confirmed = new[] { store.Items.Single().Clone() };
        store.Load();
        if (change == "assignment") store.Items[0].Username = "newperson";
        if (change == "lock") store.Items[0].EditLockedBy = "anotheroperator";
        if (change == "missing") store.Items.Clear();
        if (change == "expired") store.Items[0].EditLockedAtUtc = _now.AddHours(-1).ToString("o");
        Assert.Throws<InvalidOperationException>(() => AssignmentClearSelection.Resolve(store.Items, confirmed, "suexampleowner", _now));
        if (store.Items.Count > 0) Assert.Equal("Former", store.Items[0].FirstName);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _file, _file + ".tmp", _file + ".lock" })
            if (File.Exists(path)) File.Delete(path);
    }
}

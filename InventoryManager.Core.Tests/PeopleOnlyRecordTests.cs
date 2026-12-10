using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class PeopleOnlyRecordTests
{
    [Fact]
    public void PeopleOnlyRecordRoundTripsWithoutBecomingCurrent()
    {
        var folder = Path.Combine(Path.GetTempPath(), "PeopleOnlyCheck-" + Guid.NewGuid()); Directory.CreateDirectory(folder);
        try
        {
            var store = new InventoryStore(Path.Combine(folder, "inventory.json")); store.Load();
            store.Items.Add(new InventoryItem { Id = 1, Status = InventorySchema.PeopleOnlyStatus, Username = "jdoe", FirstName = "Jane", LastName = "Doe", DeviceName = "No PC" });
            Assert.Equal(InventorySaveResult.Success, store.Save());
            var reload = new InventoryStore(store.DataFilePath); reload.Load();
            Assert.Equal(InventorySchema.PeopleOnlyStatus, Assert.Single(reload.Items).Status);
            var person = Assert.Single(PeopleView.Build(reload.Items)); Assert.True(person.HasNoDevice); Assert.Empty(person.Devices);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void LaterLaptopAssignmentMovesPersonToDeviceWithoutDisablingAPhantomNoPcComputer()
    {
        var ad = new FakeAdService();
        ad.Computers["LAPTOP-1"] = new AdComputerInfo("LAPTOP-1", "CN=LAPTOP-1,DC=x", false, "");
        var person = new InventoryItem { Id = 1, Status = InventorySchema.PeopleOnlyStatus, Username = "jdoe", FirstName = "Jane", LastName = "Doe", DeviceName = "No PC" };
        person["CellPhone"] = "202-555-0100";
        var device = new InventoryItem { Id = 2, Status = "DisabledDevices", DeviceName = "LAPTOP-1" };
        ComputerIdentityHandoff.Apply(ad, person, device, "Jane", "Doe", "jdoe", "", "OU=Disabled,DC=x");
        Assert.Equal("Current", device.Status); Assert.Equal("jdoe", device.Username); Assert.Equal("202-555-0100", device["CellPhone"]);
        Assert.Equal(InventorySchema.PeopleOnlyStatus, person.Status); Assert.Empty(person.Username); Assert.Empty(person.ADComputerDisabled);
        Assert.DoesNotContain(ad.ComputerDescriptionCalls, c => c.Identity == "No PC");
        Assert.Equal("jdoe", Assert.Single(PeopleView.Build([person, device])).Username);
    }
}

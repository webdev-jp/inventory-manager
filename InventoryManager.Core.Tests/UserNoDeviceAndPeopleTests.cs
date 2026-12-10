using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class UserNoDeviceAndPeopleTests
{
    private static InventoryItem Row(int id, string device, string user = "", string first = "", string last = "", string status = "Current", string cell = "", string model = "")
    {
        var item = new InventoryItem { Id = id, DeviceName = device, Username = user, FirstName = first, LastName = last, Status = status };
        item["CellPhone"] = cell;
        item["DeviceModel"] = model;
        return item;
    }

    // ---- UserNoDevice ----

    [Fact]
    public void MoveUserToNoDevice_CreatesNoPcRow_WithThePersonsFields_AndClearsTheDevice()
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith", cell: "202-555-0100", model: "iPhone 14");
        device.Description = "John Smith***";
        device.ADFlagReason = "No matching AD user found";
        var items = new List<InventoryItem> { device };

        var result = UserNoDevice.MoveUserToNoDevice(items, device);

        Assert.True(result.Created);
        Assert.Equal(2, items.Count);
        var noDeviceRow = result.NoDeviceRow;
        Assert.Equal("No PC", noDeviceRow.DeviceName);
        Assert.Equal("Current", noDeviceRow.Status);
        Assert.Equal("jsmith", noDeviceRow.Username);
        Assert.Equal("John", noDeviceRow.FirstName);
        Assert.Equal("Smith", noDeviceRow.LastName);
        Assert.Equal("202-555-0100", noDeviceRow["CellPhone"]);
        Assert.Equal("iPhone 14", noDeviceRow["DeviceModel"]);
        Assert.Equal(2, noDeviceRow.Id);

        Assert.Equal("DEV-1", device.DeviceName);
        Assert.Equal("", device.Username);
        Assert.Equal("", device.FirstName);
        Assert.Equal("", device.LastName);
        Assert.Equal("", device.Description);
        Assert.Equal("", device["CellPhone"]);
        Assert.Equal("", device["DeviceModel"]);
        Assert.Equal("", device.ADFlagReason);
    }

    [Fact]
    public void MoveUserToNoDevice_KeepsTheDevicesHardwareFields()
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith");
        device["SerialNumber"] = "SN123";
        device["Model"] = "Latitude 7440";

        UserNoDevice.MoveUserToNoDevice([device], device);

        Assert.Equal("SN123", device["SerialNumber"]);
        Assert.Equal("Latitude 7440", device["Model"]);
    }

    [Fact]
    public void MoveUserToNoDevice_ReusesTheUsersExistingNoPcRow_AndFillsOnlyBlankPhoneFields()
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith", cell: "202-555-0100", model: "iPhone 14");
        var existing = Row(7, "No PC", "JSmith", "John", "Smith", cell: "202-555-9999");
        var items = new List<InventoryItem> { device, existing };

        var result = UserNoDevice.MoveUserToNoDevice(items, device);

        Assert.False(result.Created);
        Assert.Same(existing, result.NoDeviceRow);
        Assert.Equal(2, items.Count);
        Assert.Equal("202-555-9999", existing["CellPhone"]);   // already had one - not overwritten
        Assert.Equal("iPhone 14", existing["DeviceModel"]);    // was blank - filled in
    }

    [Fact]
    public void MoveUserToNoDevice_AUserWithOnlyANameIsMatchedToTheirNoPcRowByName()
    {
        var device = Row(1, "DEV-1", "", "John", "Smith");
        var existing = Row(7, "No PC", "", "john", "SMITH");
        var items = new List<InventoryItem> { device, existing };

        var result = UserNoDevice.MoveUserToNoDevice(items, device);

        Assert.False(result.Created);
        Assert.Same(existing, result.NoDeviceRow);
    }

    [Fact]
    public void MoveUserToNoDevice_ADifferentPersonsNoPcRowIsNotReused()
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith");
        var someoneElse = Row(7, "No PC", "msmith", "Mary", "Smith");
        var items = new List<InventoryItem> { device, someoneElse };

        var result = UserNoDevice.MoveUserToNoDevice(items, device);

        Assert.True(result.Created);
        Assert.NotSame(someoneElse, result.NoDeviceRow);
        Assert.Equal(3, items.Count);
    }

    [Fact]
    public void MoveUserToNoDevice_RefusesANoPcRow_AndADeviceWithNoUser()
    {
        var noPc = Row(1, "No PC", "jsmith", "John", "Smith");
        var empty = Row(2, "DEV-2");

        Assert.Throws<ArgumentException>(() => UserNoDevice.MoveUserToNoDevice([noPc, empty], noPc));
        Assert.Throws<ArgumentException>(() => UserNoDevice.MoveUserToNoDevice([noPc, empty], empty));
    }

    [Fact]
    public void HasAssignedUser_TrueForAUsernameOrJustAName_FalseForNeither()
    {
        Assert.True(UserNoDevice.HasAssignedUser(Row(1, "D", "jsmith")));
        Assert.True(UserNoDevice.HasAssignedUser(Row(1, "D", first: "John")));
        Assert.True(UserNoDevice.HasAssignedUser(Row(1, "D", last: "Smith")));
        Assert.False(UserNoDevice.HasAssignedUser(Row(1, "D")));
    }

    // ---- ClearAssignment ----

    [Fact]
    public void ClearAssignment_EmptiesEverythingAboutThePerson_AndKeepsTheDevice()
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith", status: "DisabledDevices", cell: "202-555-0100", model: "iPhone 14");
        device.Description = "John Smith***";
        device.ADFlagReason = "No matching AD user found";
        device["SerialNumber"] = "SN1";
        device["Model"] = "Latitude 7440";
        device["Domain"] = "CONTOSO";
        device["ESET"] = "Installed";
        device["Splashtop"] = "Yes";
        device.ADComputerDisabled = "Computer object disabled in AD";

        Assert.True(UserNoDevice.ClearAssignment(device));

        Assert.Equal(("", "", "", "", "", ""), (device.Username, device.FirstName, device.LastName, device.Description, device["CellPhone"], device["DeviceModel"]));
        Assert.Equal("", device.ADFlagReason);
        Assert.Equal("DEV-1", device.DeviceName);
        Assert.Equal("DisabledDevices", device.Status);
        Assert.Equal(("SN1", "Latitude 7440", "CONTOSO", "Installed", "Yes"), (device["SerialNumber"], device["Model"], device["Domain"], device["ESET"], device["Splashtop"]));
        Assert.Equal("Computer object disabled in AD", device.ADComputerDisabled);
    }

    [Theory]
    [InlineData("Disabled per ticket # 123")]
    [InlineData("  disabled per ticket # 123 | John Smith***")]
    public void ClearAssignment_KeepsADisabledPerDescription_ButClearsTheRest(string description)
    {
        var device = Row(1, "DEV-1", "jsmith", "John", "Smith", status: "DisabledDevices", cell: "202-555-0100", model: "iPhone 14");
        device.Description = description;

        Assert.True(UserNoDevice.ClearAssignment(device));

        Assert.Equal(description, device.Description);
        Assert.Equal(("", "", "", "", ""), (device.Username, device.FirstName, device.LastName, device["CellPhone"], device["DeviceModel"]));
    }

    [Fact]
    public void ClearAssignment_ADeviceWithOnlyADisabledPerDescription_HasNothingToClear()
    {
        var device = Row(1, "DEV-1", status: "DisabledDevices");
        device.Description = "Disabled per ticket # 123";

        Assert.False(UserNoDevice.HasAssignmentData(device));
        Assert.False(UserNoDevice.ClearAssignment(device));
        Assert.Equal("Disabled per ticket # 123", device.Description);
    }

    [Fact]
    public void ClearAssignment_OnADeviceWithNothingAssigned_ChangesNothing()
    {
        var device = Row(1, "DEV-1", status: "DisabledDevices");

        Assert.False(UserNoDevice.ClearAssignment(device));
    }

    [Theory]
    [InlineData("cell")]
    [InlineData("model")]
    [InlineData("description")]
    public void ClearAssignment_ALeftoverPhoneOrDescription_CountsAsAnAssignment(string which)
    {
        var device = Row(1, "DEV-1", status: "DisabledDevices");
        switch (which)
        {
            case "cell": device["CellPhone"] = "202-555-0100"; break;
            case "model": device["DeviceModel"] = "iPhone 14"; break;
            default: device.Description = "Offboarded 2026-10-01"; break;
        }

        Assert.True(UserNoDevice.HasAssignmentData(device));
        Assert.True(UserNoDevice.ClearAssignment(device));
        Assert.False(UserNoDevice.HasAssignmentData(device));
    }

    // ---- PeopleView ----

    [Fact]
    public void People_GroupedByUsername_WithEveryRealDevice_AndStatusLabels()
    {
        var items = new[]
        {
            Row(1, "DEV-1", "jsmith", "John", "Smith"),
            Row(2, "DEV-2", "JSMITH", "John", "Smith", status: "DisabledDevices"),
            Row(3, "DEV-3", "ajones", "Alice", "Jones"),
        };

        var people = PeopleView.Build(items);

        Assert.Equal(2, people.Count);
        Assert.Equal("ajones", people[0].Username);                       // Jones before Smith
        var smith = people[1];
        Assert.Equal(["DEV-1", "DEV-2"], smith.Devices.Select(d => d.DeviceName));
        Assert.Equal(["Device Inventory", "Disabled Devices"], smith.Devices.Select(d => d.StatusLabel));
        Assert.False(smith.HasNoDevice);
    }

    [Theory]
    [InlineData("No PC", "202-555-0100")]
    [InlineData("No PC", "")]
    [InlineData(" no pc ", "")]
    [InlineData("", "202-555-0100")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void People_ANoPcRowMakesAPersonWhoIsHasNoDevice(string device, string cell)
    {
        var people = PeopleView.Build([Row(1, device, "jsmith", "John", "Smith", cell: cell)]);

        var p = Assert.Single(people);
        Assert.True(p.HasNoDevice);
        Assert.Empty(p.Devices);
        Assert.Equal(cell, p.CellPhone);
        Assert.Single(p.Records);
    }

    [Fact]
    public void People_APersonWithADeviceAndANoPcRow_IsNotHasNoDevice_AndShowsOneDevice()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jsmith", "John", "Smith"), Row(2, "No PC", "jsmith", "John", "Smith")]);

        var p = Assert.Single(people);
        Assert.False(p.HasNoDevice);
        Assert.Single(p.Devices);
    }

    [Fact]
    public void People_ANameOnlyRowJoinsTheUsernameGroupWithTheSaRequesterme_ElseStandsAlone()
    {
        var items = new[]
        {
            Row(1, "DEV-1", "jsmith", "John", "Smith"),
            Row(2, "DEV-2", "", "john", "SMITH"),
            Row(3, "DEV-3", "", "Pat", "Lee"),
        };

        var people = PeopleView.Build(items);

        Assert.Equal(2, people.Count);
        var smith = people.Single(p => p.LastName == "Smith");
        Assert.Equal(["DEV-1", "DEV-2"], smith.Devices.Select(d => d.DeviceName));
        var lee = people.Single(p => p.LastName == "Lee");
        Assert.Equal("", lee.Username);
        Assert.Single(lee.Devices);
    }

    [Fact]
    public void People_UnassignedDevicesAreNotPeople_AndTheSameDeviceIsNotListedTwice()
    {
        var items = new[]
        {
            Row(1, "BENCH-1"),                                    // IT Stock device, nobody attached
            Row(2, "DEV-1", "jsmith", "John", "Smith"),
            Row(3, "DEV-1", "jsmith", "John", "Smith"),           // duplicate record of the same device
        };

        var people = PeopleView.Build(items);

        var p = Assert.Single(people);
        Assert.Single(p.Devices);
    }
}

public class PeopleAdDisabledTests
{
    private static InventoryItem Row(int id, string device, string user, string first, string last, string flag = "")
        => new() { Id = id, DeviceName = device, Username = user, FirstName = first, LastName = last, Status = "Current", ADFlagReason = flag };

    [Fact]
    public void Person_WithAnAdAccountDisabledRow_IsFlaggedDisabled()
    {
        var people = PeopleView.Build([
            Row(1, "DEV-1", "jsmith", "John", "Smith", "AD account disabled"),
            Row(2, "DEV-2", "ajones", "Alice", "Jones"),
            Row(3, "DEV-3", "mlee", "Mia", "Lee", "No matching AD user found"),
        ]);

        Assert.True(people.Single(p => p.Username == "jsmith").IsAdDisabled);
        Assert.False(people.Single(p => p.Username == "ajones").IsAdDisabled);
        Assert.False(people.Single(p => p.Username == "mlee").IsAdDisabled);
    }

    [Fact]
    public void AnyOfAPersonsRowsCarryingTheFlag_MarksThePerson()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jsmith", "John", "Smith"), Row(2, "No PC", "jsmith", "John", "Smith", "AD account disabled")]);

        Assert.True(Assert.Single(people).IsAdDisabled);
    }
}

public class ClearAssignmentKeepingPersonTests
{
    private static InventoryItem Row(int id, string device, string user, string first, string last, string status = "DisabledDevices", string cell = "", string model = "", string desc = "")
    {
        var item = new InventoryItem { Id = id, DeviceName = device, Username = user, FirstName = first, LastName = last, Status = status, Description = desc };
        item["CellPhone"] = cell;
        item["DeviceModel"] = model;
        return item;
    }

    [Fact]
    public void StillEmployedPerson_IsMovedToANoDeviceRecord_WithTheirPhone_AndTheDeviceIsCleared()
    {
        var device = Row(1, "LAB-DEVICE-80", "fixturek", "Riley", "Fixture", cell: "202-555-0165", model: "IPHONE 13", desc: "Riley Fixture");
        var items = new List<InventoryItem> { device };

        Assert.True(UserNoDevice.ClearAssignmentKeepingPerson(items, device));

        Assert.Equal(("", "", "", "", "", ""), (device.Username, device.FirstName, device.LastName, device.Description, device["CellPhone"], device["DeviceModel"]));
        Assert.Equal("DisabledDevices", device.Status);
        var kept = items.Single(i => i.DeviceName == "No PC");
        Assert.Equal(("fixturek", "Riley", "Fixture", "202-555-0165", "IPHONE 13", "Current"), (kept.Username, kept.FirstName, kept.LastName, kept["CellPhone"], kept["DeviceModel"], kept.Status));
    }

    [Fact]
    public void ADisabledPerDescription_IsKeptOnTheDevice()
    {
        var device = Row(1, "LAB-DEVICE-80", "fixturek", "Riley", "Fixture", cell: "202-555-0165", desc: "Disabled per ticket # 123");
        var items = new List<InventoryItem> { device };

        UserNoDevice.ClearAssignmentKeepingPerson(items, device);

        Assert.Equal("Disabled per ticket # 123", device.Description);
        Assert.Equal("202-555-0165", items.Single(i => i.DeviceName == "No PC")["CellPhone"]);
    }

    [Fact]
    public void AnExistingNoDeviceRecord_IsReused()
    {
        var device = Row(1, "LAB-DEVICE-80", "fixturek", "Riley", "Fixture", cell: "202-555-0165");
        var existing = Row(2, "No PC", "fixturek", "Riley", "Fixture", status: "Current");
        var items = new List<InventoryItem> { device, existing };

        UserNoDevice.ClearAssignmentKeepingPerson(items, device);

        Assert.Equal(2, items.Count);
        Assert.Equal("202-555-0165", existing["CellPhone"]);   // blank on the No Device record, so filled in
    }

    [Fact]
    public void ADeviceWithNobodyOnIt_JustGetsThePlainClear()
    {
        var device = Row(1, "BENCH-1", "", "", "", desc: "Offboarded 2026-10-01");
        var items = new List<InventoryItem> { device };

        Assert.True(UserNoDevice.ClearAssignmentKeepingPerson(items, device));

        Assert.Equal("", device.Description);
        Assert.Single(items);
    }
}

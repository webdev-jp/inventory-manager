using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class ComputerIdentityHandoffTests
{
    private const string DisabledOu = "OU=Disabled Computers,OU=Domain Computers,DC=contoso,DC=local";

    [Fact]
    public void Apply_NewDeviceWasDisabled_EnablesNewAndDisablesOldAndRelocates()
    {
        var ad = new FakeAdService();
        ad.Computers["OLD-PC"] = new AdComputerInfo("OLD-PC", "CN=OLD-PC,OU=Domain Computers,DC=contoso,DC=local", true, "Doe, Jane***");
        ad.Computers["NEW-PC"] = new AdComputerInfo("NEW-PC", "CN=NEW-PC,DC=x", false, "");

        var oldItem = new InventoryItem { Id = 1, DeviceName = "OLD-PC", Status = "Current", FirstName = "Jane", LastName = "Doe", Username = "doej", Description = "Doe, Jane***", ADFlagReason = "Flagged reason" };
        oldItem["CellPhone"] = "202-555-0100";
        oldItem["DeviceModel"] = "iPhone 15";
        var newItem = new InventoryItem { Id = 2, DeviceName = "NEW-PC", Status = "ITStock" };

        ComputerIdentityHandoff.Apply(ad, oldItem, newItem, "Jane", "Doe", "doej", "Flagged reason", DisabledOu);

        // New device needed enabling (Maintainer, 2026-09-18) -> old device disabled in AD, moved
        // into the Disabled Computers OU, Description cleared, local identity wiped, moved to
        // Disabled Devices.
        Assert.False(ad.Computers["OLD-PC"].Enabled);
        Assert.EndsWith(DisabledOu, ad.Computers["OLD-PC"].DistinguishedName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", ad.Computers["OLD-PC"].Description);
        Assert.Equal("", oldItem.Username);
        Assert.Equal("", oldItem.FirstName);
        Assert.Equal("", oldItem.LastName);
        Assert.Equal("", oldItem.Description);
        Assert.Equal("", oldItem["CellPhone"]);
        Assert.Equal("", oldItem["DeviceModel"]);
        Assert.Equal("", oldItem.ADFlagReason);
        Assert.Equal("DisabledDevices", oldItem.Status);
        Assert.Equal("Computer object disabled in AD", oldItem.ADComputerDisabled);

        // New device: enabled, takes over identity, AD standing, and the person's own cellphone
        // info (this belongs to the person, not the laptop - Maintainer, 2026-09-17) - Status Current.
        Assert.True(ad.Computers["NEW-PC"].Enabled);
        Assert.Equal("Doe, Jane***", ad.Computers["NEW-PC"].Description);
        Assert.Equal("doej", newItem.Username);
        Assert.Equal("Jane", newItem.FirstName);
        Assert.Equal("Doe", newItem.LastName);
        Assert.Equal("Doe, Jane***", newItem.Description);
        Assert.Equal("202-555-0100", newItem["CellPhone"]);
        Assert.Equal("iPhone 15", newItem["DeviceModel"]);
        Assert.Equal("Flagged reason", newItem.ADFlagReason); // carried over from the old device
        Assert.Equal("Current", newItem.Status);
        Assert.Equal("", newItem.ADComputerDisabled);
    }

    [Fact]
    public void Apply_NewDeviceAlreadyEnabled_StillRetiresOldDevice()
    {
        var ad = new FakeAdService();
        ad.Computers["OLD-PC"] = new AdComputerInfo("OLD-PC", "CN=OLD-PC,OU=Domain Computers,DC=contoso,DC=local", true, "Doe, Jane***");
        ad.Computers["NEW-PC"] = new AdComputerInfo("NEW-PC", "CN=NEW-PC,DC=x", true, "");

        var oldItem = new InventoryItem { Id = 1, DeviceName = "OLD-PC", Status = "Current", FirstName = "Jane", LastName = "Doe", Username = "doej", Description = "Doe, Jane***" };
        oldItem["CellPhone"] = "202-555-0100";
        var newItem = new InventoryItem { Id = 2, DeviceName = "NEW-PC", Status = "ITStock" };

        ComputerIdentityHandoff.Apply(ad, oldItem, newItem, "Jane", "Doe", "doej", "", DisabledOu);

        Assert.False(ad.Computers["OLD-PC"].Enabled);
        Assert.Single(ad.MoveComputerCalls);
        Assert.Equal("DisabledDevices", oldItem.Status);
        Assert.Equal("Computer object disabled in AD", oldItem.ADComputerDisabled);
        Assert.Equal("", oldItem.Username);
        Assert.Equal("", oldItem.Description);
        Assert.Equal("", oldItem["CellPhone"]);

        // New device was already fine - untouched enabled-wise, but still takes over the identity.
        Assert.True(ad.Computers["NEW-PC"].Enabled);
        Assert.Equal("doej", newItem.Username);
        Assert.Equal("202-555-0100", newItem["CellPhone"]);
        Assert.Equal("Current", newItem.Status);
    }

    [Fact]
    public void Apply_OldDeviceAlreadyInDisabledOu_NotMovedAgain()
    {
        // Maintainer, 2026-09-17: mirrors the same "already there -> leave it alone" guard the
        // Move-to dropdown's own disable-on-move helper uses - no redundant AD write. New device
        // must be seeded disabled here so the enable/disable/relocate branch actually runs at all.
        var ad = new FakeAdService();
        ad.Computers["OLD-PC"] = new AdComputerInfo("OLD-PC", $"CN=OLD-PC,{DisabledOu}", true, "");
        ad.Computers["NEW-PC"] = new AdComputerInfo("NEW-PC", "CN=NEW-PC,DC=x", false, "");

        var oldItem = new InventoryItem { Id = 1, DeviceName = "OLD-PC" };
        var newItem = new InventoryItem { Id = 2, DeviceName = "NEW-PC" };

        ComputerIdentityHandoff.Apply(ad, oldItem, newItem, "Jane", "Doe", "doej", "", DisabledOu);

        Assert.Empty(ad.MoveComputerCalls);
        Assert.EndsWith(DisabledOu, ad.Computers["OLD-PC"].DistinguishedName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Apply_NewDeviceHadItsOwnStaleCellphoneInfo_OverwrittenByOldDevices()
    {
        // The new device is presumably coming from IT Stock/Unknown/etc. and might carry stale
        // cellphone fields from whoever had it last - the incoming person's own info must win, not
        // merge with or defer to whatever was already sitting there.
        var ad = new FakeAdService();
        ad.Computers["OLD-PC"] = new AdComputerInfo("OLD-PC", "CN=OLD-PC,DC=x", true, "");
        ad.Computers["NEW-PC"] = new AdComputerInfo("NEW-PC", "CN=NEW-PC,DC=x", true, "");

        var oldItem = new InventoryItem { Id = 1, DeviceName = "OLD-PC" };
        oldItem["CellPhone"] = "202-555-0100";
        oldItem["DeviceModel"] = "iPhone 15";
        var newItem = new InventoryItem { Id = 2, DeviceName = "NEW-PC" };
        newItem["CellPhone"] = "555-000-9999";
        newItem["DeviceModel"] = "Stale Old Phone";

        ComputerIdentityHandoff.Apply(ad, oldItem, newItem, "Jane", "Doe", "doej", "", DisabledOu);

        Assert.Equal("202-555-0100", newItem["CellPhone"]);
        Assert.Equal("iPhone 15", newItem["DeviceModel"]);
    }

    [Fact]
    public void Apply_DoesNotTouchHardwareFields_OnlyIdentityFields()
    {
        var ad = new FakeAdService();
        ad.Computers["OLD-PC"] = new AdComputerInfo("OLD-PC", "CN=OLD-PC,DC=x", true, "");
        ad.Computers["NEW-PC"] = new AdComputerInfo("NEW-PC", "CN=NEW-PC,DC=x", true, "");

        var oldItem = new InventoryItem { Id = 1, DeviceName = "OLD-PC" };
        var newItem = new InventoryItem { Id = 2, DeviceName = "NEW-PC" };
        newItem["Model"] = "Latitude 5420";
        newItem["SerialNumber"] = "ABC123";

        ComputerIdentityHandoff.Apply(ad, oldItem, newItem, "Jane", "Doe", "doej", "", DisabledOu);

        Assert.Equal("Latitude 5420", newItem["Model"]);
        Assert.Equal("ABC123", newItem["SerialNumber"]);
    }

    [Fact]
    public void MissingAdComputerDoesNotChangeAssignment()
    {
        var ad=new FakeAdService();var oldItem=new InventoryItem{Id=1,DeviceName="OLD-PC",Username="doej",Status="Current"};var newItem=new InventoryItem{Id=2,DeviceName="NEW-PC"};
        Assert.Throws<InvalidOperationException>(()=>ComputerIdentityHandoff.Apply(ad,oldItem,newItem,"Jane","Doe","doej","",DisabledOu));
        Assert.Equal("doej",oldItem.Username);Assert.Equal("Current",oldItem.Status);Assert.Empty(newItem.Username);
    }
    [Theory][InlineData(true)][InlineData(false)]
    public void FailedOrUnconfirmedDisableDoesNotChangeAssignment(bool throws)
    {
        var ad=new FakeAdService();ad.Computers["OLD-PC"]=new("OLD-PC","CN=OLD-PC,DC=x",true,"");ad.Computers["NEW-PC"]=new("NEW-PC","CN=NEW-PC,DC=x",true,"");
        ad.SetComputerEnabledOverride=(_,_)=>{if(throws)throw new InvalidOperationException("Access denied");};
        var oldItem=new InventoryItem{Id=1,DeviceName="OLD-PC",Username="doej",Status="Current"};var newItem=new InventoryItem{Id=2,DeviceName="NEW-PC"};
        Assert.Throws<InvalidOperationException>(()=>ComputerIdentityHandoff.Apply(ad,oldItem,newItem,"Jane","Doe","doej","",DisabledOu));
        Assert.Equal("doej",oldItem.Username);Assert.Equal("Current",oldItem.Status);Assert.Empty(newItem.Username);
    }
}
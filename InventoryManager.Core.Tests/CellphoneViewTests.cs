using InventoryManager.Core.CellPhones;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public sealed class CellphoneViewTests
{
    private static InventoryItem Phone(int id,string user,string device,string number,string model="")
    {
        var row=new InventoryItem{Id=id,DeviceName=device,Username=user,FirstName="First",LastName="Last",Status="Current"};
        row["CellPhone"]=number;row["DeviceModel"]=model;return row;
    }
    [Fact]
    public void OriginalAndLoanerCopiesProduceOnePhoneWithItsModel()
    {
        var rows=CellphoneView.Build([Phone(1,"person","ORIGINAL","202-555-0100"),Phone(2,"person","LOANER","(202) 555-0100","iPhone 15")]);
        var phone=Assert.Single(rows);Assert.Equal("iPhone 15",phone.Model);Assert.Equal("First",phone.FirstName);Assert.Equal("Last",phone.LastName);
    }
    [Fact]
    public void KeepsEachPhoneAndDistinctOwnersEvenWhenNumbersMatch()
    {
        var rows=CellphoneView.Build([Phone(1,"person","ONE","111","iPhone"),Phone(2,"person","TWO","222","Galaxy"),Phone(3,"another","THREE","111","Pixel")]);
        Assert.Equal(3,rows.Count);
    }
    [Fact]
    public void IncludesPhoneForPersonWithoutLaptopAndExcludesEmptyHardwareRecords()
    {
        var rows=CellphoneView.Build([Phone(1,"person","No PC","2025550100","iPhone"),Phone(2,"other","LAPTOP","","")]);
        Assert.Equal("2025550100",Assert.Single(rows).PhoneNumber);
    }
    [Fact]
    public void TabRenamesKeepTheStoredStatusKeysUnchanged()
    {
        Assert.Equal("Device Inventory",InventorySchema.Statuses.Single(s=>s.Key=="Current").Label);
        Assert.Equal("Disabled Devices",InventorySchema.Statuses.Single(s=>s.Key=="DisabledDevices").Label);
        Assert.Equal("All Staff",InventorySchema.Statuses.Single(s=>s.Key==InventorySchema.PeopleOnlyStatus).Label);
        Assert.Equal("People",InventorySchema.PeopleOnlyStatus);
    }
}

using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class AdUserNamingTests
{
    [Theory]
    [InlineData("Smith", "John", "Smith, John")]
    [InlineData("  Smith ", " John ", "Smith, John")]
    [InlineData("", "John", "John")]
    [InlineData("Smith", "", "Smith")]
    [InlineData(null, null, "")]
    public void FormatName_IsLastCommaFirst(string? last, string? first, string expected) =>
        Assert.Equal(expected, AdUserNaming.FormatName(last, first));

    [Theory]
    [InlineData("John Smith", "John", "Smith")]
    [InlineData("Mary Ann Smith", "Mary Ann", "Smith")]
    [InlineData("Smith, John", "John", "Smith")]
    [InlineData("Smith,  Mary Ann", "Mary Ann", "Smith")]
    [InlineData("Madonna", "Madonna", "")]
    [InlineData("", "", "")]
    public void SplitFullName_AcceptsBothOrders(string input, string first, string last) =>
        Assert.Equal((first, last), AdUserNaming.SplitFullName(input));
}

public class GridColumnsTests
{
    [Fact]
    public void DisabledDevicesTab_ShowsDeviceHardwareAndManagementColumnsOnly()
    {
        Assert.Equal(["Device", "Device Model", "Serial #", "Domain", "ESET Profile", "Splashtop", "Description"],
            InventoryManager.Core.InventorySchema.GridColumnsFor("DisabledDevices").Select(c => c.Header));
    }

    [Fact]
    public void ServersTab_ShowsOnlyDeviceDomainEsetProfileAndDescription()
    {
        Assert.Equal(["Device", "Domain", "ESET Profile", "Description"],
            InventoryManager.Core.InventorySchema.GridColumnsFor("Servers").Select(c => c.Header));
    }

    [Theory]
    [InlineData("Current")]
    [InlineData("ITStock")]
    public void OtherTabs_KeepTheFullDeviceFirstColumnList(string status) =>
        Assert.Same(InventoryManager.Core.InventorySchema.GridColumns, InventoryManager.Core.InventorySchema.GridColumnsFor(status));
}

using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class GroupPickerVisibilityTests
{
    [Theory]
    [InlineData("MSOL_AD_Sync")]
    [InlineData("prefix_msol_suffix")]
    [InlineData("SQLServer2005MSSQLUser$HOST")]
    [InlineData("sqlserver-agents")]
    [InlineData("FIMSyncAdmins")]
    [InlineData("fim-operators")]
    [InlineData("EXAMPLE-DC$-group")]
    [InlineData("Cert Publishers")]
    [InlineData("certificate-services")]
    public void InfrastructureMarkersAreHidden(string name) => Assert.False(GroupPickerVisibility.IsVisible(name));

    [Theory]
    [InlineData("Accounting")]
    [InlineData("All Staff")]
    [InlineData("Teams Users")]
    [InlineData("DC Operations")]
    public void OrdinaryGroupsStayAvailable(string name) => Assert.True(GroupPickerVisibility.IsVisible(name));

    [Theory]
    [InlineData("CERT-Printer-Access")]
    [InlineData("SQLSERVER-PRINT")]
    [InlineData("MSOL Printer")]
    [InlineData("FIM Print Users")]
    [InlineData("DC$-Printers")]
    public void PrinterGroupsHaveAnInfrastructureVisibilityException(string name) => Assert.True(GroupPickerVisibility.IsVisible(name));
}

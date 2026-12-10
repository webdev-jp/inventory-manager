using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class LoanerReturnTests
{
    private static (FakeAdService Ad, List<InventoryItem> Items) Setup()
    {
        var original = new InventoryItem { Id = 1, DeviceName = "ORIGINAL", Status = "Current", Username = "person", FirstName = "John", LastName = "Doe" };
        var loaner = new InventoryItem { Id = 2, DeviceName = "LOANER", Status = "Current" };
        var items = new List<InventoryItem> { original, loaner };
        LoanerAssignment.Assign(items, 1, 2, "person", "agent", "T-1");
        var ad = new FakeAdService();
        ad.Computers["ORIGINAL"] = new("ORIGINAL", "CN=ORIGINAL,OU=Laptops,DC=test", true, "Original description");
        ad.Computers["LOANER"] = new("LOANER", "CN=LOANER,OU=Laptops,DC=test", true, "Temporary assignment");
        return (ad, items);
    }

    [Fact]
    public void OnlyTemporaryLoanerIsDisabledMovedAndUnassigned()
    {
        var (ad, items) = Setup(); var originalAd = ad.Computers["ORIGINAL"]; var session = LoanerAssignment.Get(items[1])!.SessionId;
        LoanerReturn.DisableAndVerify(ad, items[1], "OU=Disabled,DC=test", "T-1");
        LoanerAssignment.Return(items, 2, session, "agent");
        Assert.Equal(originalAd, ad.Computers["ORIGINAL"]);
        Assert.All(ad.SetComputerEnabledCalls, call => { Assert.Equal("LOANER", call.Identity); Assert.False(call.Enabled); });
        Assert.All(ad.MoveComputerCalls, call => Assert.Equal("LOANER", call.Identity));
        Assert.Equal("Current", items[0].Status); Assert.Equal("person", items[0].Username);
        Assert.Equal("DisabledDevices", items[1].Status); Assert.Empty(items[1].Username);
        Assert.False(ad.Computers["LOANER"].Enabled); Assert.Equal("Disabled per ticket # T-1", ad.Computers["LOANER"].Description);
    }

    [Theory]
    [InlineData("denied")] [InlineData("ignored-disable")] [InlineData("missing")]
    public void UnverifiedRetirementKeepsBothLoanerLinks(string failure)
    {
        var (ad, items) = Setup();
        if (failure == "denied") ad.SetComputerEnabledOverride = (_, _) => throw new UnauthorizedAccessException("Denied");
        if (failure == "ignored-disable") ad.SetComputerEnabledOverride = (_, _) => { };
        if (failure == "move-denied") ad.MoveComputerOverride = (_, _) => throw new UnauthorizedAccessException("Move denied");
        if (failure == "missing") ad.Computers.Remove("LOANER");
        Assert.ThrowsAny<Exception>(() => LoanerReturn.DisableAndVerify(ad, items[1], "OU=Disabled,DC=test", "T-1"));
        Assert.Equal("Limbo", items[0].Status); Assert.Equal("Current", items[1].Status);
        Assert.All(items, item => Assert.NotNull(LoanerAssignment.Get(item)));
        Assert.True(ad.Computers["ORIGINAL"].Enabled);
    }

    [Fact]
    public void DeniedMoveStillCompletesReturnWithWarning()
    {
        var (ad, items) = Setup(); var session = LoanerAssignment.Get(items[1])!.SessionId;
        ad.MoveComputerOverride = (_, _) => throw new UnauthorizedAccessException("Move denied");
        var warnings = LoanerReturn.DisableAndVerify(ad, items[1], "OU=Disabled,DC=test", "T-1");
        LoanerAssignment.Return(items, 2, session, "agent");
        Assert.Contains(warnings, w => w.Contains("Move denied"));
        Assert.False(ad.Computers["LOANER"].Enabled);
        Assert.Equal("CN=LOANER,OU=Laptops,DC=test", ad.Computers["LOANER"].DistinguishedName);
        Assert.Equal("DisabledDevices", items[1].Status); Assert.Empty(items[1].Username);
        Assert.Equal("person", items[0].Username); Assert.Equal("Current", items[0].Status);
        Assert.All(items, item => Assert.Null(LoanerAssignment.Get(item)));
    }

    [Fact]
    public void DeniedDescriptionDoesNotPreventDisableOrReturn()
    {
        var (ad, items) = Setup();
        ad.SetComputerDescriptionOverride = (_, _) => throw new UnauthorizedAccessException("Description denied");
        var warnings = LoanerReturn.DisableAndVerify(ad, items[1], "OU=Disabled,DC=test", "T-1");
        Assert.Contains(warnings, w => w.Contains("Description denied"));
        Assert.False(ad.Computers["LOANER"].Enabled);
        Assert.EndsWith(",OU=Disabled,DC=test", ad.Computers["LOANER"].DistinguishedName);
    }

    [Fact]
    public void PassingOriginalToRetirementCannotDisableIt()
    {
        var (ad, items) = Setup();
        Assert.Throws<InvalidOperationException>(() => LoanerReturn.DisableAndVerify(ad, items[0], "OU=Disabled,DC=test", "T-1"));
        Assert.Empty(ad.SetComputerEnabledCalls); Assert.Empty(ad.MoveComputerCalls);
    }

    [Fact]
    public void ReturnEmailIsSeparateFromAssignmentEmailButUsesSameTicket()
    {
        var assignment = new LoanerTicketEmail("session-1", "T-1", "John Doe", "doej", "ORIGINAL", "LOANER", "agent", "Jane Agent", DateTimeOffset.Now);
        var returned = assignment with { Id = assignment.Id + ":return", EventKind = "Returned", LoanerModel = "Dell Pro 14", LoanerSerial = "SERIAL123" };
        var text = LoanerTicketMessage.Text(returned);
        Assert.Contains("John Doe returned loaner LOANER.", text);
        Assert.Contains("Loaner device information:", text); Assert.Contains("Dell Pro 14", text); Assert.Contains("SERIAL123", text);
        Assert.Contains("Jane Agent", text); Assert.Equal(assignment.Ticket, returned.Ticket); Assert.NotEqual(assignment.Id, returned.Id);
    }
}

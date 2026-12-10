using InventoryManager.Core.Tickets;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Tests;
public class TicketEmailAccessTests
{
    [Theory]
    [InlineData("suexampleowner",false,true)]
    [InlineData("suexampletech3",false,true)]
    [InlineData("SUEXAMPLETECH3",false,true)]
    [InlineData("suexampleowner",true,false)]
    [InlineData("suexampletech",false,false)]
    [InlineData("suexampletech2",false,false)]
    [InlineData("suexampletech4",false,false)]
    [InlineData("",false,false)]
    public void TicketEmailReviewIsRestrictedToApprovedAccounts(string actor,bool basic,bool expected)
        =>Assert.Equal(expected,InventoryActionPolicy.CanExecute(actor,RestrictedInventoryAction.TicketEmailUpdates,basic));
    [Theory]
    [InlineData("suexampleowner","suexampletech3",false,true)]
    [InlineData("suexampleowner","suexampletech",false,true)]
    [InlineData("SUEXAMPLEOWNER","suexampletech2",false,true)]
    [InlineData("suexampleowner","suexampletech3",true,false)]
    [InlineData("suexampletech3","suexampletech3",false,true)]
    [InlineData("suexampletech3","suexampleowner",false,false)]
    [InlineData("suexampletech3","suexampletech",false,false)]
    [InlineData("","suexampletech",false,false)]
    public void OwnerCanReviewEveryOperatorWhileOtherAccountsKeepTheirOwnScope(string viewer,string actor,bool basic,bool expected)
        =>Assert.Equal(expected,InventoryActionPolicy.CanViewTicketEmailUpdate(viewer,actor,basic));
    [Fact]public void TicketReviewDoesNotGrantOtherOwnerActions()
    {
        Assert.False(InventoryActionPolicy.CanExecute("suexampletech3",RestrictedInventoryAction.AdSyncExclusion));
        Assert.False(InventoryActionPolicy.CanExecute("suexampletech3",RestrictedInventoryAction.MarkServer));
    }

    [Theory]
    [InlineData("suexampleowner", false, true)]
    [InlineData("SUEXAMPLEOWNER", true, false)]
    [InlineData("suexampletech3", false, false)]
    [InlineData("suexampletech", false, false)]
    public void HappyFoxToolsAndTheirQueuedJobsRequireTheOwnerInFullView(string actor, bool basicView, bool expected)
    {
        var routine = new TicketUpdate("routine", actor, "Person", "Password Reset Completed", "", "IT00012900", DateTimeOffset.UtcNow);
        Assert.Equal(expected, InventoryActionPolicy.CanUseHappyFoxTicketTools(actor, basicView));
        Assert.Equal(expected, InventoryActionPolicy.CanAccessTicketUpdate(actor, routine with { CreateViaHappyFox = true }, basicView));
        Assert.Equal(expected, InventoryActionPolicy.CanAccessTicketUpdate(actor, routine with { Action = AssetTicketComment.Action }, basicView));
        Assert.Equal(expected, InventoryActionPolicy.CanAccessTicketUpdate(actor, routine with { Action = "Ticket created on behalf" }, basicView));
        Assert.True(InventoryActionPolicy.CanAccessTicketUpdate(actor, routine, basicView));
    }
}
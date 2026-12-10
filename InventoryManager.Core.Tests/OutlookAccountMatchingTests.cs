using InventoryManager.Core.Tickets;
namespace InventoryManager.Core.Tests;
public class OutlookAccountMatchingTests
{
    [Fact]public void DifferentRepresentationsUseOutlookIdentityComparison()
    {
        var calls=0;Assert.True(OutlookAccountMatching.SameStore("long-entry-id","short-entry-id",(a,b)=>{calls++;return true;}));Assert.Equal(1,calls);
        Assert.False(OutlookAccountMatching.SameStore("mailbox-one","mailbox-two",(_,_)=>false));
    }
    [Fact]public void ExactHexIdentifiersMatchAndMissingOrFailedComparisonsCannotSelectAnotherMailbox()
    {
        Assert.True(OutlookAccountMatching.SameStore("ABC123","abc123",(_,_)=>throw new Exception("Unnecessary COM call")));
        Assert.False(OutlookAccountMatching.SameStore("","abc",(_,_)=>true));
        Assert.Throws<InvalidOperationException>(()=>OutlookAccountMatching.SameStore("one","two",(_,_)=>throw new InvalidOperationException("Outlook cannot compare")));
    }
}
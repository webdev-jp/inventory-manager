using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public class TicketReferenceTests
{
    [Theory]
    [InlineData("12451")][InlineData("IT00012451")][InlineData("it12451")]
    [InlineData(" #IT00012451 ")][InlineData("00012451")]
    public void ItReferencesHaveOneCanonicalNumber(string value) => Assert.Equal("IT00012451", TicketReference.Normalize(value));

    [Theory]
    [InlineData("P&T00012451")][InlineData("T-1")][InlineData("Repair pending")][InlineData("")]
    public void OtherQueuesAndReasonsArePreserved(string value) => Assert.Equal(value, TicketReference.Normalize(value));

    [Theory]
    [InlineData("Ticket #IT00012451", "12451", true)]
    [InlineData("Ticket #12451", "IT00012451", true)]
    [InlineData("Private note: pvt#IT00012451 repair", "12451", true)]
    [InlineData("Ticket #00012451", "IT12451", true)]
    [InlineData("Ticket #IT000264510", "12451", false)]
    [InlineData("Ticket #P&T00012451", "12451", false)]
    [InlineData("Ticket #XIT00012451", "12451", false)]
    [InlineData("Ticket #IT00012451-2", "12451", false)]
    public void EmailMatchSupportsBothFormsButKeepsExactBoundaries(string subject, string ticket, bool matches)
    {
        Assert.Equal(matches, LoanerTicketMessage.Matches(subject, ticket));
        if(matches) Assert.Contains(LoanerTicketMessage.SearchFragment(ticket), subject, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LinkingEquivalentLegacyReferenceDoesNotCreateAnotherLink()
    {
        var item = new InventoryItem { Id=1 };
        item["AssetDetails"] = "{\"LinkedTickets\":[{\"Ticket\":\"12451\",\"LinkedBy\":\"agent\",\"LinkedAtUtc\":\"2026-11-01T12:00:00Z\"}]}";
        InventoryTicketLinks.Add(item,"IT00012451","agent");
        Assert.Single(InventoryTicketLinks.Get(item));
        Assert.Equal("IT00012451",InventoryTicketLinks.Display(item));
    }
}

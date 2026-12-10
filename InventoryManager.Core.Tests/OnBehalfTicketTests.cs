using InventoryManager.Core.Tickets;
namespace InventoryManager.Core.Tests;

public class OnBehalfTicketTests
{
    [Fact]public void OwnerRequestIdentifiesRequesterAndRequestsAssignmentWithoutClosing()
    {
        var job=OnBehalfTicket.Create("suexampleowner","Sample Requester","requester@contoso.example","Laptop problem","Screen does not work");
        Assert.True(job.CreateNew);Assert.Equal("Pending",job.State);
        Assert.Contains("[assignee:exampleowner]",HappyFoxTicketRouting.NewTicketSubject(job));
        Assert.DoesNotContain("status:Closed",HappyFoxTicketRouting.NewTicketSubject(job));
        Assert.Contains("From: Sample Requester <requester@contoso.example>",TicketUpdateEvidence.Body(job));
        Assert.Contains("Created on behalf",TicketUpdateEvidence.Body(job));Assert.Contains("Screen does not work",TicketUpdateEvidence.Body(job));
    }
    [Theory][InlineData("suexampletech3")][InlineData("suexampletech")][InlineData("")]
    public void OtherActorsCannotCreateOrSend(string actor)
    {
        Assert.Throws<InvalidOperationException>(()=>OnBehalfTicket.Create(actor,"Person","person@example.org","Test","Details"));
        var job=OnBehalfTicket.Create("suexampleowner","Person","person@example.org","Test","Details") with{Actor=actor};
        Assert.Throws<InvalidOperationException>(()=>HappyFoxTicketRouting.NewTicketSubject(job));
    }
    [Theory][InlineData("person@example.org\r\nBcc: other@example.org","Test")][InlineData("not-email","Test")][InlineData("person@example.org","Test\r\nInjected")][InlineData("person@example.org","Test [assignee:other]")]
    public void InvalidEmailAndHeaderInjectionAreRejected(string email,string subject)
    {
        Assert.Throws<ArgumentException>(()=>OnBehalfTicket.Create("suexampleowner","Person",email,subject,"Details"));
    }
    [Fact]public void BlankDescriptionIsRejected()=>Assert.Throws<ArgumentException>(()=>OnBehalfTicket.Create("suexampleowner","Person","person@example.org","Test"," "));
}

using System.Text.Json;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class OwnerTicketBypassTests
{
    [Theory]
    [InlineData("suexampletech2")][InlineData("exampleowner")][InlineData("suexampleowner2")][InlineData("")]
    public void OtherActorsCannotSelectOrSubmitBypassReference(string actor)
    {
        using var config=TicketRequirement.TestConfiguration(()=>"123",actor:actor,bypassAudit:_=>{});
        Assert.False(TicketRequirement.CanBypass);
        Assert.Throws<UnauthorizedAccessException>(()=>TicketRequirement.NewBypass());
        Assert.Throws<TicketRequiredException>(()=>TicketRequirement.Require("BYPASS-"+Guid.NewGuid().ToString("N")));
    }
    [Fact]
    public async Task OwnerChoiceFlowsAcrossStepsAndLogsBeforeFirstRequiredAction()
    {
        var logged=new List<string>();var choice="";
        using var config=TicketRequirement.TestConfiguration(()=>throw new Exception("Ticket prompt should be bypassed"),()=>choice,v=>choice=v,"suexampleowner",value=>logged.Add(value));
        var bypass=TicketRequirement.NewBypass();TicketRequirement.ConfirmChoice(bypass);Assert.Empty(logged);
        using(TicketRequirement.Begin())await Task.Run(()=>Assert.Equal(bypass,TicketRequirement.Require()));
        Assert.Equal(bypass,TicketRequirement.Require());Assert.Equal(new[]{bypass},logged);
        Assert.Equal("Ticket skipped by suexampleowner",TicketRequirement.Display(bypass));
    }
    [Fact]
    public void AuditFailureBlocksBypassAndMalformedMarkersAreNotOrdinaryTickets()
    {
        using var config=TicketRequirement.TestConfiguration(()=>"123",actor:"suexampleowner",bypassAudit:_=>throw new IOException("Shared audit unavailable"));
        Assert.Throws<IOException>(()=>TicketRequirement.Require(TicketRequirement.NewBypass()));
        Assert.Throws<TicketRequiredException>(()=>TicketRequirement.Validate("BYPASS-123"));
    }
    [Fact]
    public async Task BypassOutcomesNeverCreateTicketJobsOrSearchOutlook()
    {
        var bypass="BYPASS-"+Guid.NewGuid().ToString("N");
        SecurityEvent E(SecurityEventType type,string detail,string actor="suexampleowner")=>new("2026-11-20T18:00:00Z",actor,"PC",type,SecuritySeverity.Info,"person",detail);
        Assert.Null(TicketUpdateEvidence.From(E(SecurityEventType.AccountUnlockCompleted,"Task ticket: "+bypass+"; Unlock confirmed."),[]));
        Assert.Null(TicketUpdateEvidence.From(E(SecurityEventType.TicketActionReported,JsonSerializer.Serialize(new TicketActionPayload("Account offboarding","Completed",bypass))),[]));
        Assert.Throws<InvalidDataException>(()=>TicketUpdateEvidence.From(E(SecurityEventType.AccountUnlockCompleted,"Task ticket: "+bypass,"suexampletech2"),[]));
        var job=new TicketUpdate("id","suexampleowner","person","Completed","Confirmed",bypass,DateTimeOffset.UtcNow,"Pending",true);
        var searched=false;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.ResolveAsync(job,()=>{searched=true;return Task.FromResult<IReadOnlyList<InventoryManager.Core.Transfer.TicketMail>>([]);}));
        Assert.False(searched);Assert.Throws<InvalidOperationException>(()=>HappyFoxTicketRouting.NewTicketSubject(job));
    }
    [Fact]
    public void RealTicketsAndCreateRequestsStillWorkNormallyForOtherActors()
    {
        using var config=TicketRequirement.TestConfiguration(()=>"12451",actor:"suexampletech2");
        Assert.Equal("IT00012451",TicketRequirement.Require());
        var create=TicketRequirement.NewRequest();using(TicketRequirement.Begin(create))Assert.Equal(create,TicketRequirement.Require());
    }
}

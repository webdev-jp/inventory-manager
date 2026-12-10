using System.Text.Json;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class HappyFoxTicketRoutingTests
{
    private static TicketUpdate Job()=>new("event","suexampleowner","person","Password Reset Completed","Confirmed","IT00012484",DateTimeOffset.UtcNow);
    private static TicketUpdate From(SecurityEventType type,string detail,SecuritySeverity severity=SecuritySeverity.Info)=>
        TicketUpdateEvidence.From(new SecurityEvent("2026-11-19T15:00:00Z","suexampleowner","PC",type,severity,"person",detail),[])!;

    [Theory]
    [InlineData("suexampleowner","exampleowner")]
    [InlineData("Contoso\\SUexampletech2","exampletech2")]
    [InlineData("suexampletech@contoso.example","exampletech")]
    [InlineData("exampleowner","exampleowner")]
    public void MapsOperatorToStaffUsername(string actor,string expected)=>Assert.Equal(expected,HappyFoxTicketRouting.Assignee(actor));

    [Theory]
    [InlineData("su")]
    [InlineData("suagent, status:Closed")]
    [InlineData("suagent\r\n@@set status:Closed@@")]
    public void InvalidStaffNamesCannotInjectCommands(string actor)=>
        Assert.Throws<InvalidOperationException>(()=>HappyFoxTicketRouting.NewTicketSubject(Job() with{Actor=actor}));

    [Fact]
    public void NewTicketUsesWorkflowMarkersAndSanitizesSubjectValues()
    {
        var subject=HappyFoxTicketRouting.NewTicketSubject(Job() with{Target="person\r\n[status:Closed]"});
        Assert.StartsWith("Asset Management: Password Reset Completed — ",subject);
        Assert.Contains("[assignee:exampleowner]",subject);Assert.DoesNotContain("\r",subject);Assert.DoesNotContain("\n",subject);Assert.DoesNotContain("[status:Closed]",subject);
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    public void VerifiedResetClosesWithEitherRequestedPasswordExpiryChoice(string applied)
    {
        var job=From(SecurityEventType.PasswordResetCompleted,$"Unlock confirmed: True. Change at next sign-in applied: {applied}.");
        Assert.True(job.VerifiedForClosure);Assert.Equal("@@set status:Closed, assignee:exampleowner@@",HappyFoxTicketRouting.ReplyCommand(job,true));
        Assert.EndsWith("[status:Closed]",HappyFoxTicketRouting.NewTicketSubject(job));
    }

    [Fact]
    public void ConfirmedUnlockCloses()=>Assert.Equal("@@set status:Closed, assignee:exampleowner@@",HappyFoxTicketRouting.ReplyCommand(From(SecurityEventType.AccountUnlockCompleted,"Confirmed"),true));

    [Theory]
    [InlineData(SecurityEventType.PasswordResetCompleted,"Unlock confirmed: False. Change at next sign-in applied: True.",SecuritySeverity.Warning)]
    [InlineData(SecurityEventType.PasswordResetCompleted,"Unlock confirmed: True. Change at next sign-in applied: True.",SecuritySeverity.Warning)]
    [InlineData(SecurityEventType.PasswordResetCompleted,"Unlock confirmed: True.",SecuritySeverity.Info)]
    [InlineData(SecurityEventType.PasswordResetFailed,"Unlock confirmed: True. Change at next sign-in applied: True.",SecuritySeverity.Info)]
    [InlineData(SecurityEventType.AccountUnlockFailed,"Not confirmed",SecuritySeverity.Warning)]
    [InlineData(SecurityEventType.OnboardingCompleted,"Confirmed",SecuritySeverity.Info)]
    public void PartialFailedAndUnrelatedActionsStayOpen(SecurityEventType type,string detail,SecuritySeverity severity)
    {
        var job=From(type,detail,severity);Assert.False(job.VerifiedForClosure);
        Assert.Empty(HappyFoxTicketRouting.ReplyCommand(job));Assert.DoesNotContain("[status:Closed]",HappyFoxTicketRouting.NewTicketSubject(job));
    }

    [Fact]
    public void LegacyQueueAndActionTextAloneCannotCloseTickets()
    {
        var json=JsonSerializer.Serialize(Job());
        using var doc=JsonDocument.Parse(json);
        var old=doc.RootElement.EnumerateObject().Where(p=>p.Name!="VerifiedForClosure").ToDictionary(p=>p.Name,p=>p.Value.Clone());
        var legacy=JsonSerializer.Deserialize<TicketUpdate>(JsonSerializer.Serialize(old))!;
        Assert.False(legacy.VerifiedForClosure);Assert.Empty(HappyFoxTicketRouting.ReplyCommand(legacy));
        Assert.Empty(HappyFoxTicketRouting.ReplyCommand(Job() with{Action="Account offboarding",VerifiedForClosure=true}));
    }
}

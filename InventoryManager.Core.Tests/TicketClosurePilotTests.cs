using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class TicketClosurePilotTests
{
    private static TicketUpdate Job(string actor="suexampleowner")=>new("id",actor,"person","Device Transferred","Device was reassigned.","IT00012484",DateTimeOffset.UtcNow);
    private static TicketMail Mail(string subject="Ticket IT00012484")=>new("mail","store",subject,"Helpdesk","thread",DateTime.Now,"helpdesk@example.org");

    [Theory]
    [InlineData("suexampleowner",true)]
    [InlineData("Contoso\\SUEXAMPLEOWNER",true)]
    [InlineData("suexampleowner@contoso.example",true)]
    [InlineData("exampleowner",false)]
    [InlineData("suexampletech2",false)]
    [InlineData("suexampleowner2",false)]
    public void ExactPilotIdentityOnly(string actor,bool expected)=>Assert.Equal(expected,HappyFoxTicketRouting.IsClosePromptPilot(actor));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchedTicketUsesOperatorsChoice(bool yes)
    {
        var job=Job();var mail=Mail();var calls=0;
        var choice=await OutlookTicketUpdate.ReplyClosureDecisionAsync(job,mail,(j,m)=>{Assert.Same(job,j);Assert.Same(mail,m);calls++;return Task.FromResult(yes);});
        Assert.Equal(1,calls);Assert.Equal(yes,choice);
        Assert.Equal(yes?"@@set status:Closed, assignee:exampleowner@@":"",HappyFoxTicketRouting.ReplyCommand(job,choice));
    }

    [Fact]
    public async Task NoMatchWrongTicketAndMissingCallbackNeverOfferClosure()
    {
        Task<bool> Unexpected(TicketUpdate j,TicketMail m)=>throw new Exception("Must not prompt");
        Assert.False(await OutlookTicketUpdate.ReplyClosureDecisionAsync(Job(),null,Unexpected));
        Assert.False(await OutlookTicketUpdate.ReplyClosureDecisionAsync(Job(),Mail("Ticket IT00099999"),Unexpected));
        Assert.False(await OutlookTicketUpdate.ReplyClosureDecisionAsync(Job() with{Ticket=""},Mail(),Unexpected));
        Assert.False(await OutlookTicketUpdate.ReplyClosureDecisionAsync(Job(),Mail(),null));
    }

    [Theory]
    [InlineData("Password Reset Failed","Failed",false)]
    [InlineData("Password Reset Completed","Unlock not confirmed",false)]
    [InlineData("Account offboarding","Offboarding for person is not yet complete.",false)]
    [InlineData("Onboarding Failed","Incomplete",false)]
    [InlineData("Account offboarding","Offboarding for person has been successfully completed.",true)]
    public async Task FailedAndPartialActionsCannotRequestClosure(string action,string summary,bool expected)
    {
        var job=Job() with{Action=action,Summary=summary};var calls=0;
        var choice=await OutlookTicketUpdate.ReplyClosureDecisionAsync(job,Mail(),(_,_)=>{calls++;return Task.FromResult(true);});
        Assert.Equal(expected,choice);Assert.Equal(expected?1:0,calls);
        Assert.Equal(expected,HappyFoxTicketRouting.ReplyCommand(job,true).Length>0);
    }

    [Fact]
    public async Task ExplicitCommentClosureUsesOnlyLinkedHelpDeskNotificationAndDoesNotChangeAssignee()
    {
        var job = Job() with { Action = AssetTicketComment.Action, CloseRequested = true, AllowMissingTicketCreation = false };
        var mail = Mail() with { Sender = "Helpdesk <" + HappyFoxReply.HelpDesk + ">", ReplyAddress = HappyFoxReply.HelpDesk };
        var choice = await OutlookTicketUpdate.ReplyClosureDecisionAsync(job, mail, (_, _) => throw new Exception("Already approved in the composer"));
        Assert.True(choice);
        Assert.Equal("@@set status:Closed@@", HappyFoxTicketRouting.ReplyCommand(job, choice));
        Assert.Empty(HappyFoxTicketRouting.ReplyCommand(job with { CloseRequested = false }, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OutlookTicketUpdate.ReplyClosureDecisionAsync(job, mail with { Subject = "Ticket IT00099999" }, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OutlookTicketUpdate.ReplyClosureDecisionAsync(job with { Actor = "suexampletech2" }, mail, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OutlookTicketUpdate.ReplyClosureDecisionAsync(job with { CreateNew = true }, mail, null));
    }

    [Fact]
    public void PilotNoOverridesResetAutoCloseButDoesNotChangeNewTicketCreation()
    {
        var job=Job() with{Action="Password Reset Completed",VerifiedForClosure=true};
        Assert.Empty(HappyFoxTicketRouting.ReplyCommand(job,false));Assert.Empty(HappyFoxTicketRouting.ReplyCommand(job));
        Assert.EndsWith("[status:Closed]",HappyFoxTicketRouting.NewTicketSubject(job));
    }

    [Fact]
    public async Task OtherOperatorsNeverPromptAndKeepExistingAutomaticBehavior()
    {
        var job=Job("suexampletech2") with{Action="Account Unlock Completed",VerifiedForClosure=true};
        Assert.Null(await OutlookTicketUpdate.ReplyClosureDecisionAsync(job,Mail(),(_,_)=>throw new Exception("Must not prompt")));
        Assert.Equal("@@set status:Closed, assignee:exampletech2@@",HappyFoxTicketRouting.ReplyCommand(job,false));
        Assert.Empty(HappyFoxTicketRouting.ReplyCommand(Job("suexampletech2"),true));
    }
}

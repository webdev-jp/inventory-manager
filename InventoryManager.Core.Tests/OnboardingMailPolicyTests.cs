using InventoryManager.Core.Tickets;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Tests;
public class OnboardingMailPolicyTests
{
    [Theory]
    [InlineData("Needs administrator",true)]
    [InlineData("Running",false)]
    [InlineData("Waiting",false)]
    [InlineData("Completed",false)]
    public async Task BackgroundFailureUsesOwnerNotificationAndNeverRepliesToTicket(string state,bool notify)
    {
        var job=new InventoryManager.Core.Onboarding.OnboardingJob{
            Plan=new("IT00012709","Test","User","","","","","","newhire","contoso.example","OU=Staff","","",[],"",false,"Regular Staff",true,[]),
            AccountSid="S-1-5-21-1-2-3-4000"
        };
        var request=new InventoryManager.Core.Onboarding.OnboardingAutomationRequest(job.Id,Guid.NewGuid().ToString("N"),
            job.AccountSid,"sutech","PC",DateTimeOffset.UtcNow,"fingerprint");
        using var status=System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new{
            JobId=job.Id,request.RequestId,ExpectedSid=job.AccountSid,
            UserPrincipalName="newhire@contoso.example",State=state,
            Detail="The cloud permission is denied.",AtUtc=DateTimeOffset.UtcNow.ToString("o")
        }));
        var notice=OnboardingMailPolicy.BackgroundFailure(status.RootElement,request,job);
        Assert.Equal(notify,notice is not null);
        if(notice is not null){
            Assert.True(OnboardingMailPolicy.IsFailureNotice(notice));
            Assert.Equal(request.Machine,notice.Machine);
            Assert.Equal(request.Actor,notice.Actor);
            Assert.Null(await OutlookTicketUpdate.ResolveAsync(notice,()=>throw new Exception("Must not search ticket inbox")));
            Assert.Contains("permission is denied",OnboardingMailPolicy.FailureBody(notice));
            Assert.Equal("exampleowner@contoso.example",OnboardingMailPolicy.FailureRecipient);
        }
    }
    [Fact]
    public async Task FailureNeverSearchesOrRepliesToTicket()
    {
        var e=new SecurityEvent("2026-11-23T16:00:00Z","suvelardom","PC",SecurityEventType.OnboardingFailed,SecuritySeverity.Warning,"reyesr","Queued onboarding incomplete: Access denied; queued job 22222222222242228222222222222222; ticket IT00012709.");
        var job=TicketUpdateEvidence.From(e,[e])!;
        Assert.True(OnboardingMailPolicy.IsFailureNotice(job));Assert.Equal("exampleowner@contoso.example",OnboardingMailPolicy.FailureRecipient);
        Assert.Null(await OutlookTicketUpdate.ResolveAsync(job,()=>throw new Exception("Failure must not search ticket inbox")));
        Assert.Contains("Access denied",OnboardingMailPolicy.FailureBody(job));
        Assert.DoesNotContain("[assignee:",OnboardingMailPolicy.FailureSubject(job));
    }
    [Fact]
    public async Task LegacyFailureCannotSend()
    {
        var legacy=new TicketUpdate("old","suvelardom","reyesr","Onboarding Failed","Incomplete","IT00012709",DateTimeOffset.UtcNow,"Pending");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.ResolveAsync(legacy,()=>throw new Exception("No search permitted")));
    }
    [Fact]
    public void OneFailedJobSendsOnlyOneOwnerNotification()
    {
        var dir=Path.Combine(Path.GetTempPath(),"onboard-notices-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try{
            var store=new TicketUpdateStore(Path.Combine(dir,"notices.json"));
            var first=new TicketUpdate("one","suvelardom","reyesr",OnboardingMailPolicy.FailureAction,"Incomplete","IT00012709",DateTimeOffset.UtcNow,"Pending",EpisodeKey:"onboarding-failure:job");
            store.Add(first);store.Begin(first,"draft");store.Submitted(first.Id,"sender@example.org");store.Add(first with{Id="retry",At=first.At.AddMinutes(1)});
            Assert.Equal("Cancelled",store.Load().Single(r=>r.Id=="retry").State);Assert.Single(store.Load().Where(r=>r.State=="Submitted"));
        }finally{Directory.Delete(dir,true);}
    }
    [Fact]
    public void OnboardingDeltaSyncDoesNotGenerateExtraTicketUpdate()
    {
        var e=new SecurityEvent("2026-11-23T16:12:00Z","suvelardom","PC",SecurityEventType.DeltaSyncStarted,SecuritySeverity.Info,"SYNC-SERVER","Task ticket: IT00012709; [Onboarding job: 22222222222242228222222222222222] Started.");
        Assert.Null(TicketUpdateEvidence.From(e,[]));
    }
}

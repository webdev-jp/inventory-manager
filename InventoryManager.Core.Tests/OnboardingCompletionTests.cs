using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class OnboardingCompletionTests : IDisposable
{
    private readonly string _folder=Directory.CreateTempSubdirectory("onboarding-completion-").FullName;
    private string InventoryPath=>Path.Combine(_folder,"inventory.json");
    private OnboardingJobStore Store=>new(InventoryPath);
    private OnboardingJob Job()
    {
        var job=new OnboardingJob {Plan=new("IT00012709","Test","User","","","","","","newhire","contoso.example","OU=Staff","","",[],"",false,"Regular Staff",true,[]),
            AccountSid="S-1-5-21-1-2-3-4000"};
        foreach(var name in new[]{"AD account","Inventory","AD profile","Group: ExampleStaff"})
            job.Steps[name]=new("Verified","confirmed",DateTimeOffset.UtcNow);
        foreach(var name in new[]{"Cloud usage location","Microsoft 365 license","All Staff membership"})
            job.Steps[name]=new("Pending","waiting",DateTimeOffset.UtcNow);
        job.Steps["Email request"]=new("Not required","",DateTimeOffset.UtcNow);
        Store.Save(job);
        return job;
    }
    private JsonDocument Status(OnboardingJob job,OnboardingAutomationRequest request,string? sid=null)
    {
        var userId=Guid.NewGuid().ToString();
        return JsonDocument.Parse(JsonSerializer.Serialize(new{
            JobId=job.Id,request.RequestId,ExpectedSid=job.AccountSid,UserPrincipalName="newhire@contoso.example",State="Completed",
            Cloud=new{ExpectedSid=sid??job.AccountSid,UserPrincipalName="newhire@contoso.example",UserId=userId,UsageLocation="US",
                UsageVerified=true,LicenseVerified=true,NoLicenseRequired=false,Product="STANDARDPACK",SkuId=Guid.NewGuid().ToString()},
            Membership=new{RunId=Guid.NewGuid().ToString("N"),UserPrincipalName="newhire@contoso.example",CloudUserId=userId,
                DistributionSmtp=CloudMembershipResultEvaluator.DistributionSmtp,Status="Verified",MembershipVerified=true,
                RecipientGuid=Guid.NewGuid().ToString(),GroupGuid=Guid.NewGuid().ToString(),Outcome="AlreadyMember",WriteAttempted=false,
                VerifiedAtUtc=DateTimeOffset.UtcNow}
        }));
    }

    [Fact]
    public void BackgroundCompletionPersistsSuccessAndCreatesOneTicketAcrossRepeatedPolls()
    {
        var job=Job();var request=OnboardingAutomation.Submit(Store,job,"sutech");
        using var status=Status(job,request);
        var audit=new SecurityEventLog(Path.Combine(_folder,"audit.jsonl"));
        Assert.True(OnboardingAutomation.ApplyStatus(Store,job,request,status.RootElement));
        Assert.True(OnboardingCompletion.TryComplete(Store,job,InventoryPath,"sutech",audit));
        Assert.True(Store.Get(job.Id).Complete);
        Assert.True(Store.Get(job.Id).CompletionRecorded);
        Assert.True(OnboardingCompletion.TryComplete(Store,Store.Get(job.Id),InventoryPath,"sutech",audit));
        var queue=new TicketUpdateStore(Path.Combine(_folder,"ticket-updates.json"));
        Assert.Equal("Onboarding Completed",Assert.Single(queue.Load()).Action);
        var completed=Assert.Single(audit.ReadAll().Where(e=>e.Event.Type==SecurityEventType.OnboardingCompleted));
        Assert.Null(TicketUpdateEvidence.From(completed.Event,[completed.Event]));
    }

    [Fact]
    public void ExchangeHandoffSavesLicenseProgressButCannotCompleteOrSendSuccessTicket()
    {
        var job=Job();var request=OnboardingAutomation.Submit(Store,job,"sutech");
        using var completed=Status(job,request);
        var handoff=System.Text.Json.Nodes.JsonNode.Parse(completed.RootElement.GetRawText())!;
        handoff["State"]="Awaiting Exchange";handoff["Membership"]=null;
        using var status=JsonDocument.Parse(handoff.ToJsonString());
        Assert.False(OnboardingAutomation.ApplyStatus(Store,job,request,status.RootElement));
        Assert.Equal("Verified",Store.Get(job.Id).Steps["Cloud usage location"].State);
        Assert.Equal("Verified",Store.Get(job.Id).Steps["Microsoft 365 license"].State);
        Assert.Equal("Pending",Store.Get(job.Id).Steps["All Staff membership"].State);
        Assert.False(OnboardingCompletion.TryComplete(Store,job,InventoryPath,"sutech",NullSecurityAudit.Instance));
        Assert.False(File.Exists(Path.Combine(_folder,"ticket-updates.json")));
    }

    [Fact]
    public void FailedLocalStepPreventsCompletionAndTicketReplyUntilItIsResolved()
    {
        var job=Job();job.Steps["Group: ExampleStaff"]=new("Failed","not confirmed",DateTimeOffset.UtcNow);Store.Save(job);
        var request=OnboardingAutomation.Submit(Store,job,"sutech");
        using var status=Status(job,request);
        OnboardingAutomation.ApplyStatus(Store,job,request,status.RootElement);
        Assert.False(OnboardingCompletion.TryComplete(Store,job,InventoryPath,"sutech",NullSecurityAudit.Instance));
        Assert.False(File.Exists(Path.Combine(_folder,"ticket-updates.json")));
        Store.Step(job,"Group: ExampleStaff","Verified","confirmed");
        Assert.True(OnboardingCompletion.TryComplete(Store,job,InventoryPath,"sutech",NullSecurityAudit.Instance));
    }

    [Fact]
    public void AnotherCloudAccountCannotMarkTheJobOrQueueASuccess()
    {
        var job=Job();var request=OnboardingAutomation.Submit(Store,job,"sutech");
        using var status=Status(job,request,"S-1-5-21-9-9-9-9999");
        Assert.Throws<InvalidDataException>(()=>OnboardingAutomation.ApplyStatus(Store,job,request,status.RootElement));
        Assert.Equal("Pending",Store.Get(job.Id).Steps["Cloud usage location"].State);
        Assert.False(File.Exists(Path.Combine(_folder,"ticket-updates.json")));
    }

    [Fact]
    public void RecoveringAfterTicketWasQueuedDoesNotProduceAnotherTicket()
    {
        var job=Job();var request=OnboardingAutomation.Submit(Store,job,"sutech");
        using var status=Status(job,request);
        OnboardingAutomation.ApplyStatus(Store,job,request,status.RootElement);
        OnboardingCompletion.TryComplete(Store,job,InventoryPath,"sutech",NullSecurityAudit.Instance);
        job.CompletionRecorded=false;Store.Save(job);
        OnboardingCompletion.TryComplete(Store,Store.Get(job.Id),InventoryPath,"sutech",NullSecurityAudit.Instance);
        Assert.Single(new TicketUpdateStore(Path.Combine(_folder,"ticket-updates.json")).Load());
    }

    [Theory]
    [InlineData(RestrictedInventoryAction.DeleteItem,false)]
    [InlineData(RestrictedInventoryAction.CheckAd,false)]
    [InlineData(RestrictedInventoryAction.AdSyncExclusion,false)]
    [InlineData(RestrictedInventoryAction.MarkServer,false)]
    [InlineData(RestrictedInventoryAction.ClearAssignment,true)]
    public void BasicViewShowsStandardOptionsAndCanRestoreFullOwnerOptions(RestrictedInventoryAction action,bool visible)
    {
        Assert.Equal(visible,InventoryActionPolicy.CanExecute("suexampleowner",action,basicView:true));
        Assert.True(InventoryActionPolicy.CanExecute("suexampleowner",action));
    }

    public void Dispose()=>Directory.Delete(_folder,true);
}

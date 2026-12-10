using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public sealed class OnboardingAutomationTests : IDisposable
{
    private readonly string _folder=Directory.CreateTempSubdirectory("onboarding-automation-").FullName;
    private string InventoryPath=>Path.Combine(_folder,"inventory.json");
    private OnboardingJobStore Store=>new(InventoryPath);
    private OnboardingJob Job()
    {
        var job=new OnboardingJob {
            Plan=new("IT00012709","Test","User","","","","","","newhire","contoso.example","OU=Staff","","",[],"",false,"Regular Staff",true,[]),
            AccountSid="S-1-5-21-1-2-3-4000"
        };
        Store.Save(job);
        return job;
    }

    [Fact]
    public void ReopeningAnUnchangedJobReusesRequestAndQueueIgnoresAutomationFiles()
    {
        var job=Job();
        var request=OnboardingAutomation.Submit(Store,job,"sutech");
        File.WriteAllText(Path.Combine(Store.Root,job.Id+".automation.status.json"),"{}");
        Assert.Equal(request,OnboardingAutomation.Submit(Store,job,"sutech"));
        Assert.Equal(job.Id,Assert.Single(Store.All()).Id);
        job.Plan=job.Plan with {NoCloudLicenseRequired=true};
        Assert.NotEqual(request.RequestId,OnboardingAutomation.Submit(Store,job,"sutech").RequestId);
    }

    [Theory]
    [InlineData("ExpectedSid","S-1-5-21-1-2-3-9999")]
    [InlineData("UserPrincipalName","someoneelse@contoso.example")]
    [InlineData("RequestId","another-request")]
    public void ServerReplyForAnotherIdentityCannotCompleteOnboarding(string field,string value)
    {
        var job=Job();
        var request=OnboardingAutomation.Submit(Store,job,"sutech");
        var data=new Dictionary<string,string>{
            ["JobId"]=job.Id,["RequestId"]=request.RequestId,["ExpectedSid"]=job.AccountSid,
            ["UserPrincipalName"]="newhire@contoso.example"
        };
        using(var valid=JsonDocument.Parse(JsonSerializer.Serialize(data)))
            OnboardingAutomation.ValidateStatus(valid.RootElement,request,job);
        data[field]=value;
        using var invalid=JsonDocument.Parse(JsonSerializer.Serialize(data));
        Assert.Throws<InvalidDataException>(()=>OnboardingAutomation.ValidateStatus(invalid.RootElement,request,job));
    }

    [Fact]
    public void LostSharedLogConnectionKeepsDurableLocalProgress()
    {
        var blocked=Path.Combine(_folder,"blocked");
        File.WriteAllText(blocked,"destination unavailable");
        var log=new OnboardingRunLog(Path.Combine(blocked,"inventory.json"),"offline-test","sutech");
        try
        {
            log.Write("License","Verified","License was verified before the shared connection failed.");
            Assert.Contains("License was verified",File.ReadAllText(log.LogPath));
            Assert.NotEqual(log.Folder,log.SharedFolder);
            log.FlushShared();
        }
        finally {Directory.Delete(log.Folder,true);}
    }

    [Fact]
    public void SharedAuditReaderAllowsRequiredWriterAndHashChainStaysValid()
    {
        var path=Path.Combine(_folder,"audit.jsonl");
        var ledger=new SecurityEventLog(path);
        ledger.RecordRequired(SecurityEventType.OnboardingStarted,SecuritySeverity.Info,"sutech","newhire","start");
        using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            ledger.RecordRequired(SecurityEventType.OnboardingCompleted,SecuritySeverity.Info,"sutech","newhire","done");
        Assert.Equal(2,ledger.ReadAll().Count);
        Assert.True(ledger.Verify().IsIntact);
    }

    public void Dispose()=>Directory.Delete(_folder,true);
}

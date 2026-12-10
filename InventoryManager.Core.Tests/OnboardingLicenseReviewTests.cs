using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Tests;
public class OnboardingLicenseReviewTests:IDisposable
{
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"license-review-"+Guid.NewGuid().ToString("N"));
    private readonly OnboardingJobStore _store;
    private readonly OnboardingJob _job;
    private string StatePath=>Path.Combine(_store.Root,_job.Id+".cloudstate");
    public OnboardingLicenseReviewTests()
    {
        Directory.CreateDirectory(_folder);_store=new(Path.Combine(_folder,"inventory.json"));
        _job=new(){Plan=new("IT00012709","Test","User","","","","","","newhire","contoso.example","OU=Staff","","",[],"",false,"Regular Staff",true,[]){NoCloudLicenseRequired=true},AccountSid="SID-TEST"};
        _job.Steps["AD account"]=new("Verified","Existing account",DateTimeOffset.UtcNow);
        _job.Steps["All Staff membership"]=new("Pending","Not attempted",DateTimeOffset.UtcNow);_store.Save(_job);
    }
    private void State(string sid="SID-TEST")=>File.WriteAllText(StatePath,JsonSerializer.Serialize(new{ExpectedSid=sid,UserPrincipalName="newhire@contoso.example",NoLicenseRequired=true,Product="",SkuId="",UserId=Guid.NewGuid()}));
    [Fact]
    public void LicenseReviewArchivesNoLicenseChoiceAndPreservesExistingAccount()
    {
        State();using var lease=_store.Acquire(_job.Id);
        OnboardingLicenseReview.RequireSelection(_store,_job,new SecurityEventLog(Path.Combine(_folder,"audit")),"suexampleowner");
        var saved=_store.Get(_job.Id);Assert.False(saved.Plan.NoCloudLicenseRequired);Assert.Equal("Pending",saved.Steps["Microsoft 365 license"].State);
        Assert.Equal("Verified",saved.Steps["AD account"].State);Assert.Equal("SID-TEST",saved.AccountSid);Assert.False(File.Exists(StatePath));Assert.Single(Directory.GetFiles(_store.Root,"*.before-license-review-*"));
    }
    [Fact]
    public void DifferentSavedAccountCannotBeOverwritten()
    {
        State("OTHER-SID");
        Assert.Throws<InvalidOperationException>(()=>OnboardingLicenseReview.RequireSelection(_store,_job,new SecurityEventLog(Path.Combine(_folder,"audit")),"actor"));
        Assert.True(_store.Get(_job.Id).Plan.NoCloudLicenseRequired);Assert.True(File.Exists(StatePath));
    }
    public void Dispose()=>Directory.Delete(_folder,true);
}

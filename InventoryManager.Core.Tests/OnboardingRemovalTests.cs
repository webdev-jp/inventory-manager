using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class OnboardingRemovalTests:IDisposable
{
    private readonly string _folder=Directory.CreateTempSubdirectory("onboarding-removal-").FullName;
    private string InventoryPath=>Path.Combine(_folder,"inventory.json");
    private OnboardingJobStore Store=>new(InventoryPath);
    private OnboardingJob Seed()
    {
        File.WriteAllText(InventoryPath,"[{\"Id\":1,\"DeviceName\":\"EXISTING\",\"Username\":\"workinguser\",\"Status\":\"Current\"}]");
        var plan=new OnboardingPlan("12451","Working","User","Title","Office","Title","Department","Contoso","workinguser",
            "contoso.example","OU=Staff","","",[],"",false,"Regular Staff",true,[]);
        var job=Store.Create(plan,"sutech");job.AccountSid="S-1-5-21-1-2-3-4000";Store.Save(job);
        OnboardingAutomation.Submit(Store,job,"sutech");return job;
    }
    [Fact]
    public void RemovalClearsQueueAndRequestWithoutChangingInventoryOrAllowingRestart()
    {
        var job=Seed();var inventory=File.ReadAllText(InventoryPath);
        Store.Remove(job.Id,"sutech");
        Assert.Empty(Store.All());Assert.True(Store.IsRemoved(job.Id));
        Assert.False(File.Exists(Path.Combine(Store.Root,job.Id+".automation.request.json")));
        Assert.True(File.Exists(Path.Combine(Store.Root,"Removed",job.Id,job.Id+".json")));
        Assert.Equal(inventory,File.ReadAllText(InventoryPath));
        Assert.Throws<IOException>(()=>Store.Save(job));Assert.Throws<IOException>(()=>Store.Get(job.Id));
        Assert.Throws<IOException>(()=>OnboardingAutomation.Submit(Store,job,"sutech"));
        Assert.Equal("sutech",Assert.Single(Store.Removed()).RemovedBy);
    }
    [Fact]
    public void WorkerInProgressPreventsDeletionAndLeavesWorkRequestIntact()
    {
        var job=Seed();
        using var worker=new FileStream(Path.Combine(Store.Root,job.Id+".automation.request.json.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        Assert.Throws<IOException>(()=>Store.Remove(job.Id,"sutech"));
        Assert.False(Store.IsRemoved(job.Id));Assert.Single(Store.All());
        Assert.True(File.Exists(Path.Combine(Store.Root,job.Id+".automation.request.json")));
    }
    [Fact]
    public void InteractiveAttemptInProgressPreventsDeletion()
    {
        var job=Seed();using var interactive=Store.Acquire(job.Id);
        Assert.Throws<IOException>(()=>Store.Remove(job.Id,"sutech"));
        Assert.Single(Store.All());Assert.False(Store.IsRemoved(job.Id));
    }
    [Fact]
    public void DeletesOnlyUnsentEmailsForTheSelectedJob()
    {
        var job=Seed();var queue=new TicketUpdateStore(Path.Combine(_folder,"ticket-updates.json"));
        var episode="onboarding:"+job.Id;
        File.WriteAllText(Path.Combine(_folder,"ticket-updates.json"),System.Text.Json.JsonSerializer.Serialize(new TicketUpdate[]{
            new("pending","sutech","workinguser","Onboarding Completed","Done","IT00012451",DateTimeOffset.UtcNow,"Pending",EpisodeKey:episode),
            new("submitted","sutech","workinguser","Onboarding Completed","Done","IT00012451",DateTimeOffset.UtcNow,"Submitted",EpisodeKey:episode),
            new("unrelated","sutech","other","Password reset","Done","IT00012452",DateTimeOffset.UtcNow,"Pending")}));
        Store.Remove(job.Id,"sutech");
        Assert.Equal("Cancelled",queue.Load().Single(j=>j.Id=="pending").State);
        Assert.Equal("Submitted",queue.Load().Single(j=>j.Id=="submitted").State);
        Assert.Equal("Pending",queue.Load().Single(j=>j.Id=="unrelated").State);
    }
    [Fact]
    public void StaleRootJobFileDoesNotRestoreDeletedEntry()
    {
        var job=Seed();var original=File.ReadAllText(Path.Combine(Store.Root,job.Id+".json"));
        Store.Remove(job.Id,"sutech");
        File.WriteAllText(Path.Combine(Store.Root,job.Id+".json"),original);
        Assert.Empty(Store.All());Assert.Throws<IOException>(()=>Store.Get(job.Id));
    }
    [Fact]
    public void LinkedPendingNewHireFormIsDismissedWithoutChangingCompletedForms()
    {
        var job=Seed();var id=Guid.NewGuid().ToString("N");job.EmailRequestId=id;Store.Save(job);
        var pending=new NewHireRequestDraft(id,"mail-1","New hire","hr@example.org",DateTime.UtcNow,DateTime.UtcNow,"Pending","Working User","","","","","",new Dictionary<string,string>());
        var completed=pending with{Id=Guid.NewGuid().ToString("N"),MessageKey="mail-2",EmployeeName="Another User",Status="Completed"};
        var path=Path.Combine(_folder,"new-hire-requests.json");
        File.WriteAllText(path,System.Text.Json.JsonSerializer.Serialize(new[]{pending,completed}));
        Store.Remove(job.Id,"sutech");
        var requests=new NewHireRequestQueueStore(path).GetAll();
        Assert.Equal("Dismissed",requests.Single(r=>r.Id==id).Status);
        Assert.Equal("Completed",requests.Single(r=>r.Id==completed.Id).Status);
    }
    public void Dispose()=>Directory.Delete(_folder,true);
}

using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;
namespace InventoryManager.Core.Tests;
public class StandaloneDeviceRepairTests:IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("standalone-repair-").FullName;
    private InventoryStore Seed(string status="DisabledDevices")
    {
        var store=new InventoryStore(Path.Combine(root,"inventory.json"));
        store.Items.Add(new InventoryItem{Id=1,DeviceName="REPAIR-PC",Status=status,Username="person",FirstName="Person",Description="Keep description",ADComputerDisabled="Computer object disabled in AD"});
        store.Items[0]["AssetDetails"]="{\"Other\":\"preserved\"}";store.Save();return store;
    }
    [Fact]public void BlankCompletionCommentLeavesRepairOpen()
    {
        var store=Seed();using(TicketRequirement.Begin("IT00012846"))store.StartDeviceRepair(store.Items[0].Clone(),"IT00012846","Screen","Replace screen","tech");
        var order=DeviceRepairs.Current(store.Items[0])!;
        Assert.Throws<ArgumentException>(()=>store.FinishDeviceRepair(store.Items[0].Clone(),order.Id,"tech","  "));
        store.Load();Assert.Equal("Limbo",store.Items[0].Status);Assert.Null(DeviceRepairs.Current(store.Items[0])!.ClosedAt);
    }
    [Theory][InlineData("suexampleowner")][InlineData("suexampletech3")]
    public void ReviewedRepairCompletionClosesTicketForAnyTechnician(string actor)
    {
        var job=new TicketUpdate("repair-test",actor,"PC","Repair completed","Repairs performed","IT00012846",DateTimeOffset.UtcNow,VerifiedForClosure:true);
        Assert.Contains("status:Closed",HappyFoxTicketRouting.ReplyCommand(job));
        Assert.Equal("",HappyFoxTicketRouting.ReplyCommand(job with{VerifiedForClosure=false}));
    }
    [Theory][InlineData("DisabledDevices")][InlineData("Current")][InlineData("Servers")]
    public void RepairRoundTripPreservesDeviceAndAccountWithoutLoaner(string status)
    {
        var store=Seed(status);var expected=store.Items[0].Clone();var reference=TicketRequirement.NewRequest();
        using(TicketRequirement.Begin(reference))store.StartDeviceRepair(expected,reference,"Damaged screen","Replace screen","tech");
        var item=store.Items[0];var order=DeviceRepairs.Current(item)!;
        Assert.Equal("Limbo",item.Status);Assert.Null(LoanerAssignment.Get(item));Assert.Equal(status,order.PreviousStatus);
        Assert.Equal("person",item.Username);Assert.Equal("Keep description",item.Description);Assert.Contains("disabled",item.ADComputerDisabled);Assert.Contains("preserved",item["AssetDetails"]);
        var opening=Assert.Single(DeviceRepairs.TicketUpdates(item));Assert.True(opening.CreateNew);Assert.Equal("Pending",opening.State);
        Assert.Throws<InvalidOperationException>(()=>store.StartDeviceRepair(expected,reference,"Again","Again","tech"));
        item=store.Items[0];store.FinishDeviceRepair(item.Clone(),order.Id,"tech","Screen repaired");
        Assert.Equal("DisabledDevices",store.Items[0].Status);Assert.NotNull(DeviceRepairs.Current(store.Items[0])!.ClosedAt);Assert.Equal("person",store.Items[0].Username);
        var jobs=DeviceRepairs.TicketUpdates(store.Items[0]).ToArray();Assert.Equal(2,jobs.Length);Assert.Single(jobs.Where(j=>j.CreateNew));Assert.Equal("WaitingForTicket",jobs[1].State);Assert.False(jobs[1].AllowMissingTicketCreation);Assert.True(jobs[1].VerifiedForClosure);Assert.Contains("Screen repaired",jobs[1].Summary);Assert.Contains("status:Closed",HappyFoxTicketRouting.ReplyCommand(jobs[1]));
        store.LinkDeviceRepairTicket(store.Items[0].Clone(),order.Id,"12846","tech");
        jobs=DeviceRepairs.TicketUpdates(store.Items[0]).ToArray();Assert.All(jobs,j=>Assert.Equal("IT00012846",j.Ticket));Assert.All(jobs,j=>Assert.False(j.CreateNew));
    }
    [Fact]public void AdRefreshDoesNotRemoveDisabledDeviceFromRepair()
    {
        var store=Seed();var refNo="IT00012846";using(TicketRequirement.Begin(refNo))store.StartDeviceRepair(store.Items[0].Clone(),refNo,"Battery","Replace battery","tech");
        var item=store.Items[0];AdUserMatchCheckService.Run([item],[new AdUserMatchInfo("person","Person","Test",true)],[new AdComputerMatchInfo(item.DeviceName,"CN=REPAIR-PC,OU=Disabled,DC=test",false)],"OU=Disabled,DC=test");
        Assert.Equal("Limbo",item.Status);Assert.NotEmpty(item.ADComputerDisabled);
    }
    [Fact]public void LinkingGeneratedTicketReleasesHeldCompletionWithoutResendingOpening()
    {
        var store=Seed();var reference=TicketRequirement.NewRequest();using(TicketRequirement.Begin(reference))store.StartDeviceRepair(store.Items[0].Clone(),reference,"Screen","Replace screen","tech");
        var order=DeviceRepairs.Current(store.Items[0])!;var queue=new TicketUpdateStore(Path.Combine(root,"updates.json"));
        var first=DeviceRepairs.TicketUpdates(store.Items[0]).Single();queue.Add(first);queue.Begin(first,"draft");queue.Submitted(first.Id,"tech@example.org");
        store.FinishDeviceRepair(store.Items[0].Clone(),order.Id,"tech","Done");foreach(var job in DeviceRepairs.TicketUpdates(store.Items[0]))queue.Add(job);
        Assert.Single(queue.Load().Where(j=>j.State=="WaitingForTicket"));
        store.LinkDeviceRepairTicket(store.Items[0].Clone(),order.Id,"12846","tech");foreach(var job in DeviceRepairs.TicketUpdates(store.Items[0]))queue.Add(job);
        Assert.Equal("Submitted",queue.Load().Single(j=>j.Id==first.Id).State);var completion=queue.Load().Single(j=>j.Id!=first.Id);Assert.Equal("Pending",completion.State);Assert.Equal("IT00012846",completion.Ticket);Assert.False(completion.CreateNew);
    }
    [Fact]public void LinkingBeforeInitialSubmissionConvertsThePendingRequestIntoAReply()
    {
        var store=Seed();var reference=TicketRequirement.NewRequest();using(TicketRequirement.Begin(reference))store.StartDeviceRepair(store.Items[0].Clone(),reference,"Screen","Replace screen","tech");
        var queue=new TicketUpdateStore(Path.Combine(root,"updates.json"));var before=DeviceRepairs.TicketUpdates(store.Items[0]).Single();queue.Add(before);
        store.LinkDeviceRepairTicket(store.Items[0].Clone(),DeviceRepairs.Current(store.Items[0])!.Id,"12846","tech");queue.Add(DeviceRepairs.TicketUpdates(store.Items[0]).Single());
        var after=queue.Load().Single();Assert.Equal("IT00012846",after.Ticket);Assert.False(after.CreateNew);Assert.Throws<InvalidOperationException>(()=>queue.Begin(before,"stale-draft"));
    }    public void Dispose()=>Directory.Delete(root,true);
}

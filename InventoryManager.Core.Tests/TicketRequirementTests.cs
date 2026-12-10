using System.Text.Json;
using InventoryManager.Core.Accessories;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class TicketRequirementTests : IDisposable
{
    [Fact]
    public async Task FirstFormChoiceSurvivesWorkerAndFollowupWithoutAnotherPrompt()
    {
        var choice="";var prompts=0;
        using var configured=TicketRequirement.TestConfiguration(()=>{prompts++;return "99999";},()=>choice,value=>choice=value);
        Assert.Equal("IT00012451",TicketRequirement.ConfirmChoice("12451"));
        await Task.Run(()=>{using var step=TicketRequirement.Begin();Assert.Equal("IT00012451",TicketRequirement.Require());});
        Assert.Equal("IT00012451",TicketRequirement.Require());Assert.Equal(0,prompts);
        choice="";Assert.Equal("IT00099999",TicketRequirement.Require());Assert.Equal(1,prompts);
    }
    [Fact]
    public void CreateTicketChoiceKeepsOneRequestIdentityAcrossSteps()
    {
        var choice="";using var configured=TicketRequirement.TestConfiguration(()=>throw new Exception("Unexpected second prompt"),()=>choice,value=>choice=value);
        var request=TicketRequirement.NewRequest();TicketRequirement.ConfirmChoice(request);
        using(TicketRequirement.Begin())Assert.Equal(request,TicketRequirement.Require());
        Assert.Equal(request,TicketRequirement.Require());
        using(TicketRequirement.Begin("123"))Assert.Equal("IT00000123",TicketRequirement.Require());
        Assert.Equal(request,TicketRequirement.Require());
    }
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"required-ticket-"+Guid.NewGuid().ToString("N"));
    [Theory]
    [InlineData("")][InlineData("Forgot password")][InlineData("N/A")]
    public void BlankOrFreeTextDoesNotMeetRequiredTicketChoice(string value)
    {
        using var policy=TicketRequirement.TestConfiguration(()=>value);
        Assert.Throws<TicketRequiredException>(()=>TicketRequirement.Require());
    }
    [Fact]
    public void MissingChoiceBlocksInventorySaveBeforeCreatingAnyFile()
    {
        using var policy=TicketRequirement.TestConfiguration(()=>"");
        var path=Path.Combine(_folder,"inventory.json");var store=new InventoryStore(path);store.Items.Add(new(){Id=1,DeviceName="PC",Status="Current"});
        Assert.Throws<TicketRequiredException>(()=>store.Save());Assert.False(File.Exists(path));
    }
    [Fact]
    public void MissingChoiceBlocksAccessorySaveButNotReadOnlyLoading()
    {
        using var policy=TicketRequirement.TestConfiguration(()=>"");
        var path=Path.Combine(_folder,"accessories.json");var store=new AccessoryStore(path);Assert.Empty(store.Load().Items);
        var draft=new AccessoryItem("id",0,"Tablets","TAG","Model","Serial","","","","","",false);
        Assert.Throws<TicketRequiredException>(()=>store.Save(draft,"agent"));Assert.False(File.Exists(path));
    }
    [Fact]
    public async Task OperationKeepsItsTicketAcrossAsyncWorkAndRestoresOuterChoice()
    {
        var header="12452";using var policy=TicketRequirement.TestConfiguration(()=>header);
        using(TicketRequirement.Begin("12451")){header="12453";Assert.Equal("IT00012451",await Task.Run(()=>TicketRequirement.Require()));}
        Assert.Equal("IT00012453",TicketRequirement.Require());
    }
    [Fact]
    public void ExplicitCreateChoiceIsPendingAndInternalReferenceIsNotEmailed()
    {
        var reference=TicketRequirement.NewRequest();using var policy=TicketRequirement.TestConfiguration(()=>"");
        using var scope=TicketRequirement.Begin(reference);Assert.Equal(reference,TicketRequirement.Require());
        var e=new SecurityEvent(DateTimeOffset.UtcNow.ToString("o"),"agent","PC",SecurityEventType.TicketActionReported,SecuritySeverity.Info,"person",JsonSerializer.Serialize(new TicketActionPayload("Task","Action completed.",reference)));
        var update=TicketUpdateEvidence.From(e,[])!;Assert.True(update.CreateNew);Assert.Empty(update.Ticket);Assert.Equal("Pending",update.State);
        Assert.DoesNotContain(reference,TicketUpdateEvidence.Body(update));
    }
    [Fact]
    public void UnattributedOutcomeWaitsForAChoiceInsteadOfSilentlyCreatingTicket()
    {
        var e=new SecurityEvent(DateTimeOffset.UtcNow.ToString("o"),"agent","PC",SecurityEventType.AccountUnlockCompleted,SecuritySeverity.Info,"person","Unlock confirmed.");
        var update=TicketUpdateEvidence.From(e,[])!;Assert.False(update.CreateNew);Assert.Equal("WaitingForTicket",update.State);
    }
    [Fact]
    public void LockOnlyCleanupDoesNotPromptForAnotherTicket()
    {
        var path=Path.Combine(_folder,"inventory.json");Directory.CreateDirectory(_folder);var store=new InventoryStore(path);
        store.Items.Add(new(){Id=1,DeviceName="PC",Status="Current"});store.Save();
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
        store.Items[0].EditLockedBy="agent";store.Items[0].EditLockedAtUtc=DateTime.UtcNow.ToString("o");
        Assert.Equal(InventorySaveResult.Success,store.Save());
    }
    [Fact]
    public void RoutineDeviceDetailsSaveWithoutATicketButAssigneeAndStatusStillRequireOne()
    {
        var path=Path.Combine(_folder,"inventory.json");Directory.CreateDirectory(_folder);
        var store=new InventoryStore(path);
        store.Items.Add(new(){Id=1,DeviceName="PC",Status="Current",Username="jdoe",FirstName="Jane",LastName="Doe"});store.Save();
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
        store.Items[0].Description="Updated description";
        store.Items[0]["Model"]="Updated model";
        Assert.Equal(InventorySaveResult.Success,store.Save());
        Assert.Contains(store.LastSaveFieldChanges,c=>c.FieldKey=="Description");
        store.Items[0].Username="asmith";
        Assert.Throws<TicketRequiredException>(()=>store.Save());
        store.Items[0].Username="jdoe";store.Items[0].Status="DisabledDevices";
        Assert.Throws<TicketRequiredException>(()=>store.Save());
    }
    [Fact]
    public void RoutineAuditMirrorsDoNotPromptAndDoNotReuseAnUnrelatedTicket()
    {
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
        using var outer=TicketRequirement.Begin("12451");
        using(TicketRequirement.BeginRoutineInventoryAudit())
        {
            Assert.Empty(TicketRequirement.Current);
            Assert.Empty(TicketRequirement.Require());
        }
        Assert.Equal("IT00012451",TicketRequirement.Require());
    }
    public void Dispose(){if(Directory.Exists(_folder))Directory.Delete(_folder,true);}
    [Fact]
    public void AdSyncSavesAutomaticStatusAndNameChangesWithoutPromptAndPreservesAuditDiffs()
    {
        Directory.CreateDirectory(_folder);var path=Path.Combine(_folder,"ad-sync.json");var store=new InventoryStore(path);
        var item=new InventoryItem{Id=1,DeviceName="PC",Status="Current",Username="jdoe",FirstName="Old",LastName="Name"};item["Domain"]="CONTOSO";store.Items.Add(item);store.Save();
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException("Unexpected sync prompt"));
        const string disabled="OU=Disabled Computers,OU=Domain Computers,DC=example,DC=local";
        using(TicketRequirement.BeginAdReconciliation())
        {
            var result=Ad.AdUserMatchCheckService.Run(store.Items,[new("jdoe","Jane","Doe",true)],[new("PC","CN=PC,OU=Laptop,OU=Domain Computers,DC=example,DC=local",false)],disabled);
            Assert.Equal(1,result.AutoMovedCount);Assert.NotEmpty(result.Changes);
            Assert.Equal(InventorySaveResult.Success,store.Save());
            Assert.Contains(store.LastSaveFieldChanges,c=>c.FieldKey=="Status");
            Assert.Contains(store.LastSaveFieldChanges,c=>c.FieldKey=="FirstName");
            Assert.True(TicketRequirement.IsAdReconciliation);Assert.Empty(TicketRequirement.Current);
        }
        var loaded=new InventoryStore(path);loaded.Load();Assert.Equal("DisabledDevices",loaded.Items.Single().Status);Assert.Equal("Jane",loaded.Items.Single().FirstName);
        Assert.False(TicketRequirement.IsAdReconciliation);
        store.Items.Single().Status="Current";Assert.Throws<TicketRequiredException>(()=>store.Save());
    }
    [Fact]
    public async Task AdSyncScopeRestoresTicketAndDoesNotExemptConcurrentManualTasks()
    {
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
        var sync=Task.Run(async()=>{using var scope=TicketRequirement.BeginAdReconciliation();await Task.Yield();Assert.Empty(TicketRequirement.Require());Assert.True(TicketRequirement.IsAdReconciliation);});
        var manual=Task.Run(()=>Assert.Throws<TicketRequiredException>(()=>TicketRequirement.Require()));
        await Task.WhenAll(sync,manual);Assert.False(TicketRequirement.IsAdReconciliation);
        using var ticket=TicketRequirement.Begin("12451");
        using(TicketRequirement.BeginAdReconciliation())
        {
            using(TicketRequirement.BeginAdReconciliation())Assert.Empty(TicketRequirement.Current);
            Assert.True(TicketRequirement.IsAdReconciliation);
        }
        Assert.Equal("IT00012451",TicketRequirement.Require());Assert.False(TicketRequirement.IsRoutineInventoryAudit);
    }
}

using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class DeviceImportPreparationTests
{
    [Fact]
    public void DisabledDeviceImportDisablesAndVerifiesTheComputer()
    {
        var ad=new FakeAdService();ad.Computers["PC"]=new("PC","CN=PC,OU=Laptops",true,"");
        var row=new InventoryItem{DeviceName="PC",Status="DisabledDevices"};
        DeviceImportPreparation.Prepare(ad,row);
        Assert.False(ad.Computers["PC"].Enabled);Assert.Equal("Computer object disabled in AD",row.ADComputerDisabled);
        Assert.Equal(("PC",false),Assert.Single(ad.SetComputerEnabledCalls));
    }
    [Fact]
    public void MissingComputerOrAnUnconfirmedDisableFailsInsteadOfClaimingDisabled()
    {
        var ad=new FakeAdService();var row=new InventoryItem{DeviceName="PC",Status="DisabledDevices"};
        Assert.Throws<InvalidOperationException>(()=>DeviceImportPreparation.Prepare(ad,row));
        ad.Computers["PC"]=new("PC","CN=PC,OU=Laptops",true,"");
        ad.SetComputerEnabledOverride=(_,_)=>{};
        Assert.Throws<InvalidOperationException>(()=>DeviceImportPreparation.Prepare(ad,row));
        Assert.Empty(row.ADComputerDisabled);
    }
    [Fact]
    public void ActiveInventoryImportDoesNotChangeAdAndAlreadyDisabledNeedsNoWrite()
    {
        var ad=new FakeAdService();ad.Computers["PC"]=new("PC","CN=PC,OU=Laptops",false,"");
        DeviceImportPreparation.Prepare(ad,new(){DeviceName="PC",Status="Current"});
        DeviceImportPreparation.Prepare(ad,new(){DeviceName="PC",Status="DisabledDevices"});
        Assert.Empty(ad.SetComputerEnabledCalls);
    }
    [Fact]
    public async Task DeviceImportSavesWithoutTicketAndRestoresNormalRequirements()
    {
        var folder=Path.Combine(Path.GetTempPath(),"device-import-test-"+Guid.NewGuid().ToString("N"));
        try
        {
            using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
            Directory.CreateDirectory(folder);
            var store=new InventoryStore(Path.Combine(folder,"inventory.json"));
            using(TicketRequirement.BeginDeviceImport())
            {
                Assert.Empty(await Task.Run(()=>TicketRequirement.Require()));Assert.Empty(TicketRequirement.Current);
                store.Items.Add(new(){Id=1,DeviceName="PC",Status="Current"});
                Assert.Equal(InventorySaveResult.Success,store.Save());
            }
            Assert.Throws<TicketRequiredException>(()=>TicketRequirement.Require());
        }
        finally{if(Directory.Exists(folder))Directory.Delete(folder,true);}
    }
    [Fact]
    public void LapsAuditsNeverCreateTicketEmails()
    {
        foreach(var type in new[]{SecurityEventType.LapsPasswordReadRequested,SecurityEventType.LapsPasswordReadCompleted,SecurityEventType.LapsPasswordReadFailed})
        {
            var e=new SecurityEvent(DateTime.UtcNow.ToString("o"),"agent","PC",type,SecuritySeverity.Info,"DEVICE","Secret excluded.");
            Assert.Null(TicketUpdateEvidence.From(e,[]));
        }
        Assert.DoesNotContain("example-secret",new LapsPasswordResult{Password="example-secret"}.ToString());
    }
}


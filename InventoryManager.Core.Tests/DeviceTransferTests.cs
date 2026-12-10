using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class DeviceTransferTests
{
    [Theory]
    [InlineData("suexampletech2")]
    [InlineData("suexampletech")]
    [InlineData("suexampletech4")]
    [InlineData("suexampletech3")]
    public void StandaloneAssignmentClearIsAvailableToTechniciansAndPreservesPerson(string actor)
    {
        var rows=Rows();
        Assert.True(DeviceAssignment.Clear(actor,rows,rows[0]));
        Assert.Empty(rows[0].Username);
        Assert.Contains(rows,r=>r.Username=="oldperson"&&InventoryManager.Core.InventorySchema.IsNoDevice(r.DeviceName));
    }
    [Theory]
    [InlineData("Current",true)]
    [InlineData("ITStock",true)]
    [InlineData("DisabledDevices",true)]
    [InlineData("Limbo",false)]
    [InlineData("Servers",false)]
    public void AssignmentPickerOnlyOffersAvailableDeviceStatuses(string status,bool expected)
    {
        var device=new InventoryItem{Id=1,DeviceName="LAPTOP",Status=status,Description="Repair completed"};
        Assert.Equal(expected,DeviceTransfer.IsAvailableForAssignment(device));
    }

    [Theory]
    [InlineData("Username","someone")]
    [InlineData("FirstName","Someone")]
    [InlineData("LastName","Person")]
    [InlineData("DeviceUse","Shared / generic")]
    [InlineData("DeviceName","No PC")]
    public void AssignmentPickerRejectsAssignedSharedAndPlaceholderRecords(string field,string value)
    {
        var device=new InventoryItem{Id=1,DeviceName="LAPTOP",Status="ITStock"};
        device[field]=value;
        Assert.False(DeviceTransfer.IsAvailableForAssignment(device));
    }

    [Fact]
    public void AssigningAvailableLaptopPreservesExistingDeviceAndActivatesInventoryRecord()
    {
        var device=new InventoryItem{Id=1,DeviceName="NEW-LAPTOP",Status="DisabledDevices"};
        var existing=new InventoryItem{Id=2,DeviceName="EXISTING",Username="newperson",Status="Current"};
        var rows=new List<InventoryItem>{device,existing};
        DeviceTransfer.Apply(rows,device.Clone(),Recipient(),"agent","12451");
        Assert.Equal("newperson",device.Username);
        Assert.Equal("Current",device.Status);
        Assert.Equal("newperson",existing.Username);
        Assert.Equal(2,rows.Count);
    }
    private static AdUserInfo Recipient(bool enabled=true)=>new("newperson","CN=New,DC=test","New","Person",enabled,null,"","","");
    private static List<InventoryItem> Rows()=>[new(){Id=1,DeviceName="PC1",Status="Current",Username="oldperson",FirstName="Old",LastName="Person",Description="Old Person***"}];

    [Fact]
    public void TransferPreservesFormerPersonAndHardwareAndDoesNotCopyFormerPhone()
    {
        var rows=Rows();rows[0]["SerialNumber"]="SERIAL";rows[0]["CellPhone"]="OLD-PHONE";
        DeviceTransfer.Apply(rows,rows[0].Clone(),Recipient(),"agent","12451");
        Assert.Equal("newperson",rows[0].Username);Assert.Equal("SERIAL",rows[0]["SerialNumber"]);Assert.Empty(rows[0]["CellPhone"]);
        var old=Assert.Single(rows.Where(r=>r.Username=="oldperson"));
        Assert.Equal(InventorySchema.PeopleOnlyStatus,old.Status);Assert.Equal("OLD-PHONE",old["CellPhone"]);
        Assert.Equal("IT00012451",Assert.Single(InventoryTicketLinks.Get(rows[0])).Ticket);
    }
    [Fact]
    public void RecipientsExistingDeviceStaysAssigned()
    {
        var rows=Rows();var other=new InventoryItem{Id=2,DeviceName="OTHER",Status="Current",Username="newperson"};other["CellPhone"]="NEW-PHONE";rows.Add(other);
        DeviceTransfer.Apply(rows,rows[0].Clone(),Recipient(),"agent","12451");
        Assert.Equal("newperson",other.Username);Assert.Equal("NEW-PHONE",rows[0]["CellPhone"]);
    }
    [Fact]
    public void StaleAssignmentAndDisabledRecipientAreRejected()
    {
        var rows=Rows();var expected=rows[0].Clone();rows[0].Username="changed";
        Assert.Throws<InvalidOperationException>(()=>DeviceTransfer.Apply(rows,expected,Recipient(),"agent","12451"));
        Assert.Throws<InvalidOperationException>(()=>DeviceTransfer.Apply(rows,rows[0].Clone(),Recipient(false),"agent","12451"));
        Assert.Single(rows);
    }
    [Fact]
    public void SharedAndLoanedDevicesCannotBeTransferred()
    {
        var rows=Rows();rows.Add(new InventoryItem{Id=2,DeviceName="LOANER",Status="Current"});
        LoanerAssignment.Assign(rows,1,2,"oldperson","agent","12451");
        Assert.Throws<InvalidOperationException>(()=>DeviceTransfer.Apply(rows,rows[1].Clone(),Recipient(),"agent","12451"));
    }
    [Fact]
    public void ReservedTransferSavesNewPeopleRowAndPreservesOtherSessionsChanges()
    {
        var folder=Path.Combine(Path.GetTempPath(),"device-transfer-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try{
            var path=Path.Combine(folder,"inventory.json");var store=new InventoryStore(path);store.Items.AddRange(Rows());Assert.Equal(InventorySaveResult.Success,store.Save());
            var expected=store.Items[0].Clone();var claim=store.ReserveDeviceTransfer(expected,"agent","newperson");
            var other=new InventoryStore(path);other.Load();other.Items.Add(new InventoryItem{Id=2,DeviceName="UNRELATED",Status="ITStock"});Assert.Equal(InventorySaveResult.Success,other.Save());
            store.CommitDeviceTransfer(expected,Recipient(),"agent","12451",claim);
            store.Load();Assert.Equal("newperson",store.Items.Single(i=>i.Id==1).Username);
            Assert.Contains(store.Items,i=>i.DeviceName=="UNRELATED");Assert.Contains(store.Items,i=>i.Username=="oldperson"&&i.Status==InventorySchema.PeopleOnlyStatus);
            Assert.All(store.Items,i=>Assert.True(string.IsNullOrWhiteSpace(i.EditLockedBy)));
        }finally{Directory.Delete(folder,true);}
    }
}

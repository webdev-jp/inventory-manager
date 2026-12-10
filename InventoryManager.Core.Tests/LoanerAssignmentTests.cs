using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class LoanerAssignmentTests : IDisposable
{
    [Theory]
    [InlineData("suexampletech2")]
    [InlineData("suexampletech")]
    [InlineData("suexampletech3")]
    public void NonOwnerCannotCancelLoanerAndLeavesInventoryUntouched(string actor)
    {
        var store=Seed();store.AssignLoaner(1,2,"person","suadmin","12451");
        var link=LoanerAssignment.Get(store.Items[0])!;
        var expected=store.Items.Where(i=>LoanerAssignment.Get(i) is not null).Select(i=>i.Clone()).ToArray();
        var before=File.ReadAllText(_file);
        Assert.Throws<UnauthorizedAccessException>(()=>store.CancelLoaner(expected,link.SessionId,"person",actor,"12451","Test"));
        Assert.Equal(before,File.ReadAllText(_file));
    }
    [Fact]
    public void CancellationAfterRenameRetainsOriginalUserAndClearsOnlyTemporaryAssignment()
    {
        var store=Seed();store.AssignLoaner(1,2,"person","suadmin","12451");
        var original=store.Items.Single(i=>i.Id==1);original.DeviceName="RENAMED";
        var link=LoanerAssignment.Get(original)!;
        var expected=store.Items.Where(i=>LoanerAssignment.Get(i)?.SessionId==link.SessionId).Select(i=>i.Clone()).ToArray();
        LoanerAssignment.Cancel(store.Items,expected,link.SessionId,"person","suexampleowner","12451","Original renamed");
        Assert.Equal("RENAMED",original.DeviceName);Assert.Equal("Current",original.Status);Assert.Equal("person",original.Username);
        var loaner=store.Items.Single(i=>i.Id==2);Assert.Empty(loaner.Username);Assert.Equal("SERIAL",loaner["SerialNumber"]);
        Assert.Equal("Current",loaner.Status);Assert.Empty(loaner.ADComputerDisabled);
        Assert.All(new[]{original,loaner},i=>{Assert.Null(LoanerAssignment.Get(i));Assert.Contains("CancelledLoaners",i["AssetDetails"]);});
        Assert.Equal("other",store.Items.Single(i=>i.Id==3).Username);
    }

    [Fact]
    public void CancellationWithMissingOriginalKeepsThePersonInPeople()
    {
        var store=Seed();store.AssignLoaner(1,2,"person","suadmin","12451");
        store.Items.RemoveAll(i=>i.Id==1);
        var loaner=store.Items.Single(i=>i.Id==2);var link=LoanerAssignment.Get(loaner)!;
        LoanerAssignment.Cancel(store.Items,[loaner.Clone()],link.SessionId,"person","suexampleowner","12451","Original record missing");
        Assert.Empty(loaner.Username);Assert.Null(LoanerAssignment.Get(loaner));
        var person=Assert.Single(store.Items.Where(i=>i.Username=="person"));
        Assert.Equal(InventorySchema.PeopleOnlyStatus,person.Status);Assert.Equal("555",person["CellPhone"]);
    }

    [Fact]
    public void ChangedLoanerCannotBeCancelledUsingAnEarlierReview()
    {
        var store=Seed();store.AssignLoaner(1,2,"person","suadmin","12451");
        var link=LoanerAssignment.Get(store.Items[0])!;
        var expected=store.Items.Where(i=>LoanerAssignment.Get(i) is not null).Select(i=>i.Clone()).ToArray();
        store.Items.Single(i=>i.Id==2).Username="someoneelse";
        Assert.Throws<InvalidOperationException>(()=>LoanerAssignment.Cancel(store.Items,expected,link.SessionId,"person","suexampleowner","12451","Test"));
        Assert.Equal("someoneelse",store.Items.Single(i=>i.Id==2).Username);
        Assert.NotNull(LoanerAssignment.Get(store.Items[0]));
    }

    [Fact]
    public void CancellationIsPersistedWithoutDeletingDeviceRecords()
    {
        var store=Seed();store.AssignLoaner(1,2,"person","suadmin","12451");
        var link=LoanerAssignment.Get(store.Items[0])!;
        var expected=store.Items.Where(i=>LoanerAssignment.Get(i) is not null).Select(i=>i.Clone()).ToArray();
        store.CancelLoaner(expected,link.SessionId,"person","suexampleowner","12451","Cancel arrangement");
        store.Load();Assert.Equal(3,store.Items.Count);
        Assert.All(store.Items,i=>Assert.Null(LoanerAssignment.Get(i)));
        Assert.Equal("person",store.Items.Single(i=>i.Id==1).Username);
    }
    private readonly string _file=Path.Combine(Path.GetTempPath(),"loaners-"+Guid.NewGuid().ToString("N")+".json");
    private InventoryStore Seed()
    {
        var s=new InventoryStore(_file);
        var original=new InventoryItem {Id=1,DeviceName="ORIGINAL",Status="Current",Username="person",FirstName="First",LastName="Last",Description="Assignee"};
        original["CellPhone"]="555";original["DeviceModel"]="Phone";original["StaffType"]="Intern";original["Model"]="Original model";
        original["AssetDetails"]="{\"Tag\":\"preserved\"}";
        var loaner=new InventoryItem {Id=2,DeviceName="LOANER",Status="Current",Description="Pool device"};loaner["Model"]="Loaner model";loaner["SerialNumber"]="SERIAL";
        s.Items.AddRange([original,loaner,new InventoryItem {Id=3,DeviceName="OTHER",Status="Current",Username="other",FirstName="Other"}]);
        Assert.Equal(InventorySaveResult.Success,s.Save());return s;
    }
    [Fact] public void IssueAndReturnRoundTripPreservesOriginalPersonAndBothHardwareRecords()
    {
        var s=Seed();s.AssignLoaner(1,2,"person","suadmin","T-1");
        var fresh=new InventoryStore(_file);fresh.Load();
        var original=fresh.Items.Single(i=>i.Id==1);var loaner=fresh.Items.Single(i=>i.Id==2);
        Assert.Equal("Limbo",original.Status);Assert.Equal("person",original.Username);
        Assert.Equal("person",loaner.Username);Assert.Equal("555",loaner["CellPhone"]);
        Assert.Equal("SERIAL",loaner["SerialNumber"]);Assert.Equal("Loaner model",loaner["Model"]);
        Assert.Contains("preserved",original["AssetDetails"]);
        var person=PeopleView.Build(fresh.Items).Single(p=>p.Username=="person");
        Assert.Equal(2,person.Devices.Count);Assert.Contains(person.Devices,d=>d.StatusLabel.Contains("loaner",StringComparison.OrdinalIgnoreCase));
        var session=LoanerAssignment.Get(loaner)!.SessionId;
        fresh.ReturnLoaner(2,session,"suadmin");
        original=fresh.Items.Single(i=>i.Id==1);loaner=fresh.Items.Single(i=>i.Id==2);
        Assert.Equal("Current",original.Status);Assert.Equal("person",original.Username);Assert.Equal("555",original["CellPhone"]);
        Assert.Empty(loaner.Username);Assert.Empty(loaner.FirstName);Assert.Empty(loaner["CellPhone"]);Assert.Empty(loaner["DeviceModel"]);Assert.Empty(loaner["StaffType"]);
        Assert.Equal("Disabled per ticket # T-1",loaner.Description);Assert.Equal("DisabledDevices",loaner.Status);Assert.Equal("Loaner model",loaner["Model"]);Assert.Equal("SERIAL",loaner["SerialNumber"]);
        Assert.Null(LoanerAssignment.Get(original));Assert.Null(LoanerAssignment.Get(loaner));
    }
    [Theory]
    [InlineData("DisabledDevices")][InlineData("Servers")][InlineData("assigned")][InlineData("locked")]
    public void UnavailableLoanerChangesNeitherDevice(string reason)
    {
        var s=Seed();var loaner=s.Items.Single(i=>i.Id==2);
        if(reason is "DisabledDevices" or "Servers")loaner.Status=reason;
        if(reason=="assigned")loaner.Username="someone";
        if(reason=="locked"){loaner.EditLockedBy="otheradmin";loaner.EditLockedAtUtc=DateTime.UtcNow.ToString("o");}
        s.Save();var before=File.ReadAllText(_file);
        Assert.Throws<InvalidOperationException>(()=>s.AssignLoaner(1,2,"person","suadmin","T-1"));
        Assert.Equal(before,File.ReadAllText(_file));
    }
    [Fact] public async Task ConcurrentIssueCannotAssignSameLoanerTwice()
    {
        Seed();var a=new InventoryStore(_file);var b=new InventoryStore(_file);
        var results=await Task.WhenAll(Task.Run(()=>Record.Exception(()=>a.AssignLoaner(1,2,"person","admin1","T1"))),Task.Run(()=>Record.Exception(()=>b.AssignLoaner(3,2,"other","admin2","T2"))));
        Assert.Single(results.Where(e=>e is null));var read=new InventoryStore(_file);read.Load();
        Assert.Equal(2,read.Items.Count(i=>LoanerAssignment.Get(i) is not null));
    }
    [Theory][InlineData("clear")][InlineData("delete")][InlineData("move")]
    public void OrdinarySaveCannotBreakActivePair(string action)
    {
        var s=Seed();s.AssignLoaner(1,2,"person","suadmin","T-1");var before=File.ReadAllText(_file);
        var row=s.Items.Single(i=>i.Id==2);
        if(action=="clear")row.Username="";if(action=="move")row.Status="DisabledDevices";if(action=="delete")s.Items.Remove(row);
        Assert.Throws<InvalidOperationException>(()=>s.Save());Assert.Equal(before,File.ReadAllText(_file));
    }
    [Fact] public void StaleReturnAndChangedOwnerDoNotOverwriteAssignments()
    {
        var s=Seed();s.AssignLoaner(1,2,"person","suadmin","T-1");
        Assert.Throws<InvalidOperationException>(()=>s.ReturnLoaner(1,"old-session","suadmin"));
        var items=s.Items.Select(i=>i.Clone()).ToList();var link=LoanerAssignment.Get(items[0])!;
        items.Single(i=>i.Id==2).Username="changed";
        Assert.Throws<InvalidOperationException>(()=>LoanerAssignment.Return(items,1,link.SessionId,"suadmin"));
        Assert.Equal("changed",items.Single(i=>i.Id==2).Username);
    }
    [Fact] public void OtherSessionsChangesAndParkedMetadataSurvive()
    {
        var s=Seed();var stale=new InventoryStore(_file);stale.Load();
        s.AssignLoaner(1,2,"person","suadmin","T-1");
        stale.Items.Single(i=>i.Id==3)["Model"]="Other updated";Assert.Equal(InventorySaveResult.Success,stale.Save());
        Assert.NotNull(LoanerAssignment.Get(stale.Items.Single(i=>i.Id==1)));
        Assert.Contains("preserved",stale.Items.Single(i=>i.Id==1)["AssetDetails"]);
        s.ReturnLoaner(1,LoanerAssignment.Get(stale.Items.Single(i=>i.Id==1))!.SessionId,"suadmin");
        Assert.Equal("Other updated",s.Items.Single(i=>i.Id==3)["Model"]);
    }
    [Fact] public void StaleSessionCannotClearNewLoanerAndPeopleHasBothDevices()
    {
        var s=Seed();var stale=new InventoryStore(_file);stale.Load();
        s.AssignLoaner(1,2,"person","suadmin","T-1");
        stale.Items.Single(i=>i.Id==1).Username="";
        Assert.Throws<InvalidOperationException>(()=>stale.Save());
        var current=new InventoryStore(_file);current.Load();
        Assert.Equal("person",current.Items.Single(i=>i.Id==1).Username);
        Assert.Equal(2,current.Items.Count(i=>LoanerAssignment.Get(i) is not null));
    }
    [Fact] public void InStockLoanerReturnsDisabledAndCannotBeReturnedTwice()
    {
        var s=Seed();s.Items.Single(i=>i.Id==2).Status="ITStock";s.Save();
        s.AssignLoaner(1,2,"person","suadmin","T-1");var session=LoanerAssignment.Get(s.Items[0])!.SessionId;
        s.ReturnLoaner(1,session,"suadmin");Assert.Equal("DisabledDevices",s.Items.Single(i=>i.Id==2).Status);
        Assert.Throws<InvalidOperationException>(()=>s.ReturnLoaner(1,session,"suadmin"));
    }
    private static FakeAdService DisabledAd()
    {
        var ad=new FakeAdService();ad.Computers["LOANER"]=new("LOANER","CN=LOANER,OU=Disabled,DC=test",false,"Disabled per T0");return ad;
    }
    private InventoryStore DisabledInventory()
    {
        var s=Seed();var row=s.Items.Single(i=>i.Id==2);row.Status="DisabledDevices";row.ADComputerDisabled="Disabled";row.Description="Disabled per T0";s.Save();return s;
    }
    [Fact] public void DisabledLoanerIsEnabledForLoanAndDisabledAgainOnReturn()
    {
        var s=DisabledInventory();var ad=DisabledAd();var claim=s.ReserveLoaner(1,2,"person","suadmin","T1");
        Assert.All(s.Items.Where(i=>i.Id is 1 or 2),i=>Assert.Equal(claim,i.EditLockedBy));
        var reserved=s.Items.Single(i=>i.Id==2).Clone();
        var assignedAt=DateTimeOffset.Parse("2026-12-02T18:05:06Z");
        var description=LoanerAssignment.AssignmentDescription("person",assignedAt);
        LoanerActivation.EnableAndVerify(ad,reserved,"OU=Disabled,DC=test","OU=Laptops,DC=test",description);
        s.CommitReservedLoaner(1,2,"person","suadmin","T1",claim,assignedAt:assignedAt);
        Assert.Equal("Loaner being assigned to user person, 12/02/2026 1:05:06 PM",s.Items.Single(i=>i.Id==2).Description);
        Assert.Equal(s.Items.Single(i=>i.Id==2).Description,ad.Computers["LOANER"].Description);
        var loaner=s.Items.Single(i=>i.Id==2);Assert.Empty(loaner.ADComputerDisabled);Assert.Equal("Current",loaner.Status);Assert.Empty(loaner.EditLockedBy);
        Assert.True(ad.Computers["LOANER"].Enabled);Assert.Single(ad.MoveComputerCalls);
        var session=LoanerAssignment.Get(loaner)!.SessionId;
        var returnClaim=s.ReserveLoanerReturn(2,session,"suadmin");
        LoanerReturn.DisableAndVerify(ad,s.Items.Single(i=>i.Id==2),"OU=Disabled,DC=test","T1");
        s.CommitReservedLoanerReturn(2,session,"suadmin",returnClaim);
        Assert.Equal("DisabledDevices",s.Items.Single(i=>i.Id==2).Status);Assert.Empty(s.Items.Single(i=>i.Id==2).Username);
        Assert.False(ad.Computers["LOANER"].Enabled);Assert.Equal("Current",s.Items.Single(i=>i.Id==1).Status);Assert.Equal("person",s.Items.Single(i=>i.Id==1).Username);
    }
    [Theory][InlineData("denied")][InlineData("unconfirmed")][InlineData("move-denied")][InlineData("missing")]
    public void FailedActivationDoesNotAssignDeviceAndReservationCanBeReleased(string failure)
    {
        var s=DisabledInventory();var ad=DisabledAd();
        if(failure=="denied")ad.SetComputerEnabledOverride=(_,_)=>throw new UnauthorizedAccessException("Denied");
        if(failure=="unconfirmed")ad.SetComputerEnabledOverride=(_,_)=>{};
        if(failure=="move-denied")ad.MoveComputerOverride=(_,_)=>throw new UnauthorizedAccessException("Move denied");
        if(failure=="missing")ad.Computers.Clear();
        var claim=s.ReserveLoaner(1,2,"person","suadmin","T1");
        try {Assert.ThrowsAny<Exception>(()=>LoanerActivation.EnableAndVerify(ad,s.Items.Single(i=>i.Id==2),"OU=Disabled,DC=test","OU=Laptops,DC=test"));}
        finally{s.ReleaseLoanerReservation(claim);}
        Assert.Equal("Current",s.Items.Single(i=>i.Id==1).Status);Assert.Equal("DisabledDevices",s.Items.Single(i=>i.Id==2).Status);
        Assert.Empty(s.Items.Single(i=>i.Id==2).Username);Assert.All(s.Items,i=>Assert.Empty(i.EditLockedBy));
        Assert.All(s.Items,i=>Assert.Null(LoanerAssignment.Get(i)));
    }
    [Fact] public void OtherOperatorCannotReserveOrCommitAReservedLoaner()
    {
        var s=DisabledInventory();var claim=s.ReserveLoaner(1,2,"person","suadmin","T1");var other=new InventoryStore(_file);
        Assert.Throws<InvalidOperationException>(()=>other.ReserveLoaner(3,2,"other","admin2","T2"));
        Assert.Throws<InvalidOperationException>(()=>other.CommitReservedLoaner(1,2,"person","admin2","T2",claim));
        s.ReleaseLoanerReservation(claim);Assert.True(LoanerAssignment.Available(s.Items.Single(i=>i.Id==2),true));
    }
    [Fact] public void ReturnReservationProtectsBothDevicesUntilVerifiedCommit()
    {
        var s=Seed();s.AssignLoaner(1,2,"person","suadmin","T-1");var session=LoanerAssignment.Get(s.Items.Single(i=>i.Id==1))!.SessionId;
        var claim=s.ReserveLoanerReturn(2,session,"suadmin");var other=new InventoryStore(_file);
        Assert.Throws<InvalidOperationException>(()=>other.ReserveLoanerReturn(2,session,"another-admin"));
        Assert.Throws<InvalidOperationException>(()=>s.CommitReservedLoanerReturn(2,session,"another-admin",claim));
        Assert.All(s.Items.Where(i=>i.Id is 1 or 2),i=>Assert.Equal(claim,i.EditLockedBy));
        s.ReleaseLoanerReservation(claim);Assert.All(s.Items,i=>Assert.Empty(i.EditLockedBy));
        Assert.Equal("Limbo",s.Items.Single(i=>i.Id==1).Status);Assert.Equal("person",s.Items.Single(i=>i.Id==2).Username);
    }
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "person")]
    public void DisabledDeviceReturnsToServiceWithItsCurrentAssignmentOrSharedUse(bool shared, string username)
    {
        var inventory = DisabledInventory();
        var existing = inventory.Items.Single(row => row.Id == 2);
        existing.Username = username;
        existing["DeviceUse"] = shared ? "Shared / generic" : "";
        existing.Description = shared ? "Front desk workstation" : "Assigned workstation";
        inventory.Save();
        var expected = inventory.Items.Single(row => row.Id == 2).Clone();
        var ad = DisabledAd();
        var claim = inventory.ReserveDisabledDeviceRestore(expected, "suadmin");

        LoanerActivation.EnableAndVerify(ad, expected, "OU=Disabled,DC=test", "OU=Desktop,DC=test", moveBeforeEnable: true);
        inventory.CommitDisabledDeviceRestore(expected, "suadmin", claim);

        var restored = inventory.Items.Single(row => row.Id == 2);
        Assert.Equal("Current", restored.Status);
        Assert.Equal(username, restored.Username);
        Assert.Equal(shared, restored.IsSharedGeneric);
        Assert.Equal(expected.Description, restored.Description);
        Assert.Empty(restored.ADComputerDisabled);
        Assert.Empty(restored.EditLockedBy);
        Assert.True(ad.Computers["LOANER"].Enabled);
        Assert.EndsWith(",OU=Desktop,DC=test", ad.Computers["LOANER"].DistinguishedName);
    }

    [Fact]
    public void DeniedAdMoveLeavesDeviceDisabledAndAllowsARetry()
    {
        var inventory = DisabledInventory();
        var expected = inventory.Items.Single(row => row.Id == 2).Clone();
        var ad = DisabledAd();
        ad.MoveComputerOverride = (_, _) => throw new UnauthorizedAccessException("Move denied");
        var claim = inventory.ReserveDisabledDeviceRestore(expected, "suadmin");
        var secondSession = new InventoryStore(_file);
        Assert.Throws<InvalidOperationException>(() => secondSession.ReserveDisabledDeviceRestore(expected, "suother"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            LoanerActivation.EnableAndVerify(ad, expected, "OU=Disabled,DC=test", "OU=Desktop,DC=test", moveBeforeEnable: true));
        inventory.ReleaseLoanerReservation(claim);
        Assert.False(ad.Computers["LOANER"].Enabled);
        Assert.Equal("DisabledDevices", inventory.Items.Single(row => row.Id == 2).Status);
        Assert.Empty(inventory.Items.Single(row => row.Id == 2).EditLockedBy);

        ad.MoveComputerOverride = null;
        var retriedClaim = inventory.ReserveDisabledDeviceRestore(expected, "suadmin");
        LoanerActivation.EnableAndVerify(ad, expected, "OU=Disabled,DC=test", "OU=Desktop,DC=test", moveBeforeEnable: true);
        inventory.CommitDisabledDeviceRestore(expected, "suadmin", retriedClaim);
        Assert.Equal("Current", inventory.Items.Single(row => row.Id == 2).Status);
    }

    public void Dispose(){foreach(var path in new[]{_file,_file+".tmp",_file+".lock"})if(File.Exists(path))File.Delete(path);}
}

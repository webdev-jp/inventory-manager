using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class InventoryTicketLinksTests : IDisposable
{
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"ticket-link-tests-"+Guid.NewGuid().ToString("N"));
    private string Inventory=>Path.Combine(_folder,"inventory.json");
    private string Queue=>Path.Combine(_folder,"email.json");
    private InventoryStore Seed(bool loan=false,string ticket="T-1")
    {
        Directory.CreateDirectory(_folder);var store=new InventoryStore(Inventory);
        store.Items.Add(new InventoryItem{Id=1,DeviceName="ORIGINAL",Status="Current",Username="person",FirstName="John",LastName="Doe"});
        store.Items[0]["AssetDetails"]="{\"Tag\":\"retain-this\"}";
        store.Items.Add(new InventoryItem{Id=2,DeviceName="LOANER",Status="Current"});
        Assert.Equal(InventorySaveResult.Success,store.Save());
        if(loan)store.AssignLoaner(1,2,"person","agent",ticket);
        return store;
    }
    private static LoanerTicketEmail Job(string id)=>new(id,"T-1","John Doe","person","ORIGINAL","LOANER","agent","Agent Name",DateTimeOffset.Now);
    private static TicketMail Mail()=>new("mail","store","Ticket T-1","Support","thread",DateTime.Now);

    [Fact]
    public void OrdinaryRecordLinkPreservesAssignmentAndMetadataAndIsNotDuplicated()
    {
        var store=Seed();store.LinkRecordTicket(1,"ORIGINAL","person",null,"IT000123","agent");
        store.LinkRecordTicket(1,"ORIGINAL","person",null,"it000123","agent");
        var row=store.Items.Single(i=>i.Id==1);
        Assert.Single(InventoryTicketLinks.Get(row));Assert.Contains("retain-this",row["AssetDetails"]);
        Assert.Equal("person",row.Username);Assert.Equal("Current",row.Status);
    }

    [Fact]
    public void LinkingLoanerUpdatesBothPrimaryTicketsAndKeepsHistoryAfterReturn()
    {
        var store=Seed(true);var session=LoanerAssignment.Get(store.Items[0])!.SessionId;
        store.LinkRecordTicket(2,"LOANER","person",session,"T-2","agent");
        Assert.All(store.Items,row=>Assert.Equal("T-2",LoanerAssignment.Get(row)!.Ticket));
        Assert.All(store.Items,row=>Assert.Equal(2,InventoryTicketLinks.Get(row).Count));
        store.ReturnLoaner(1,session,"agent");
        Assert.Equal("person",store.Items[0].Username);Assert.Equal("Current",store.Items[0].Status);
        Assert.Empty(store.Items[1].Username);Assert.All(store.Items,row=>Assert.Contains("T-2",InventoryTicketLinks.Display(row)));
    }

    [Fact]
    public void OldFreeTextLoanReferenceCanBeReplacedWithARealTicket()
    {
        var store=Seed(true,"Repair request 123");var session=LoanerAssignment.Get(store.Items[0])!.SessionId;
        store.LinkRecordTicket(1,"ORIGINAL","person",session,"IT000123","agent");
        Assert.All(store.Items,row=>Assert.Equal("IT00000123",LoanerAssignment.Get(row)!.Ticket));
    }

    [Fact]
    public void StaleRecordOrSessionCannotLinkAnotherAssignment()
    {
        var store=Seed(true);var before=File.ReadAllText(Inventory);
        Assert.Throws<InvalidOperationException>(()=>store.LinkRecordTicket(1,"ORIGINAL","person","old-session","T-2","agent"));
        Assert.Throws<InvalidOperationException>(()=>store.LinkRecordTicket(1,"ORIGINAL","other",LoanerAssignment.Get(store.Items[0])!.SessionId,"T-2","agent"));
        Assert.Equal(before,File.ReadAllText(Inventory));
    }

    [Fact]
    public void AnotherEditorsReservationBlocksTicketChanges()
    {
        var store=Seed();store.Items[0].EditLockedBy="other";store.Items[0].EditLockedAtUtc=DateTime.UtcNow.ToString("o");store.Save();
        Assert.Throws<InvalidOperationException>(()=>store.LinkRecordTicket(1,"ORIGINAL","person",null,"T-2","agent"));
        Assert.Empty(InventoryTicketLinks.Get(store.Items[0]));
    }

    [Fact]
    public void StaleInventorySaveKeepsNewTicketMetadata()
    {
        var store=Seed();var stale=new InventoryStore(Inventory);stale.Load();
        store.LinkRecordTicket(1,"ORIGINAL","person",null,"T-2","agent");
        stale.Items[0]["Model"]="Updated model";Assert.Equal(InventorySaveResult.Success,stale.Save());
        store.Load();Assert.Contains("T-2",InventoryTicketLinks.Display(store.Items[0]));Assert.Equal("Updated model",store.Items[0]["Model"]);
    }

    [Fact]
    public void PendingRepliesRetargetButSubmittedHistoryRemainsAtOldTicket()
    {
        var store=Seed(true);var session=LoanerAssignment.Get(store.Items[0])!.SessionId;var queue=new LoanerTicketEmailStore(Queue);
        queue.Add(Job(session));queue.Add(Job(session+":return") with{EventKind="Returned"});
        queue.BeginSend(Job(session),Mail(),"draft");queue.Submitted(session);
        queue.LinkActiveLoanerTicket(session,"T-2",()=>store.LinkRecordTicket(1,"ORIGINAL","person",session,"T-2","agent"));
        Assert.Equal("T-1",queue.Load().Single(e=>e.Id==session).Ticket);
        Assert.Equal("T-2",queue.Load().Single(e=>e.Id==session+":return").Ticket);
        Assert.Equal("NeedsAttention",queue.Load().Single(e=>e.Id==session+":return").State);
    }

    [Fact]
    public void InFlightReplyPreventsPrimaryTicketChange()
    {
        var store=Seed(true);var session=LoanerAssignment.Get(store.Items[0])!.SessionId;var queue=new LoanerTicketEmailStore(Queue);
        queue.Add(Job(session));queue.BeginSend(Job(session),Mail(),"draft");var changed=false;
        Assert.Throws<InvalidOperationException>(()=>queue.LinkActiveLoanerTicket(session,"T-2",()=>changed=true));
        Assert.False(changed);Assert.Equal("T-1",LoanerAssignment.Get(store.Items[0])!.Ticket);
    }

    [Fact]
    public void StaleReplyCannotClaimOldTicketAfterRelinkingAndGuardFailureDoesNotSend()
    {
        var store=Seed(true);var session=LoanerAssignment.Get(store.Items[0])!.SessionId;var queue=new LoanerTicketEmailStore(Queue);
        var oldJob=queue.Add(Job(session));
        queue.LinkActiveLoanerTicket(session,"T-2",()=>store.LinkRecordTicket(1,"ORIGINAL","person",session,"T-2","agent"));
        Assert.Throws<InvalidOperationException>(()=>queue.BeginSend(oldJob,Mail(),"old-draft"));
        var current=queue.Load().Single();var newMail=Mail() with{Subject="Ticket T-2"};
        Assert.Throws<InvalidOperationException>(()=>queue.BeginSend(current,newMail,"draft",()=>throw new InvalidOperationException("Link changed")));
        Assert.Equal("NeedsAttention",queue.Load().Single().State);
    }

    public void Dispose(){if(Directory.Exists(_folder))Directory.Delete(_folder,true);}
}

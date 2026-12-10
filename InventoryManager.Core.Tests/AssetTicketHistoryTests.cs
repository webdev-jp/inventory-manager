using InventoryManager.Core.Tickets;
namespace InventoryManager.Core.Tests;
public class AssetTicketHistoryTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("asset-ticket-history-").FullName;
    private static TicketUpdate Job(string id,string actor="suexampleowner",string ticket="IT00012928")=>new(id,actor,"Device","Transfer completed","Details",ticket,DateTimeOffset.UtcNow,State:"Pending",Machine:"PC");
    [Fact]public void SharedHistoryGroupsExistingTicketAcrossTechnicians()
    {
        var cases=AssetTicketHistory.Build([Job("1"),Job("2","suexampletech3")],[]);
        var c=Assert.Single(cases);Assert.Equal(2,c.Updates.Count);Assert.Contains("suexampletech3",c.Operators);Assert.Contains("suexampleowner",c.Operators);Assert.Equal("Pending email",c.EmailStatus);
    }
    [Fact]public void OutlookSubmissionDoesNotClaiLegacyOrgppyFoxTicketClosed()
    {
        var c=Assert.Single(AssetTicketHistory.Build([Job("1") with{State="Submitted"}],[]));
        Assert.Equal("Submitted to Outlook",c.EmailStatus);Assert.DoesNotContain("Closed",c.EmailStatus);
    }
    [Fact]public void AutomaticRequestConsolidatesActionDetailsExactlyOnce()
    {
        var queue=new TicketUpdateStore(Path.Combine(root,"tickets.json"));var reference=TicketRequirement.NewRequest();
        var first=Job("1",ticket:"") with{CreateNew=true,RequestReference=reference};var second=Job("2",ticket:"") with{CreateNew=true,RequestReference=reference,Summary="Extra detail"};
        queue.Add(first);queue.Add(second);queue.Add(second);
        var rows=queue.Load();var pending=Assert.Single(rows.Where(j=>j.State=="Pending"));Assert.Contains("Extra detail",pending.Summary);
        Assert.Equal(2,rows.Count);Assert.Single(rows.Where(j=>j.CreateNew));
        var c=Assert.Single(AssetTicketHistory.Build(rows,[]));Assert.Single(c.Updates);
        queue.Begin(pending,"draft");queue.Submitted(pending.Id,"operator@example.org");
        queue.Add(second with{Id="3"});var later=queue.Load().Single(j=>j.Id=="3");Assert.False(later.CreateNew);Assert.Equal("WaitingForTicket",later.State);
    }
    [Fact]public void RequestsFromDifferentTechniciansAreNotMerged()
    {
        var queue=new TicketUpdateStore(Path.Combine(root,"tickets.json"));var reference=TicketRequirement.NewRequest();
        queue.Add(Job("1",ticket:"") with{CreateNew=true,RequestReference=reference});queue.Add(Job("2","suexampletech3","") with{CreateNew=true,RequestReference=reference});
        Assert.Equal(2,queue.Load().Count(j=>j.State=="Pending"));
    }
    [Fact]
    public void LinkingKeepsLocalCommentsWithTheOriginalTicket()
    {
        var unlinked = Job("new", ticket: "") with { State = "Submitted" };
        var other = Job("other", ticket: "IT00012929");
        var edits = new AssetTicketEditsStore(Path.Combine(root, "edits.json"));
        var original = Assert.Single(AssetTicketHistory.Build([unlinked], []));
        edits.AddComment(original, "suexampleowner", "Private note", false);
        edits.Link(original.Id, "12928");
        var cases = AssetTicketHistory.Build([unlinked, other], [], edits.Load());
        var linked = cases.Single(c => c.HappyFoxTicket == "IT00012928");
        var note = Assert.Single(linked.Updates.Where(j => j.State == "Local only"));
        Assert.Equal("Private note", note.Summary);
        Assert.Single(cases.Single(c => c.HappyFoxTicket == "IT00012929").Updates);
        Assert.All(edits.Load().Comments, comment => Assert.False(comment.SendToHappyFox));
    }

    [Fact]
    public async Task PushedCommentCannotCreateOrBeRetargetedToAnotherTicket()
    {
        var ticket = Assert.Single(AssetTicketHistory.Build([Job("original")], []));
        var edits = new AssetTicketEditsStore(Path.Combine(root, "edits.json"));
        edits.AddComment(ticket, "suexampleowner", "Reply", true);
        var comment = Assert.Single(edits.Load().Comments).ToUpdate();
        Assert.Equal("Reply", TicketUpdateEvidence.Body(comment));
        Assert.Throws<InvalidOperationException>(() => TicketUpdateEvidence.Body(comment with { Summary = "@@set status:Closed@@" }));
        var queue = new TicketUpdateStore(Path.Combine(root, "queue.json"));
        queue.Add(comment);
        await Assert.ThrowsAsync<InvalidOperationException>(() => OutlookTicketUpdate.ResolveAsync(comment,
            () => Task.FromResult<IReadOnlyList<InventoryManager.Core.Transfer.TicketMail>>([])));
        Assert.Throws<InvalidOperationException>(() => queue.Configure(comment.Id, comment.Actor, "12929", false));
        Assert.False(HappyFoxTicketRouting.CanOfferClosure(comment));
    }

    [Fact]
    public void ImportUsesTheExactUpdateAndDeduplicatesNotifications()
    {
        const string body = "New reply for ticket #IT00012928\r\n\r\nThe ticket has been updated.\r\n\r\n"
            + "https://support.contoso.example/staff/ticket/12928#147112\r\n\r\nI received the dock.\r\n\r\nOriginal Issue :\r\nOld message";
        var reply = HappyFoxReply.Parse("IT00012928", body, DateTimeOffset.UtcNow);
        Assert.NotNull(reply);
        Assert.Equal("I received the dock.", reply!.Text);
        Assert.Null(HappyFoxReply.Parse("IT00012929", body, DateTimeOffset.UtcNow));
        Assert.Null(HappyFoxReply.Parse("IT00012928", body.Replace("I received the dock.", "Asset Management update for IT00012928"), DateTimeOffset.UtcNow));
        var edits = new AssetTicketEditsStore(Path.Combine(root, "edits.json"));
        Assert.Equal(1, edits.ImportReplies([reply, reply]));
        Assert.Equal(0, edits.ImportReplies([reply]));
        var ticket = Assert.Single(AssetTicketHistory.Build([Job("original")], [], edits.Load()));
        Assert.Single(ticket.Updates.Where(j => j.State == "Received"));
    }
    public void Dispose()=>Directory.Delete(root,true);
}

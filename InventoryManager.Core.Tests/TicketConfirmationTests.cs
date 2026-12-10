using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class TicketConfirmationTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void ReconcilesOneImportedConfirmationBySubjectAndBody(int confirmationCount, bool linked)
    {
        var at = new DateTimeOffset(2026, 12, 8, 9, 59, 26, TimeSpan.FromHours(-5));
        var job = new TicketUpdate("save", "suexampleowner", "Example-PC", "Inventory records updated",
            "Device: Example-PC\r\nInventory changes:\r\n- Status: Device Inventory → Disabled Devices", "",
            at, "Submitted", true, RequestReference: "NEW-55555555555545558555555555555555");
        var subject = HappyFoxTicketRouting.NewTicketSubject(job);
        var body = TicketUpdateEvidence.Body(job);
        var remote = Enumerable.Range(0, confirmationCount)
            .Select(i => new ImportedHappyFoxTicket($"IT{12938 + i:00000000}", subject, "Example technician",
                at.AddMinutes(1), body + "\r\n\r\nCompany disclaimer", "Outlook notification"))
            .ToDictionary(ticket => ticket.Number);

        var edits = new AssetTicketEdits([], [], ImportedTickets: remote);
        var results = AssetTicketHistory.Build([job], [], edits);
        if (linked)
        {
            var ticket = Assert.Single(results);
            Assert.Equal("IT00012938", ticket.HappyFoxTicket);
            Assert.Contains(ticket.Updates, update => update.Id == job.Id);
        }
        else
        {
            Assert.Equal(3, results.Count);
            Assert.Contains(results, ticket => ticket.HappyFoxTicket == "Awaiting HappyFox number");
        }

        remote["IT00012938"] = remote["IT00012938"] with { Description = body.Replace("Example-PC", "Other-PC") };
        if (linked)
            Assert.Equal(2, AssetTicketHistory.Build([job], [], edits).Count);
    }

    [Theory]
    [InlineData("New ticket: Login Issues #IT00012934", "12934", "RE: Login Issues #IT00012934")]
    [InlineData("New reply: New reply: New reply: New ticket: Login Issues #IT00012934", "IT00012934", "RE: Login Issues #IT00012934")]
    [InlineData("RE: New reply: Ticket created: Outlook: Login #P&T00012934", "#P&T00012934", "RE: Outlook: Login #P&T00012934")]
    [InlineData("New reply: Login Issues #IT00012935", "IT00012934", null)]
    [InlineData("New reply: Login Issues", "IT00012934", null)]
    [InlineData("Login Issues #IT00012934", "IT00012934", null)]
    public void CleansNotificationWrappersAndPreservesTicketIdExactly(string subject, string ticket, string? expected)
    {
        var mail = new TicketMail("id", "store", subject, "Helpdesk <" + HappyFoxReply.HelpDesk + ">",
            "thread", DateTime.Now, HappyFoxReply.HelpDesk);
        Assert.Equal(expected, HappyFoxReply.CleanReplySubject(mail, ticket));
        Assert.Null(HappyFoxReply.CleanReplySubject(mail with { Sender = "Sender <employee@example.com>" }, ticket));
        Assert.Null(HappyFoxReply.CleanReplySubject(mail with { ReplyAddress = "employee@example.com" }, ticket));
    }

    [Fact]
    public void OutlookCommentKeepsTwoLinesOfSeparationBeforeTransportFooter()
    {
        Assert.Equal("Can you check this?<br><br>&nbsp;", OutlookTicketUpdate.CommentHtml("Can you check this?"));
    }
}

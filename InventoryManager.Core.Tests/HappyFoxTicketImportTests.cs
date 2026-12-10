using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxTicketImportTests
{
    private const string Notification = "New ticket created #IT00012934\r\n\r\nTicket details:\r\n"
        + "https://support.contoso.example/staff/ticket/12934/ <https://example.test/safelink>\r\n\r\n"
        + "The laptop cannot sign in.\r\n\r\nClient: Example User\r\nPriority: Medium\r\nCategory: Information Technology";

    [Fact]
    public void OutlookImportRequiresMatchingSubjectConfirmationAndTicketLink()
    {
        var ticket = HappyFoxTicketImport.ParseOutlook("New ticket: Sign-in issue #IT00012934", Notification, DateTimeOffset.UtcNow);
        Assert.NotNull(ticket);
        Assert.Equal("IT00012934", ticket.Number);
        Assert.Equal("Example User", ticket.Requester);
        Assert.Equal("Information Technology", ticket.Category);
        Assert.Equal("The laptop cannot sign in.", ticket.Description);
        Assert.Null(HappyFoxTicketImport.ParseOutlook("New reply: Sign-in issue #IT00012934", Notification, DateTimeOffset.UtcNow));
        Assert.Null(HappyFoxTicketImport.ParseOutlook("New ticket: Sign-in issue #IT00012934",
            Notification.Replace("/12934/", "/12935/"), DateTimeOffset.UtcNow));
    }

    [Fact]
    public void RepeatedImportMergesWithExistingActivityAndLeavesCommentsAttached()
    {
        var root = Directory.CreateTempSubdirectory("contoso-ticket-import-");
        try
        {
            var store = new AssetTicketEditsStore(Path.Combine(root.FullName, "edits.json"));
            var now = DateTimeOffset.UtcNow;
            var imported = HappyFoxTicketImport.ParseOutlook("New ticket: Sign-in issue #IT00012934", Notification, now)!;
            var activity = new TicketUpdate("existing", "tech", "Laptop", "Transfer", "Details", "12934", now, State: "Submitted");
            var original = Assert.Single(AssetTicketHistory.Build([activity], []));
            store.AddComment(original, "suexampleowner", "Local comment", false);
            var acknowledgment = HappyFoxTicketImport.ParseOutlook("Ticket created: Sign-in issue #IT00012934",
                "Ticket created #IT00012934\r\nYour ticket was received.", now)!;
            Assert.Empty(acknowledgment.Description);
            Assert.Equal(1, store.ImportTickets([acknowledgment, imported, imported], "Outlook", now));
            Assert.Equal(0, store.ImportTickets([imported], "Outlook", now));
            var ticket = Assert.Single(AssetTicketHistory.Build([activity], [], store.Load()));
            Assert.Equal(original.Id, ticket.Id);
            Assert.Equal("Sign-in issue", ticket.Subject);
            Assert.Equal("The laptop cannot sign in.", ticket.Imported?.Description);
            Assert.Equal(3, ticket.Updates.Count);
            Assert.Equal("Submitted to Outlook", ticket.EmailStatus);
            Assert.Equal("Imported", Assert.Single(AssetTicketHistory.Build([], [], store.Load())).EmailStatus);
            Assert.Equal(now, store.Load().ImportCheckpoints!["Outlook"]);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void ApiPageMapsDocumentedTicketFieldsAndReportsPagination()
    {
        using var json = JsonDocument.Parse("""
            {"page_info":{"page_count":2},"data":[{"id":12934,"display_id":"#IT00012934","subject":"Sign-in issue",
              "first_message":"The laptop cannot sign in.","created_at":"2026-12-08 11:00:00","last_modified":"2026-12-08 11:10:00",
              "user":{"name":"Example User"},"category":{"name":"Information Technology"},"status":{"name":"Open"},
              "assigned_to":{"name":"Example Technician"}}]}
            """);
        var (tickets, pages) = HappyFoxTicketApi.ParsePage(json.RootElement);
        var ticket = Assert.Single(tickets);
        Assert.Equal(2, pages);
        Assert.Equal("IT00012934", ticket.Number);
        Assert.Equal("Open", ticket.Status);
        Assert.Equal("Example Technician", ticket.Assignee);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 11, 10, 0, TimeSpan.Zero), ticket.Updated);
    }
}

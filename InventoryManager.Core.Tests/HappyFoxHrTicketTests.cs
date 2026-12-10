using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxHrTicketTests
{
    [Fact]
    public void ParsesLiveStylePafAndStripsOtherTicketBodyFields()
    {
        using var document = JsonDocument.Parse("""
            {"display_id":"#P&T00013000","created_at":"2026-12-09 15:00:00","subject":"Equipment or Facilities Form",
             "status":{"name":"In Progress","behavior":"pending"},
             "first_message":"Equipment or Facilities Form\nName of employee: Example Person\nJob Title: Example Role\nPrivate unrelated field: Ignore"}
            """);
        var ticket = Assert.IsType<HappyFoxHrTicket>(HappyFoxTicketApi.ParseHrTicket(document.RootElement));
        Assert.False(ticket.IsTermination);
        Assert.False(ticket.IsClosed);
        Assert.Equal("P&T00013000", ticket.Number);
        Assert.Equal("Example Person", ticket.Form!.EmployeeName);
        Assert.DoesNotContain("Private unrelated field", ticket.Form.FormFields.Keys);
    }

    [Theory]
    [InlineData("TERM - Example Person", true)]
    [InlineData("New ticket: TERM - Example Person", true)]
    [InlineData("New router arrived at the terminal", false)]
    [InlineData("List of termed users", false)]
    public void RecognizesTerminationSubjects(string subject, bool expected)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            subject, display_id = "#IT00027001", created_at = "2026-12-09 15:02:00",
            status = new { name = "Closed", behavior = "completed" }
        }));
        var ticket = HappyFoxTicketApi.ParseHrTicket(document.RootElement);
        Assert.Equal(expected, ticket?.IsTermination == true);
        if (expected) Assert.True(ticket!.IsClosed);
    }
}

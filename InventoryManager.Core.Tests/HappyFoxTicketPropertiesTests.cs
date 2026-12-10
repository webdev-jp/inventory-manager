using System.Net;
using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxTicketPropertiesTests
{
    [Theory]
    [InlineData(42, 1, true, false)]
    [InlineData(3, 9, false, true)]
    [InlineData(null, 9, true, true)]
    [InlineData(3, 1, false, false)]
    public async Task SendsOnlyChangedFieldsAndVerifiesSameTicket(int? assignee, int status, bool changesAssignee, bool changesStatus)
    {
        using var handler = new PropertiesHandler { SavedAssignee = assignee, SavedStatus = status };
        using var client = new HttpClient(handler);
        HappyFoxApiCredentials credentials = new("key", "code");
        var current = await HappyFoxTicketApi.ReadTicketPropertiesAsync(client, credentials, "IT00012934");
        Assert.Equal(3, current.AssigneeId);
        Assert.Equal(1, current.StatusId);
        Assert.DoesNotContain(current.Assignees, item => item.Id == 17);

        var updated = await HappyFoxTicketApi.UpdateTicketPropertiesAsync(client, credentials, current, assignee, status);
        Assert.Equal("IT00012934", updated.Number);
        Assert.Equal(status == 9 ? "Closed" : "New", updated.Status);
        Assert.Equal(assignee is int id ? $"Agent {id}" : "", updated.Assignee);
        if (!changesAssignee && !changesStatus)
        {
            Assert.Null(handler.Body);
            return;
        }

        using var document = JsonDocument.Parse(Assert.IsType<string>(handler.Body));
        var payload = document.RootElement;
        Assert.Equal(42, payload.GetProperty("staff").GetInt32());
        Assert.False(payload.GetProperty("update_customer").GetBoolean());
        Assert.Equal(changesAssignee, payload.TryGetProperty("assignee", out var assigned));
        if (changesAssignee) Assert.Equal(assignee, assigned.ValueKind == JsonValueKind.Null ? (int?)null : assigned.GetInt32());
        Assert.Equal(changesStatus, payload.TryGetProperty("status", out var selectedStatus));
        if (changesStatus) Assert.Equal(status, selectedStatus.GetInt32());
        Assert.False(payload.TryGetProperty("plaintext", out _));
        Assert.Equal(3, handler.TicketReads);
    }

    [Fact]
    public async Task ConcurrentStatusChangePreventsWrite()
    {
        using var handler = new PropertiesHandler { ConcurrentStatus = 4 };
        using var client = new HttpClient(handler);
        HappyFoxApiCredentials credentials = new("key", "code");
        var current = await HappyFoxTicketApi.ReadTicketPropertiesAsync(client, credentials, "IT00012934");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HappyFoxTicketApi.UpdateTicketPropertiesAsync(client, credentials, current, 3, 9));
        Assert.Null(handler.Body);
    }

    [Fact]
    public async Task DoesNotReportSuccessWhenStatusReadbackDiffers()
    {
        using var handler = new PropertiesHandler { SavedStatus = 1 };
        using var client = new HttpClient(handler);
        HappyFoxApiCredentials credentials = new("key", "code");
        var current = await HappyFoxTicketApi.ReadTicketPropertiesAsync(client, credentials, "IT00012934");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HappyFoxTicketApi.UpdateTicketPropertiesAsync(client, credentials, current, 3, 9));
        Assert.Contains("did not confirm", error.Message);
        Assert.NotNull(handler.Body);
    }

    private sealed class PropertiesHandler : HttpMessageHandler
    {
        public int? SavedAssignee { get; init; } = 3;
        public int SavedStatus { get; init; } = 1;
        public int? ConcurrentStatus { get; init; }
        public int TicketReads { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/ticket/12934/staff_update/", path);
                Assert.Null(Body);
                Body = await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json("{}");
            }
            if (path.EndsWith("/staff/", StringComparison.Ordinal))
                return Json("""
                    [{"id":42,"active":true,"name":"Agent 42","email":"exampleowner@contoso.example","categories":[11]},
                     {"id":3,"active":true,"name":"Agent 3","categories":[11]},
                     {"id":17,"active":true,"name":"Agent 17","categories":[12]}]
                    """);
            if (path.EndsWith("/statuses/", StringComparison.Ordinal))
                return Json("""[{"id":1,"name":"New"},{"id":9,"name":"Closed"}]""");

            Assert.EndsWith("/ticket/12934/", path);
            TicketReads++;
            var assignee = Body is null ? 3 : SavedAssignee;
            var status = Body is null ? TicketReads > 1 ? ConcurrentStatus ?? 1 : 1 : SavedStatus;
            return Json(JsonSerializer.Serialize(new
            {
                display_id = "#IT00012934",
                created_at = "2026-12-07 17:00:00",
                subject = "Example ticket",
                category = new { id = 11, name = "IT" },
                status = new { id = status, name = status == 9 ? "Closed" : "New" },
                assigned_to = assignee is int id ? new { id, name = $"Agent {id}" } : null
            }));
        }

        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    }
}

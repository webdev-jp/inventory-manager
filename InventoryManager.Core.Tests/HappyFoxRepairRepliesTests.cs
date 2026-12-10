using System.Net;
using System.Text.Json;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxRepairRepliesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("repair-api-");

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task PostsSavedRepairToTheLinkedTicketOnce(bool complete, bool differentTicket, bool rejectClosure)
    {
        const string ticket = "12451";
        const string body = "Replaced keyboard and verified every key.";
        var path = Path.Combine(_folder.FullName, "inventory.json");
        var store = new InventoryStore(path);
        var device = new InventoryItem { Id = 1, DeviceName = "LAPTOP", Status = "DisabledDevices" };
        store.Items.Add(device);
        store.Save();
        store.StartDeviceRepair(device, ticket, "Keys missing", "Replace keyboard", "sutech");
        var saved = store.Items.Single();
        var order = DeviceRepairs.Current(saved)!;
        if (complete) store.FinishDeviceRepair(saved, order.Id, "sutech", body, closureFieldsJson: """{"1":10,"40":294}""");
        else store.UpdateRepairOrder(saved, order.Id, ticket, order.Problem, order.PlannedRepairs, body, "sutech", "note");

        using var handler = new RepairHandler(differentTicket ? "IT00012452" : "IT00012451", rejectClosure);
        using var client = new HttpClient(handler);
        HappyFoxApiCredentials credentials = new("key", "code");
        var count = await HappyFoxTicketApi.PostRepairRepliesAsync(client, credentials, path);
        var queue = new TicketUpdateStore(Path.Combine(_folder.FullName, "ticket-updates.json"));
        var queued = Assert.Single(queue.Load());
        Assert.Equal(differentTicket || rejectClosure ? "NeedsAttention" : "Submitted", queued.State);
        Assert.Equal(differentTicket || rejectClosure ? 0 : 1, count);
        if (rejectClosure)
        {
            Assert.True(queued.RepairCommentPosted);
            Assert.Contains("Repair comment posted. Closure needs attention.", queued.Detail);
            handler.RejectClosure = false;
            queue.Configure(queued.Id, queued.Actor, queued.Ticket, createNew: false);
            Assert.Equal(1, await HappyFoxTicketApi.PostRepairRepliesAsync(client, credentials, path));
            Assert.Equal("Submitted", Assert.Single(queue.Load()).State);
        }
        Assert.Equal(0, await HappyFoxTicketApi.PostRepairRepliesAsync(client, credentials, path));
        if (differentTicket)
        {
            Assert.Null(handler.PostBody);
            return;
        }

        using var payload = JsonDocument.Parse(Assert.IsType<string>(handler.PostBody));
        Assert.Equal(42, payload.RootElement.GetProperty("staff").GetInt32());
        Assert.Contains(body, payload.RootElement.GetProperty("plaintext").GetString());
        Assert.True(payload.RootElement.GetProperty("update_customer").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("status", out _));
        Assert.Equal(complete, handler.ClosureBody is not null);
        if (complete)
        {
            using var closure = JsonDocument.Parse(handler.ClosureBody!);
            Assert.Equal(9, closure.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(10, closure.RootElement.GetProperty("t-cf-1").GetInt32());
            Assert.Equal(294, closure.RootElement.GetProperty("t-cf-40").GetInt32());
            Assert.False(closure.RootElement.TryGetProperty("plaintext", out _));
            Assert.False(closure.RootElement.GetProperty("update_customer").GetBoolean());
        }
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private sealed class RepairHandler(string ticket, bool rejectClosure) : HttpMessageHandler
    {
        public string? PostBody { get; private set; }
        public string? ClosureBody { get; private set; }
        public bool RejectClosure { get; set; } = rejectClosure;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var route = request.RequestUri!.AbsolutePath;
            if (route.EndsWith("/staff/", StringComparison.Ordinal))
                return Json("""[{"id":42,"email":"exampleowner@contoso.example","active":true}]""");
            if (route.EndsWith("/statuses/", StringComparison.Ordinal))
                return Json("""[{"id":9,"name":"Closed","behavior":"completed"}]""");
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/ticket/12451/staff_update/", route);
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var payload = JsonDocument.Parse(body);
                if (payload.RootElement.TryGetProperty("status", out _))
                {
                    ClosureBody = body;
                    if (RejectClosure) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                    return Json(JsonSerializer.Serialize(new { display_id = ticket, status = new { id = 9 } }));
                }
                Assert.Null(PostBody);
                PostBody = body;
            }
            else Assert.EndsWith("/ticket/12451/", route);
            return Json(JsonSerializer.Serialize(new { display_id = ticket, status = new { id = 1 } }));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}

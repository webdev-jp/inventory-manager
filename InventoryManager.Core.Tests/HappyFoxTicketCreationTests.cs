using System.Net;
using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxTicketCreationTests
{
    [Theory]
    [InlineData(HttpStatusCode.Created, true, "Submitted")]
    [InlineData(HttpStatusCode.Created, false, "Unknown")]
    [InlineData(HttpStatusCode.BadRequest, false, "NeedsAttention")]
    [InlineData(HttpStatusCode.BadGateway, false, "Unknown")]
    public async Task CreatesDirectlyAndPersistsTheTicketNumberWithoutResending(
        HttpStatusCode status, bool returnsTicketNumber, string expectedState)
    {
        var folder = Directory.CreateTempSubdirectory("contoso-happyfox-create-");
        try
        {
            var queue = new TicketUpdateStore(Path.Combine(folder.FullName, "queue.json"));
            var job = OnBehalfTicket.Create("suexampleowner", "Test Requester", "requester@example.org", "Dock needed", "Please provide a USB-C dock.") with
            {
                CreateViaHappyFox = true, AllowMissingTicketCreation = false
            };
            queue.Add(job);
            using var handler = new CreateHandler(status, returnsTicketNumber);
            using var client = new HttpClient(handler);
            var send = () => HappyFoxTicketApi.SubmitCreateAsync(client, new("key", "code"), job, queue);
            if (expectedState == "Submitted") Assert.Equal("IT00013000", await send());
            else Assert.NotNull(await Record.ExceptionAsync(send));

            var row = Assert.Single(queue.Load());
            Assert.Equal(expectedState, row.State);
            Assert.Equal(1, handler.PostCount);
            using var document = JsonDocument.Parse(handler.Body);
            var payload = document.RootElement;
            Assert.Equal("Test Requester", payload.GetProperty("name").GetString());
            Assert.Equal("requester@example.org", payload.GetProperty("email").GetString());
            Assert.Equal("Asset Management: Dock needed", payload.GetProperty("subject").GetString());
            Assert.Equal("Please provide a USB-C dock.", payload.GetProperty("text").GetString());
            Assert.Equal(11, payload.GetProperty("category").GetInt32());
            Assert.Equal(34, payload.GetProperty("assignee").GetInt32());
            await Assert.ThrowsAsync<InvalidOperationException>(() => OutlookTicketUpdate.ResolveAsync(job,
                () => throw new Exception("Outlook should never be used for this job")));

            if (expectedState == "Submitted")
            {
                Assert.Contains("confirmed the requester and assignment", row.Detail);
                var ticket = Assert.Single(AssetTicketHistory.Build([row], []));
                Assert.Equal("IT00013000", ticket.HappyFoxTicket);
            }
            if (expectedState == "NeedsAttention")
            {
                Assert.Contains("t-cf-1 is required.", row.Detail);
                queue.Configure(job.Id, job.Actor, "", createNew: true);
            }
            else Assert.Throws<InvalidOperationException>(() => queue.Configure(job.Id, job.Actor, "", createNew: true));
            if (expectedState != "NeedsAttention")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(send);
                Assert.Equal(1, handler.PostCount);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(87, true)]
    [InlineData(null, true)]
    [InlineData(87, false)]
    public async Task UsesChosenIdsAndKeepsTheCreatedNumberIfStatusUpdateFails(int? assignee, bool statusSucceeds)
    {
        var folder = Directory.CreateTempSubdirectory("contoso-happyfox-create-fields-");
        try
        {
            var queue = new TicketUpdateStore(Path.Combine(folder.FullName, "queue.json"));
            var job = OnBehalfTicket.Create("suexampleowner", "Test Requester", "requester@example.org", "Test", "Details") with
            {
                CreateViaHappyFox = true, AllowMissingTicketCreation = false, HappyFoxOptions = new(18, assignee, 22, """{"1":27,"24":[3,4],"37":"Other detail"}""")
            };
            queue.Add(job);
            using var handler = new SelectedOptionsHandler(queue, assignee, statusSucceeds);
            using var client = new HttpClient(handler);

            Assert.Equal("IT00013000", await HappyFoxTicketApi.SubmitCreateAsync(client, new("key", "code"), job, queue));
            var saved = Assert.Single(queue.Load());
            Assert.Equal("Submitted", saved.State);
            Assert.Equal("IT00013000", saved.Ticket);
            Assert.Equal(!statusSucceeds, saved.HappyFoxStatusPending);
            Assert.Equal(1, handler.Creations);
            Assert.Equal(1, handler.StatusUpdates);
            Assert.Throws<InvalidOperationException>(() => queue.Configure(job.Id, job.Actor, "", createNew: true));
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class SelectedOptionsHandler(TicketUpdateStore queue, int? assignee, bool statusSucceeds) : HttpMessageHandler
    {
        public int Creations { get; private set; }
        public int StatusUpdates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/staff/")) return Json("""[{"id":34,"email":"exampleowner@contoso.example","active":true}]""");
            if (path.EndsWith("/tickets/"))
            {
                Creations++;
                Assert.Equal(HttpMethod.Post, request.Method);
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal(18, payload.RootElement.GetProperty("category").GetInt32());
                Assert.Equal(assignee, payload.RootElement.GetProperty("assignee").Deserialize<int?>());
                Assert.Equal(27, payload.RootElement.GetProperty("t-cf-1").GetInt32());
                Assert.Equal(new[] { 3, 4 }, payload.RootElement.GetProperty("t-cf-24").Deserialize<int[]>());
                Assert.Equal("Other detail", payload.RootElement.GetProperty("t-cf-37").GetString());
                return Json(JsonSerializer.Serialize(new
                {
                    display_id = "#IT00013000", user = new { email = "requester@example.org" },
                    category = new { id = 18 }, assigned_to = assignee is int id ? new { id } : null, status = new { id = 3 }
                }));
            }
            if (path.EndsWith("/ticket/13000/")) return Json("""{"display_id":"#IT00013000","status":{"id":3}}""");
            Assert.EndsWith("/ticket/13000/staff_update/", path);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("IT00013000", Assert.Single(queue.Load()).Ticket);
            StatusUpdates++;
            using var update = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(34, update.RootElement.GetProperty("staff").GetInt32());
            Assert.Equal(22, update.RootElement.GetProperty("status").GetInt32());
            Assert.False(update.RootElement.GetProperty("update_customer").GetBoolean());
            return statusSucceeds ? Json("""{"display_id":"#IT00013000","status":{"id":22}}""") : new(HttpStatusCode.BadGateway);
        }

        private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    [Fact]
    public void ShowsOnlyFieldsForActiveChoicesAndIgnoresArchivedChoices()
    {
        using var json = JsonDocument.Parse("""
            [
              {"id":3,"name":"Grandchild","type":"text","required":true,"depends_on_choice":200,"categories":[{"category":11,"order":1}]},
              {"id":2,"name":"Child","type":"multiple_option","required":true,"depends_on_choice":100,"categories":[{"category":11,"order":2}],
               "choices":[{"id":200,"text":"Active"},{"id":201,"text":"Archived","is_archived":true}]},
              {"id":1,"name":"Root","type":"dropdown","required":true,"depends_on_choice":null,"categories":[{"category":11,"order":3}],
               "choices":[{"id":100,"text":"Show child"},{"id":101,"text":"Hide child"}]},
              {"id":4,"name":"Other category","type":"text","required":true,"categories":[{"category":13,"order":1}]}
            ]
            """);
        var fields = HappyFoxTicketApi.ParseTicketFields(json.RootElement, 11);
        Assert.Equal("choice", fields.Single(field => field.Id == 1).Type);
        Assert.Equal("multiple_choice", fields.Single(field => field.Id == 2).Type);
        Assert.Equal(200, Assert.Single(fields.Single(field => field.Id == 2).Choices).Id);
        Assert.Equal(new[] { 3, 2, 1 }, HappyFoxFieldVisibility.Active(fields, id => id == 1 ? [100] : id == 2 ? [200] : [])
            .Select(field => field.Id));
        Assert.Equal(1, Assert.Single(HappyFoxFieldVisibility.Active(fields, id => id == 1 ? [101] : [200])).Id);
    }

    private sealed class CreateHandler(HttpStatusCode status, bool returnsTicketNumber) : HttpMessageHandler
    {
        public int PostCount { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("support.contoso.example", request.RequestUri!.Host);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/1.1/json/staff/":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return new(HttpStatusCode.OK) { Content = new StringContent("""[{"id":34,"email":"exampleowner@contoso.example","active":true}]""") };
                case "/api/1.1/json/categories/":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return new(HttpStatusCode.OK) { Content = new StringContent("""[{"id":12,"name":"Information Technology","public":false},{"id":11,"name":"Information Technology","public":true}]""") };
                default:
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("/api/1.1/json/tickets/", request.RequestUri.AbsolutePath);
                    PostCount++;
                    Body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    var response = returnsTicketNumber
                        ? """{"display_id":"#IT00013000","user":{"email":"requester@example.org"},"assigned_to":{"id":34}}"""
                        : status == HttpStatusCode.BadRequest ? """{"error":[{"field":"t-cf-1","errors":["This field is required."]}]}""" : "{}";
                    return new(status) { Content = new StringContent(response) };
            }
        }
    }
}

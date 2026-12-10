using System.Net;
using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxTicketReplyTests
{
    [Theory]
    [InlineData("#IT00012934", HttpStatusCode.OK, "Submitted", true)]
    [InlineData("#IAF00012934", HttpStatusCode.OK, "NeedsAttention", false)]
    [InlineData("#IT00012934", HttpStatusCode.Forbidden, "NeedsAttention", true)]
    [InlineData("#IT00012934", HttpStatusCode.BadGateway, "Unknown", true)]
    public async Task DirectReplyUsesOnlyApprovedTextAndDoesNotRetryAnUncertainPost(
        string ticketDisplayId, HttpStatusCode postStatus, string expectedState, bool expectPost)
    {
        var folder = Directory.CreateTempSubdirectory("contoso-happyfox-reply-");
        try
        {
            const string reply = "Good morning Alan, from which location are you working from today?\r\nThanks";
            var queue = new TicketUpdateStore(Path.Combine(folder.FullName, "queue.json"));
            var job = new TicketUpdate("reply", "suexampleowner", "Alan", AssetTicketComment.Action, reply, "IT00012934",
                DateTimeOffset.UtcNow, State: "Pending");
            queue.Add(job);
            job = Assert.Single(queue.Load());
            using var handler = new TicketHandler(ticketDisplayId, postStatus);
            using var client = new HttpClient(handler);
            var send = () => HappyFoxTicketApi.SubmitReplyAsync(client, new("key", "code"), job, queue);
            if (expectedState == "Submitted") await send();
            else
            {
                var failure = await Record.ExceptionAsync(send);
                Assert.NotNull(failure);
                queue.Attention(job.Id, failure.Message);
            }

            var row = Assert.Single(queue.Load());
            Assert.Equal(expectedState, row.State);
            Assert.Equal(expectPost ? 1 : 0, handler.PostCount);
            if (expectPost)
            {
                using var document = JsonDocument.Parse(handler.Body);
                var payload = document.RootElement;
                Assert.Equal(reply, payload.GetProperty("plaintext").GetString());
                Assert.Equal(42, payload.GetProperty("staff").GetInt32());
                Assert.True(payload.GetProperty("update_customer").GetBoolean());
                Assert.Equal(3, payload.EnumerateObject().Count());
            }
            if (expectedState is "Submitted" or "Unknown")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(send);
                Assert.Equal(1, handler.PostCount);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Thanks for confirming.", true)]
    [InlineData("Thanks for confirming.", false)]
    public async Task ClosingUsesTenantStatusAndReportsConfirmation(string reply, bool confirmsClosed)
    {
        var folder = Directory.CreateTempSubdirectory("contoso-happyfox-close-");
        try
        {
            var queue = new TicketUpdateStore(Path.Combine(folder.FullName, "queue.json"));
            var job = new TicketUpdate("close", "suexampleowner", "Test ticket", AssetTicketComment.Action, reply,
                "IT00012934", DateTimeOffset.UtcNow, State: "Pending", AllowMissingTicketCreation: false, CloseRequested: true);
            queue.Add(job);
            using var handler = new TicketHandler("#IT00012934", HttpStatusCode.OK, confirmsClosed);
            using var client = new HttpClient(handler);
            await HappyFoxTicketApi.SubmitReplyAsync(client, new("key", "code", PostReplies: true), job, queue);

            var row = Assert.Single(queue.Load());
            Assert.Equal("Submitted", row.State);
            Assert.Contains(confirmsClosed ? "confirmed the ticket is Closed" : "verify closure", row.Detail);
            using var document = JsonDocument.Parse(handler.Body);
            var payload = document.RootElement;
            Assert.Equal(29, payload.GetProperty("status").GetInt32());
            Assert.False(payload.TryGetProperty("assignee", out _));
            Assert.Equal(reply.Length > 0, payload.TryGetProperty("plaintext", out var message));
            Assert.Equal(reply.Length > 0, payload.TryGetProperty("update_customer", out _));
            if (reply.Length > 0) Assert.Equal(reply, message.GetString());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ImportsRequesterRepliesUsingTheSameUpdateIdsAsOutlook()
    {
        using var json = JsonDocument.Parse("""
            {"display_id":"#IT00012934","created_at":"2026-12-08 14:21:24","updates":[
                {"update_id":100,"timestamp":"2026-12-08 14:21:24","by":{"type":"user"},"message":{"text":"Original issue"}},
                {"update_id":101,"timestamp":"2026-12-08 14:22:00","by":{"type":"staff"},"message":{"text":"Technician reply"}},
                {"update_id":102,"timestamp":"2026-12-08 14:23:00","by":{"type":"user"},"message":{"text":"Requester reply"}}
            ]}
            """);
        var reply = Assert.Single(HappyFoxTicketApi.ParseRequesterReplies(json.RootElement, "IT00012934", "12934"));
        Assert.Equal("happyfox-12934-102", reply.Id);
        Assert.Equal("Requester reply", reply.Text);
        Assert.Equal("HappyFox API", reply.Source);
        Assert.Throws<InvalidDataException>(() => HappyFoxTicketApi.ParseRequesterReplies(json.RootElement, "IT00012935", "12935"));
    }

    [Fact]
    public async Task PrivateNoteWithScreenshotUsesStaffOnlyEndpoint()
    {
        var folder = Directory.CreateTempSubdirectory("contoso-happyfox-note-");
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+kvogAAAAASUVORK5CYII=");
        var staged = HappyFoxScreenshots.Stage([image]);
        try
        {
            var queue = new TicketUpdateStore(Path.Combine(folder.FullName, "queue.json"));
            var job = new TicketUpdate("note", "suexampleowner", "Test ticket", AssetTicketComment.Action, "Staff details",
                "IT00012934", DateTimeOffset.UtcNow, State: "Pending", AllowMissingTicketCreation: false,
                ScreenshotIds: staged, HappyFoxPrivateNote: true);
            queue.Add(job);
            using var handler = new PrivateNoteHandler();
            using var client = new HttpClient(handler);

            await HappyFoxTicketApi.SubmitReplyAsync(client, new("key", "code"), job, queue);

            Assert.Equal(1, handler.Posts);
            Assert.Equal("Private note posted in HappyFox.", Assert.Single(queue.Load()).Detail);
            Assert.Throws<IOException>(() => HappyFoxScreenshots.Content([], staged));
        }
        finally
        {
            HappyFoxScreenshots.Delete(staged);
            folder.Delete(recursive: true);
        }
    }

    private sealed class PrivateNoteHandler : HttpMessageHandler
    {
        public int Posts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/staff/"))
                return new(HttpStatusCode.OK) { Content = new StringContent("""[{"id":34,"email":"exampleowner@contoso.example","active":true}]""") };
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/ticket/12934/staff_pvtnote/", path);
                Posts++;
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                Assert.DoesNotContain(multipart, part => part.Headers.ContentDisposition!.Name!.Trim('"') == "update_customer");
                Assert.Contains(multipart, part => part.Headers.ContentDisposition!.Name!.Trim('"') == "attachments"
                    && part.Headers.ContentType!.MediaType == "image/png");
                var body = multipart.Single(part => part.Headers.ContentDisposition!.Name!.Trim('"') == "plaintext");
                Assert.Equal("Staff details", await body.ReadAsStringAsync(token));
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"display_id":"#IT00012934"}""") };
        }
    }

    private sealed class TicketHandler(string ticketDisplayId, HttpStatusCode postStatus, bool confirmsClosed = false) : HttpMessageHandler
    {
        public int PostCount { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("support.contoso.example", request.RequestUri!.Host);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/api/1.1/json/staff/")
                return new(HttpStatusCode.OK) { Content = new StringContent("""[{"id":42,"email":"exampleowner@contoso.example","active":true}]""") };
            if (path == "/api/1.1/json/statuses/")
                return new(HttpStatusCode.OK) { Content = new StringContent("""[{"id":7,"name":"New","behavior":"pending"},{"id":29,"name":"Closed","behavior":"completed"}]""") };
            var ticket = JsonSerializer.Serialize(new { display_id = ticketDisplayId, status = new { id = request.Method == HttpMethod.Post && confirmsClosed ? 29 : 7 } });
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/1.1/json/ticket/12934/", path);
                return new(HttpStatusCode.OK) { Content = new StringContent(ticket) };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/1.1/json/ticket/12934/staff_update/", path);
            PostCount++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(postStatus) { Content = new StringContent(ticket) };
        }
    }
}

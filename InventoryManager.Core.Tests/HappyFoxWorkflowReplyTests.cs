using System.Net;
using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxWorkflowReplyTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("contoso-api-workflow-");
    private string Inventory => Path.Combine(_folder.FullName, "inventory.json");

    [Fact]
    public void OpenPafsAreTrackedByTicketEvenWhenTheEmployeeNameIsMissing()
    {
        var queue = new NewHireRequestQueueStore(Path.Combine(_folder.FullName, "new-hire-requests.json"));
        var now = DateTimeOffset.UtcNow;
        HappyFoxHrTicket[] tickets =
        [
            new("P&T00000001", "PAF #1", "New", now.AddYears(-1), false, false),
            new("P&T00000002", "PAF #2", "New", now, false, false),
            new("P&T00000003", "PAF #3", "Closed", now, false, true),
            new("P&T00000004", "TERM", "In Progress", now, true, false)
        ];
        queue.SyncOpenHappyFoxPafs(tickets);
        var rows = queue.GetAll();
        Assert.Equal(2, rows.Count);
        queue.SetStatus(rows[0].Id, "Completed", "sutech");
        queue.SyncOpenHappyFoxPafs(tickets);
        Assert.Single(queue.GetAll(), request => request.Status == "Pending");
        Assert.Single(queue.GetAll(), request => request.Status == "Completed");
    }

    [Theory]
    [InlineData("P&T00013000", true)]
    [InlineData("P&T00027001", false)]
    public async Task CompletedOnboardingPostsOnlyToTheVerifiedPaf(string remoteTicket, bool expected)
    {
        const string reference = "P&T00013000";
        var now = DateTimeOffset.UtcNow;
        var index = new HappyFoxHrIndex(now, [new(reference, "New Hire PAF", "In Progress", now, false, false)]);
        File.WriteAllText(Path.Combine(_folder.FullName, "happyfox-hr-tickets.json"), JsonSerializer.Serialize(index));
        var jobs = new OnboardingJobStore(Inventory);
        var plan = new OnboardingPlan(reference,"Test","User","","","","","","newhire","contoso.example","OU=Staff",
            "","",[],"",false,"Regular Staff",true,[]);
        var job = jobs.Create(plan, "sutech");
        job.AccountSid = "S-1-5-21-1-2-3-4000";
        foreach (var step in job.Steps.Keys.ToArray())
            job.Steps[step] = new("Verified", "", now);
        Assert.True(OnboardingCompletion.TryComplete(jobs, job, Inventory, "sutech", NullSecurityAudit.Instance));
        Assert.False(File.Exists(Path.Combine(_folder.FullName, "ticket-updates.json")));
        var queue = HappyFoxOnboardingReplies.Queue(Inventory);
        using var handler = new TicketHandler(remoteTicket);
        using var client = new HttpClient(handler);
        var sent = await HappyFoxTicketApi.PostOnboardingRepliesAsync(client, new("key","code"), Inventory, index);
        Assert.Equal(expected ? 1 : 0, sent);
        Assert.Equal(expected ? "Submitted" : "NeedsAttention", Assert.Single(queue.Load()).State);
        Assert.Equal(0, await HappyFoxTicketApi.PostOnboardingRepliesAsync(client, new("key","code"), Inventory, index));
        if (expected)
        {
            Assert.Contains("Test User (newhire) has been created", handler.Body);
            Assert.DoesNotContain("\"status\"", handler.Body);
        }
    }

    [Theory]
    [InlineData(SecurityEventType.PasswordResetCompleted, true)]
    [InlineData(SecurityEventType.AccountUnlockCompleted, true)]
    [InlineData(SecurityEventType.ReturnToWorkCompleted, false)]
    public async Task AccountUpdatesVerifyAuditAndReplyToHappyFox(SecurityEventType type, bool closes)
    {
        const string reference = "IT00013000";
        var audit = new SecurityEventLog(Path.Combine(_folder.FullName, "security-events.jsonl"));
        var evidence = audit.Record(type, SecuritySeverity.Info, "sutech", "testuser",
            "Ticket IT00013000; Unlock confirmed: True; Change at next sign-in applied: True.");
        var job = HappyFoxAccountReplies.Prepare(TicketUpdateEvidence.From(evidence, [evidence])!);
        Assert.False(job.AllowMissingTicketCreation);
        var queue = HappyFoxAccountReplies.Queue(Inventory);
        queue.Add(job);
        using var handler = new TicketHandler(reference);
        using var client = new HttpClient(handler);
        Assert.Equal(1, await HappyFoxTicketApi.PostAccountRepliesAsync(client, new("key","code"), Inventory, [evidence]));
        var row = Assert.Single(queue.Load());
        Assert.Equal("Submitted", row.State);
        Assert.Equal(closes, handler.Body.Contains("\"status\"", StringComparison.Ordinal));
        Assert.Equal(closes, handler.Body.Contains("\"assignee\":45", StringComparison.Ordinal));
        Assert.Equal(0, await HappyFoxTicketApi.PostAccountRepliesAsync(client, new("key","code"), Inventory, [evidence]));
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task UnapprovedNameChangesAndMissingReferencesDoNotPost()
    {
        var missing = HappyFoxAccountReplies.Prepare(new TicketUpdate("fresh", "sutech", "person", "Account Unlock Completed",
            "Unlocked", "", DateTimeOffset.UtcNow, "Pending", true));
        Assert.Equal("WaitingForTicket", missing.State);
        Assert.False(missing.CreateNew);
        var audit = new SecurityEventLog(Path.Combine(_folder.FullName, "security-events.jsonl"));
        var evidence = audit.Record(SecurityEventType.TicketActionReported, SecuritySeverity.Info, "suexampleowner", "testuser",
            JsonSerializer.Serialize(new TicketActionPayload("User name changed", "Name updated", "IT00013000", "test")));
        var draft = TicketUpdateEvidence.From(evidence, [])!;
        var queue = HappyFoxAccountReplies.Queue(Inventory);
        queue.Add(draft with { State = "Pending", AllowMissingTicketCreation = false });
        using var handler = new TicketHandler("IT00013000");
        using var client = new HttpClient(handler);
        Assert.Equal(0, await HappyFoxTicketApi.PostAccountRepliesAsync(client, new("key","code"), Inventory, [evidence]));
        Assert.Equal(0, handler.Posts);
        Assert.Equal("NeedsAttention", Assert.Single(queue.Load()).State);
    }

    private sealed class TicketHandler(string number) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/staff/"))
                return Json("""[{"id":34,"email":"exampleowner@contoso.example","active":true},{"id":45,"email":"tech@contoso.example","active":true}]""");
            if (path.EndsWith("/statuses/"))
                return Json("""[{"id":22,"name":"Closed","behavior":"completed"}]""");
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/ticket/13000/staff_update/", path);
                Body = await request.Content!.ReadAsStringAsync(token);
                Posts++;
            }
            return Json(JsonSerializer.Serialize(new { display_id = "#" + number, status = new { id = 22 } }));
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    public void Dispose() => _folder.Delete(recursive: true);
}

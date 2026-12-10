using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class LoanerTicketEmailTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "loaner-ticket-tests-" + Guid.NewGuid().ToString("N"));
    private string PathName => Path.Combine(_folder, "loaner-ticket-emails.json");
    private static LoanerTicketEmail Job(string id = "session-1") => new(id, "IT00012324", "John Doe", "doej", "LAB-DEVICE-81", "EXAMPLE-LOANER", "su-agent", "Jane Agent", new DateTimeOffset(2026, 11, 3, 9, 30, 0, TimeSpan.FromHours(-5)));
    private static TicketMail Mail(string subject = "Ticket IT00012324: Laptop repair", string thread = "thread-1", int hour = 10) =>
        new("mail-" + hour, "store-1", subject, "Support", thread, new DateTime(2026, 11, 3, hour, 0, 0));

    [Fact]
    public async Task ReturnCannotCreateAnotherTicketAndCanBeLinkedForReply()
    {
        var store=new LoanerTicketEmailStore(PathName);
        var assigned=Job() with {Ticket="NEW-11111111111111111111111111111111",State="Submitted"};store.Add(assigned);
        var returned=store.Add(assigned with {Id=assigned.Id+":return",EventKind="Returned",State="Pending"});
        Assert.Throws<InvalidOperationException>(()=>store.BeginNewTicket(returned,"draft",()=>throw new Exception("Must not verify or send")));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>InventoryManager.Core.Tickets.OutlookTicketUpdate.SubmitMissingLoanerTicketAsync(returned,null,store,InventoryManager.Core.Security.NullSecurityAudit.Instance,"unused"));
        Assert.Equal("Pending",store.Load().Single(e=>e.EventKind=="Returned").State);
        store.LinkActiveLoanerTicket(assigned.Id,"12846",()=>{});
        Assert.Equal("IT00012846",store.Load().Single(e=>e.EventKind=="Returned").Ticket);
        Assert.Equal("Submitted",store.Load().Single(e=>e.EventKind=="Assigned").State);
    }
    [Theory]
    [InlineData("Assigned","Sample Employee was assigned loaner LOANER-EXAMPLE.")]
    [InlineData("Returned","Sample Employee returned loaner LOANER-EXAMPLE.")]
    public void LoanerMessagesDoNotAssumeTheOriginalNeededRepairs(string kind,string headline)
    {
        var job=Job() with{Person="Sample Employee",LoanerDevice="LOANER-EXAMPLE",EventKind=kind,RepairProblem="Forgot laptop at home",PlannedRepairs="Return the loaner tomorrow"};
        var text=LoanerTicketMessage.Text(job);Assert.StartsWith(headline,text);Assert.DoesNotContain("repaired",text,StringComparison.OrdinalIgnoreCase);
        if(kind=="Assigned"){Assert.Contains("Reason for loaner\r\nForgot laptop at home",text);Assert.Contains("Additional details / next steps\r\nReturn the loaner tomorrow",text);}
    }
    [Theory]
    [InlineData("RE: [Ticket #IT00012324] Repair", "IT00012324", true)]
    [InlineData("[Ticket IT000263240]", "IT00012324", false)]
    [InlineData("[Ticket XIT00012324]", "IT00012324", false)]
    [InlineData("[Ticket IT00012324-2]", "IT00012324", false)]
    [InlineData("RE: P&T00012295 — repair", "P&T00012295", true)]
    [InlineData("Ticket #12345", "12345", true)]
    public void SubjectMustMatchWholeTicket(string subject, string ticket, bool expected) => Assert.Equal(expected, LoanerTicketMessage.Matches(subject, ticket));

    [Theory]
    [InlineData("123 notes")]
    [InlineData("123%' OR 1=1")]
    [InlineData("")]
    [InlineData("123\r\n456")]
    public void InvalidTicketCannotBecomeAQuery(string ticket) => Assert.Throws<ArgumentException>(() => LoanerTicketMessage.Ticket(ticket));

    [Fact]
    public void RepeatedMessagesInOneThreadUseLatestButDifferentThreadsRequireReview()
    {
        var first = Mail(hour: 9); var latest = Mail(hour: 11);
        Assert.Equal(latest, LoanerTicketMessage.UniqueThread([first, latest]));
        Assert.Null(LoanerTicketMessage.UniqueThread([first, Mail(thread: "different-thread")]));
        Assert.Null(LoanerTicketMessage.UniqueThread([]));
        Assert.Null(LoanerTicketMessage.UniqueThread([first, first with { StoreId = "other-mailbox" }]));
    }

    [Fact]
    public void TicketNotificationSubjectsCanDifferWhenTheyHaveTheSameReplyDestination()
    {
        var note = Mail("Private note added: pvt#IT00012324 Laptop repair", "thread-note", 11) with { ReplyAddress = "ticket@example.org" };
        var reply = Mail("New reply: Laptop repair #IT00012324", "thread-reply", 10) with { ReplyAddress = "ticket@example.org" };
        Assert.Equal(note, LoanerTicketMessage.UniqueThread([reply, note]));
        Assert.Null(LoanerTicketMessage.UniqueThread([reply, note with { ReplyAddress = "different-ticket@example.org" }]));
    }

    [Fact]
    public void FormattedReplyContainsPersonBothDevicesSignatureAndTimeWithoutHtmlInjection()
    {
        var html = LoanerTicketMessage.Html(Job() with { Person = "John <Doe>", Signature = "Jane & Agent" });
        Assert.Contains("John &lt;Doe&gt; was assigned loaner EXAMPLE-LOANER", html);
        Assert.Contains("LAB-DEVICE-81", html); Assert.Contains("Jane &amp; Agent", html); Assert.Contains("9:30 AM -05:00", html);
        var combined = LoanerTicketMessage.PrependHtml("<html><body class='mail'><p>Quoted original</p></body></html>", html);
        Assert.True(combined.IndexOf(html, StringComparison.Ordinal) < combined.IndexOf("Quoted original", StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatEnqueueNeverReopensSubmittedJob()
    {
        var store = new LoanerTicketEmailStore(PathName); store.Add(Job()); store.BeginSend(Job(), Mail(), "draft-1"); store.Submitted(Job().Id);
        Assert.Equal("Submitted", store.Add(Job()).State);
        Assert.Throws<InvalidOperationException>(() => store.BeginSend(Job(), Mail(), "draft-2"));
    }

    [Fact]
    public void TwoInstancesCannotBothClaimTheSameReply()
    {
        var first = new LoanerTicketEmailStore(PathName); var second = new LoanerTicketEmailStore(PathName); first.Add(Job());
        first.BeginSend(Job(), Mail(), "draft-1");
        Assert.Throws<InvalidOperationException>(() => second.BeginSend(Job(), Mail(), "draft-2"));
        Assert.Equal("Sending", second.Load().Single().State);
    }

    [Fact]
    public void UnknownOutcomeCannotBeAutomaticallyRetriedButMissingEmailCan()
    {
        var store = new LoanerTicketEmailStore(PathName); store.Add(Job()); store.Attention(Job().Id, "Not found");
        Assert.Equal("NeedsAttention", store.Load().Single().State);
        store.BeginSend(Job(), Mail(), "draft-1"); store.Attention(Job().Id, "COM send returned an uncertain result");
        Assert.Equal("Unknown", store.Load().Single().State);
        Assert.Throws<InvalidOperationException>(() => store.BeginSend(Job(), Mail(), "draft-2"));
    }

    [Fact]
    public void WrongTicketOrOperatorNeverStartsSubmission()
    {
        var store = new LoanerTicketEmailStore(PathName); store.Add(Job());
        Assert.Throws<InvalidOperationException>(() => store.BeginSend(Job(), Mail("Ticket IT00099999"), "draft"));
        Assert.Throws<InvalidOperationException>(() => store.BeginSend(Job() with { Actor = "another-agent" }, Mail(), "draft"));
        Assert.Equal("Pending", store.Load().Single().State);
    }

    [Fact]
    public void CorruptQueueCannotBeSilentlyOverwritten()
    {
        Directory.CreateDirectory(_folder); File.WriteAllText(PathName, "broken");
        Assert.Throws<System.Text.Json.JsonException>(() => new LoanerTicketEmailStore(PathName).Add(Job()));
        Assert.Equal("broken", File.ReadAllText(PathName));
    }

    [Fact]
    public void OlderAssignmentJobsRemainReadableAndReturnUsesSeparateSubmission()
    {
        Directory.CreateDirectory(_folder);
        var legacy=System.Text.Json.JsonSerializer.SerializeToNode(Job())!.AsObject();
        legacy.Remove("EventKind");legacy.Remove("LoanerModel");legacy.Remove("LoanerSerial");
        File.WriteAllText(PathName,"["+legacy.ToJsonString()+"]");
        var store=new LoanerTicketEmailStore(PathName);
        Assert.Equal("Assigned",store.Load().Single().EventKind);
        store.BeginSend(Job(),Mail(),"assignment-draft");store.Submitted(Job().Id);
        var returned=Job() with{Id=Job().Id+":return",EventKind="Returned"};
        store.Add(returned);store.BeginSend(returned,Mail(),"return-draft");store.Submitted(returned.Id);
        Assert.Equal(2,store.Load().Count(e=>e.State=="Submitted"));
    }

    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }
}

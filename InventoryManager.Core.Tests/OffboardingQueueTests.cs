using InventoryManager.Core.Offboarding;

namespace InventoryManager.Core.Tests;

public sealed class OffboardingQueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "offboard-queue-" + Guid.NewGuid().ToString("N"));
    private OffboardingQueueStore Store => new(Path.Combine(_dir, "queue.json"));
    private static OffboardingQueueEntry Person(string name = "person", string sid = "S-1-5-21-1-2-3-1001") => new()
    { Username = name, UserSid = sid, Ticket = "T-1", AddedBy = "suoperator", DisplayName = name };
    [Fact] public void DuplicatePeopleAcrossSessionsAreSkipped()
    {
        Assert.Equal(1, Store.Add([Person()]));
        Assert.Equal(0, Store.Add([Person("PERSON")]));
        Assert.Single(Store.Load());
    }
    [Fact] public async Task OnlyOneAdminCanClaimAndOldCompletionCannotFinishAnotherAttempt()
    {
        Store.Add([Person()]); var id = Store.Load()[0].Id;
        var attempts = await Task.WhenAll(Task.Run(() => Store.Claim(id, "admin1")), Task.Run(() => Store.Claim(id, "admin2")));
        var claim = Assert.Single(attempts.OfType<OffboardingQueueEntry>());
        Assert.False(Store.Complete(id, "wrong-token", true, "", ""));
        Assert.False(Store.Retry(id)); Assert.False(Store.Cancel(id));
        Assert.True(Store.Complete(id, claim.ClaimToken, false, "results.json", "failed"));
        Assert.Null(Store.Claim(id, "admin1"));
        Assert.True(Store.Retry(id));
        var retry = Store.Claim(id, "admin1")!;
        Assert.False(Store.Complete(id, claim.ClaimToken, true, "", "stale"));
        Assert.True(Store.Complete(id, retry.ClaimToken, true, "results2.json", "Account actions verified"));
        Assert.Equal("Accounts verified", Store.Load()[0].State);
    }
    [Fact] public void CorruptQueueIsPreservedAndNeverOverwritten()
    {
        Directory.CreateDirectory(_dir); var path = Path.Combine(_dir, "queue.json");
        File.WriteAllText(path, "invalid");
        Assert.ThrowsAny<Exception>(() => Store.Add([Person()]));
        Assert.Equal("invalid", File.ReadAllText(path));
    }
    [Fact] public void MissingIdentityOrTicketDoesNotAddAnyEntries()
    {
        var invalid = Person("other", "S-1-5-21-1-2-3-1002"); invalid.Ticket = "";
        Assert.Throws<InvalidOperationException>(() => Store.Add([Person(), invalid]));
        Assert.Empty(Store.Load());
    }
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
}

public sealed class OffboardingQueueHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "offboard-queue-hard-" + Guid.NewGuid().ToString("N"));
    private string QueuePath => Path.Combine(_dir, "queue.json");
    private OffboardingQueueStore Store => new(QueuePath);
    private static OffboardingQueueEntry Person(string name = "person", string sid = "S-1-5-21-1-2-3-1001") => new()
    { Username = name, UserSid = sid, Ticket = "T-1", AddedBy = "suoperator", DisplayName = name };

    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001", true)]
    [InlineData("S-1-5-21-100000001-100000002-100000003-1013", true)]
    [InlineData("S-1-5-21-1-2-3", false)]          // no RID
    [InlineData("S-1-5-32-544", false)]            // built-in group, not a domain user
    [InlineData("S-1-5-21-1-2-3-1001; drop", false)]
    [InlineData("s-1-5-21-1-2-3-1001", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyDomainUserSidsAreAccepted(string? sid, bool valid) =>
        Assert.Equal(valid, OffboardingQueueStore.IsValidDomainSid(sid));

    [Fact]
    public void AMalformedSidIsRejectedWhenAdding()
    {
        Assert.Throws<InvalidOperationException>(() => Store.Add([Person("x", "S-1-5-21-bad")]));
        Assert.Empty(Store.Load());
    }

    [Fact]
    public void ADamagedQueueIsRefusedAndLeftUntouched_ForDuplicateIdsUnknownStatesAndUnclaimedRunning()
    {
        Directory.CreateDirectory(_dir);
        var good = "{\"Id\":\"a\",\"Username\":\"u\",\"UserSid\":\"S-1-5-21-1-2-3-1001\",\"Ticket\":\"T\",\"State\":\"Queued\",\"AddedBy\":\"op\"}";
        var cases = new[]
        {
            "[" + good + "," + good + "]",                                                               // duplicate id
            "[" + good.Replace("\"Queued\"", "\"Bogus\"") + "]",                                         // unknown state
            "[" + good.Replace("\"Queued\"", "\"Running\"") + "]",                                       // Running with no claim
            "[" + good.Replace("S-1-5-21-1-2-3-1001", "S-1-5-32-544") + "]",                             // not a domain user SID
            "[null]",                                                                                    // empty entry
        };
        foreach (var json in cases)
        {
            File.WriteAllText(QueuePath, json);
            Assert.Throws<InvalidDataException>(() => Store.Load());
            Assert.ThrowsAny<Exception>(() => Store.Add([Person()]));
            Assert.Equal(json, File.ReadAllText(QueuePath));
        }
    }

    [Fact]
    public void AnInterruptedRunGoesToReviewWithItsClaimCleared_SoALateCompletionCannotOverwriteIt()
    {
        Store.Add([Person()]);
        var id = Store.Load()[0].Id;
        var claim = Store.Claim(id, "admin1")!;

        Assert.True(Store.MarkInterrupted(id, "admin2", "Window closed."));

        var entry = Store.Load()[0];
        Assert.Equal(OffboardingQueueStates.NeedsReview, entry.State);
        Assert.Equal("", entry.ClaimToken);
        Assert.Contains("admin1", entry.Detail);
        Assert.Contains("admin2", entry.Detail);
        Assert.False(Store.Complete(id, claim.ClaimToken, true, "late.json", "late"));   // the original window can no longer finish it
        Assert.Equal(OffboardingQueueStates.NeedsReview, Store.Load()[0].State);
        Assert.True(Store.Retry(id));                                                    // only an explicit requeue puts it back
        Assert.Equal(OffboardingQueueStates.Queued, Store.Load()[0].State);
    }

    [Fact]
    public void OnlyARunningEntryCanBeMarkedInterrupted_AndItNeedsAReviewer()
    {
        Store.Add([Person()]);
        var id = Store.Load()[0].Id;
        Assert.False(Store.MarkInterrupted(id, "admin2", ""));                           // still Queued
        Store.Claim(id, "admin1");
        Assert.Throws<InvalidOperationException>(() => Store.MarkInterrupted(id, " ", ""));
        Assert.Equal(OffboardingQueueStates.Running, Store.Load()[0].State);
    }

    [Fact]
    public void AVerifiedPersonCanBeQueuedAgainLater_ButNotWhileTheyAreStillQueuedOrRunning()
    {
        Store.Add([Person()]);
        var id = Store.Load()[0].Id;
        Assert.Equal(0, Store.Add([Person()]));                                          // queued
        var claim = Store.Claim(id, "admin1")!;
        Assert.Equal(0, Store.Add([Person()]));                                          // running
        Store.Complete(id, claim.ClaimToken, true, "r.json", "ok");
        Assert.Equal(1, Store.Add([Person()]));                                          // verified earlier -> a new entry is allowed
    }

    [Fact]
    public void TheAddedByOperatorIsKeptExactlyAsQueued()
    {
        Store.Add([Person()]);
        var id = Store.Load()[0].Id;
        Store.Claim(id, "someone-else");
        Store.MarkInterrupted(id, "reviewer", "");
        Store.Retry(id);
        Assert.Equal("suoperator", Store.Load()[0].AddedBy);
    }

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
}

public class OffboardingLaunchArgumentsTests
{
    private static string ValueAfter(IReadOnlyList<string> args, string name) => args[args.ToList().IndexOf(name) + 1];

    [Fact]
    public void AQueuedLaunchPassesTheQueuedTicketTheUserTheIdentityAndTheResultFile()
    {
        var args = OffboardingLaunchArguments.Build("jsmith", "S-1-5-21-1-2-3-1001", " P&T00012295 ", @"C:\logs\session.json", @"C:\logs\UserAccess");

        Assert.Equal("jsmith", ValueAfter(args, "-PrefillSearch"));
        Assert.Equal("S-1-5-21-1-2-3-1001", ValueAfter(args, "-ExpectedSid"));
        Assert.Equal("P&T00012295", ValueAfter(args, "-PrefillTicket"));
        Assert.Equal(@"C:\logs\session.json", ValueAfter(args, "-ResultFile"));
        Assert.Equal(@"C:\logs\UserAccess", ValueAfter(args, "-AccessReportDirectory"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnOrdinaryWindowGetsAnEmptyTicket_SoItsTicketBoxStaysBlank(string? ticket)
    {
        var args = OffboardingLaunchArguments.Build("jsmith", "S-1-5-21-1-2-3-1001", ticket, "s.json", "a");

        Assert.Equal("", ValueAfter(args, "-PrefillTicket"));
        Assert.DoesNotContain(args, a => a.Contains("TestMode", StringComparison.OrdinalIgnoreCase));   // Test Mode stays the script's own default (on)
    }
}

public sealed class OffboardingQueueClearTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "offboard-queue-clear-" + Guid.NewGuid().ToString("N"));
    private OffboardingQueueStore Store => new(Path.Combine(_dir, "queue.json"));
    private static OffboardingQueueEntry Person(string name, int n) => new()
    { Username = name, UserSid = $"S-1-5-21-1-2-3-{1000 + n}", Ticket = "T-1", AddedBy = "suoperator", DisplayName = name };

    /// <summary>verified, cancelled, needs-review, queued and running - one of each.</summary>
    private void Seed()
    {
        Store.Add([Person("verified", 1), Person("cancelled", 2), Person("review", 3), Person("queued", 4), Person("running", 5)]);
        string Id(string user) => Store.Load().Single(e => e.Username == user).Id;
        var v = Store.Claim(Id("verified"), "a")!; Store.Complete(v.Id, v.ClaimToken, true, "r.json", "ok");
        Store.Cancel(Id("cancelled"));
        var r = Store.Claim(Id("review"), "a")!; Store.Complete(r.Id, r.ClaimToken, false, "r.json", "failed");
        Store.Claim(Id("running"), "a");
    }

    [Fact]
    public void ClearFinished_RemovesOnlyVerifiedAndCancelled()
    {
        Seed();

        var removed = Store.ClearFinished();

        Assert.Equal(["cancelled", "verified"], removed.Select(e => e.Username).OrderBy(x => x).ToArray());
        Assert.Equal(["queued", "review", "running"], Store.Load().Select(e => e.Username).OrderBy(x => x).ToArray());
        Assert.Equal(OffboardingQueueStates.Running, Store.Load().Single(e => e.Username == "running").State);
    }

    [Fact]
    public void ClearAllExceptRunning_KeepsOnlyTheRunningEntry_AndItsClaim()
    {
        Seed();
        var claim = Store.Load().Single(e => e.Username == "running").ClaimToken;

        var removed = Store.ClearAllExceptRunning();

        Assert.Equal(4, removed.Count);
        var left = Assert.Single(Store.Load());
        Assert.Equal("running", left.Username);
        Assert.Equal(claim, left.ClaimToken);                 // the open window can still finish it
        Assert.True(Store.Complete(left.Id, claim, true, "r.json", "ok"));
    }

    [Fact]
    public void ClearingAnEmptyOrMissingQueue_RemovesNothing_AndAClearedPersonCanBeQueuedAgain()
    {
        Assert.Empty(Store.ClearFinished());
        Assert.Empty(Store.ClearAllExceptRunning());
        Store.Add([Person("again", 9)]);
        Store.ClearAllExceptRunning();
        Assert.Equal(1, Store.Add([Person("again", 9)]));
    }

    [Fact]
    public void ADamagedQueueIsNotClearedOrOverwritten()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "queue.json"), "not json");
        Assert.ThrowsAny<Exception>(() => Store.ClearFinished());
        Assert.ThrowsAny<Exception>(() => Store.ClearAllExceptRunning());
        Assert.Equal("not json", File.ReadAllText(Path.Combine(_dir, "queue.json")));
    }

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
}

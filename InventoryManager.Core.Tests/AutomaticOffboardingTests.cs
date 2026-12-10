using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Persistence;
namespace InventoryManager.Core.Tests;

public sealed class AutomaticOffboardingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "automatic-offboarding-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ScheduledTerminationStore _store;
    private readonly DateTime _now = DateTime.UtcNow;
    public AutomaticOffboardingTests() { Directory.CreateDirectory(_dir); _store = new(Path.Combine(_dir, "queue.json")); }
    public void Dispose() => Directory.Delete(_dir, true);
    private ScheduledTermination Add(DateTime? due = null)
    {
        var entry = new ScheduledTermination { Username = "testuser", ScheduledBy = "suoperator", Ticket = "TEST", DueAtUtc = due ?? _now,
            AutomaticPlan = new() { UserSid = "S-1-5-21-1-2-3-1001", MachineName = "TESTPC", WindowsUser = "DOMAIN\\operator", Steps = ["DisableAD"] } };
        return _store.Add(entry)!;
    }
    private ScheduledTermination? Start(string id, DateTime? time = null) => _store.TryStartAutomatic(id, "suoperator", "TESTPC", "DOMAIN\\operator", time ?? _now);
    [Fact] public void NoEarlyRunAndNoOtherHostOrIdentity()
    {
        var entry = Add(_now.AddMinutes(1));
        Assert.Null(Start(entry.Id));
        Assert.Null(_store.TryStartAutomatic(entry.Id, "other", "TESTPC", "DOMAIN\\operator", _now.AddMinutes(1)));
        Assert.Null(_store.TryStartAutomatic(entry.Id, "suoperator", "OTHERPC", "DOMAIN\\operator", _now.AddMinutes(1)));
        Assert.Null(_store.TryStartAutomatic(entry.Id, "suoperator", "TESTPC", "DOMAIN\\other", _now.AddMinutes(1)));
        Assert.NotNull(Start(entry.Id, _now.AddMinutes(1)));
    }
    [Fact] public async Task TwoInstancesCannotExecuteTheSamePlan()
    {
        var entry = Add();
        var other = new ScheduledTerminationStore(_store.FilePath);
        var results = await Task.WhenAll(Task.Run(() => Start(entry.Id)), Task.Run(() => other.TryStartAutomatic(entry.Id, "suoperator", "TESTPC", "DOMAIN\\operator", _now)));
        Assert.Single(results.Where(r => r is not null));
        Assert.Null(Start(entry.Id, _now.AddHours(5)));
        Assert.False(_store.Cancel(entry.Id, "suoperator", _now, "cancel"));
        Assert.False(_store.Reschedule(entry.Id, _now.AddHours(1), "TEST", ""));
        Assert.Null(_store.Add(new ScheduledTermination { Username = "TESTUSER" }));
    }
    [Fact] public void MissedScheduleRequiresExplicitReview()
    {
        var entry = Add(_now.AddMinutes(-6));
        Assert.Null(Start(entry.Id));
        Assert.Equal(ScheduledTerminationState.NeedsReview, _store.Load().Single().State);
        Assert.Empty(ScheduledTerminationRules.DueForPrompt(_store.Load(), "suoperator", _now));
    }
    [Fact] public void FailedRunCannotReplayAndOldCompletionCannotFinishNewRun()
    {
        var entry = Add();
        var first = Start(entry.Id)!;
        Assert.True(_store.FinishAutomatic(entry.Id, first.RunId, "suoperator", _now, false, "failed", "results.json"));
        Assert.Null(Start(entry.Id));
        Assert.Equal(ScheduledTerminationState.NeedsReview, _store.Load().Single().State);
        Assert.True(_store.Reschedule(entry.Id, _now.AddMinutes(1), "TEST2", "Reviewed", first.AutomaticPlan));
        var second = Start(entry.Id, _now.AddMinutes(1))!;
        Assert.False(_store.FinishAutomatic(entry.Id, first.RunId, "suoperator", _now, true, "stale", ""));
        Assert.True(_store.FinishAutomatic(entry.Id, second.RunId, "suoperator", _now, true, "done", "results2.json"));
        Assert.Equal(ScheduledTerminationState.Completed, _store.Load().Single().State);
    }
    [Fact] public void ManualClaimsAndPromptsCannotExecuteAutomaticPlans()
    {
        var entry = Add();
        Assert.False(_store.TryClaim(entry.Id, "suoperator", _now));
        Assert.Empty(ScheduledTerminationRules.DueForPrompt(_store.Load(), "suoperator", _now));
        Assert.Null(_store.CompletePendingForUser("testuser", "suoperator", _now, "manual run"));
    }
    [Fact] public void RejectsMissingManagerUnknownActionsAndConflictingArchiveOptions()
    {
        Assert.Throws<InvalidOperationException>(() => AutomaticOffboardingActions.Validate(new() { Steps = ["ForwardMail"] }));
        Assert.Throws<InvalidOperationException>(() => AutomaticOffboardingActions.Validate(new() { Steps = ["Unknown"] }));
        Assert.Throws<InvalidOperationException>(() => AutomaticOffboardingActions.Validate(new() { Steps = ["ArchiveOneDrive", "OneDriveAccess"], Manager = "manager@example.test" }));
        Assert.Throws<InvalidOperationException>(() => AutomaticOffboardingActions.Validate(new() { Steps = ["ArchiveOneDrive"] }));
        Assert.Throws<InvalidOperationException>(() => AutomaticOffboardingActions.Validate(new() { Steps = ["OneDriveAccess"], Manager = "manager@example.test" }));
    }
    [Fact] public void InterruptedRunRequiresReviewButLiveRunRemainsLocked()
    {
        var entry = Add();
        var running = Start(entry.Id)!;
        _store.RecoverInterruptedAutomaticRuns("TESTPC", "DOMAIN\\operator");
        Assert.Equal(ScheduledTerminationState.Running, _store.Load().Single().State);
        running.ExecutionProcessId = int.MaxValue;
        File.WriteAllText(_store.FilePath, System.Text.Json.JsonSerializer.Serialize(new[] { running }));
        _store.RecoverInterruptedAutomaticRuns("TESTPC", "DOMAIN\\operator");
        Assert.Equal(ScheduledTerminationState.NeedsReview, _store.Load().Single().State);
        Assert.Null(Start(entry.Id));
    }
}

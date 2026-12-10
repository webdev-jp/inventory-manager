using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public sealed class TicketUpdateTests : IDisposable
{
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"ticket-update-tests-"+Guid.NewGuid().ToString("N"));
    private TicketUpdateStore Store=>new(Path.Combine(_folder,"updates.json"));
    private static SecurityEvent Event(SecurityEventType type,string detail,string actor="suagent",string target="person",string at="2026-11-10T15:00:00Z")=>new(at,actor,"PC1",type,SecuritySeverity.Info,target,detail);
    private static TicketUpdate Job()=>new("event-1","suagent","person","Password reset","Reset confirmed.","IT00012484",DateTimeOffset.UtcNow,"Pending",Machine:"PC1");
    [Fact]
    public void ReplayingATicketBatchDoesNotRewriteTheSharedQueue()
    {
        var store = Store;
        var repair = Job() with { Id = "repair-note", Ticket = "", State = "WaitingForTicket", AllowMissingTicketCreation = false };
        var another = Job() with { Id = "another" };
        store.AddRange([repair, another]);
        var path = Path.Combine(_folder, "updates.json");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        var savedAt = File.GetLastWriteTimeUtc(path);

        store.AddRange([repair, another]);
        store.Add(another);
        Assert.Equal(savedAt, File.GetLastWriteTimeUtc(path));
        Assert.Equal(2, store.Load().Count);

        store.AddRange([repair with { Ticket = "IT00012484" }, another]);
        var rows = store.Load();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Pending", rows.Single(row => row.Id == repair.Id).State);
        Assert.Equal("IT00012484", rows.Single(row => row.Id == repair.Id).Ticket);
        Assert.NotEqual(savedAt, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task QueueReplacementRetriesWhenAnotherSessionIsReading()
    {
        var store = Store;
        var first = Job();
        store.Add(first);
        var path = Path.Combine(_folder, "updates.json");
        Task writer;
        using (var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            writer = Task.Run(() => store.AddRange([first with { Id = "new" }]));
            // Wait until the write has been staged. The reader can then release its handle.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (!Directory.EnumerateFiles(_folder, "*.tmp").Any())
                await Task.Delay(10, timeout.Token);
            var prior = System.Text.Json.JsonSerializer.Deserialize<List<TicketUpdate>>(snapshot)!;
            Assert.Equal(first, Assert.Single(prior));
        }
        await writer;
        Assert.Equal(2, store.Load().Count);
    }

    [Fact]
    public void EmailPauseBlocksClaimAndPreservesQueuedMessage()
    {
        var job=Job();Store.Add(job);
        var marker=Path.Combine(_folder,"ticket-emails.paused");File.WriteAllText(marker,"Operator paused emails");
        Assert.Throws<InvalidOperationException>(()=>Store.Begin(job,"draft"));
        Assert.Equal("Pending",Store.Load().Single().State);
        File.Delete(marker);Store.Begin(job,"draft");
        Assert.Equal("Sending",Store.Load().Single().State);
    }
    [Fact]
    public async Task IncompleteOffboardingCannotQueueOrResolveEmail()
    {
        var payload=new TicketActionPayload("Account offboarding","Offboarding for person is not yet complete.","12823");
        Assert.Null(TicketUpdateEvidence.From(Event(SecurityEventType.TicketActionReported,System.Text.Json.JsonSerializer.Serialize(payload)),[]));
        var searched=false;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.ResolveAsync(Job() with {Action=payload.Action,Summary=payload.Summary},()=>{searched=true;return Task.FromResult<IReadOnlyList<TicketMail>>([]);}));
        Assert.False(searched);
    }
    [Fact]
    public void PartialUndoDoesNotSendSuccessEmailAndTargetSuppressionSurvivesGlobalResume()
    {
        Assert.Null(TicketUpdateEvidence.From(Event(SecurityEventType.OffboardingUndone,"Partial restore") with {Severity=SecuritySeverity.Warning},[]));
        var job=Job() with {Target="HanK"};Store.Add(job);
        File.WriteAllText(Path.Combine(_folder,"ticket-email-suppressed-users.json"),"[\"hank\"]");
        Assert.Throws<InvalidOperationException>(()=>Store.Begin(job,"draft"));
        Assert.Equal("Pending",Store.Load().Single().State);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NameChangeTicketDraftWaitsForManualPushAndReplaysCannotResubmit(bool create)
    {
        var payload=new TicketActionPayload("User name changed","Approved name update.",create?TicketRequirement.NewRequest():"12484","identity-fingerprint");
        var source=Event(SecurityEventType.TicketActionReported,System.Text.Json.JsonSerializer.Serialize(payload));
        var job=TicketUpdateEvidence.From(source,[])!;
        Assert.Equal("WaitingForTicket",job.State);Assert.Equal("identity-fingerprint",job.ApprovalFingerprint);
        Store.Add(job);Assert.Empty(Store.Load().Where(r=>r.State=="Pending"));
        Store.Configure(job.Id,job.Actor,job.Ticket,job.CreateNew);var approved=Store.Load().Single();Assert.Equal("Pending",approved.State);
        Assert.True(approved.OperatorApproved);Store.HoldUnapprovedNameChanges(job.Actor,job.Machine);Assert.Equal("Pending",Store.Load().Single().State);
        Store.Add(job);Assert.Equal("Pending",Store.Load().Single().State);
        Store.Begin(approved,"draft");Store.Submitted(approved.Id,"operator@example.org");
        Assert.Throws<InvalidOperationException>(()=>Store.Configure(approved.Id,approved.Actor,approved.Ticket,approved.CreateNew));
        Assert.Single(Store.Load());
    }
    [Fact]
    public void LegacyPendingNameUpdatesAreHeldButOtherTasksRemainPending()
    {
        var name=Job() with{Action="User name changed"};var other=Job() with{Id="other"};Store.Add(name);Store.Add(other);
        Store.HoldUnapprovedNameChanges(name.Actor,name.Machine);
        Assert.Equal("WaitingForTicket",Store.Load().Single(r=>r.Id==name.Id).State);Assert.Equal("Pending",Store.Load().Single(r=>r.Id==other.Id).State);
    }
    [Fact]
    public async Task UnapprovedNameUpdateCannotReachOutlookEvenWithAPendingState()
    {
        var job=Job() with{Action="User name changed"};var mail=new TicketMail("id","store","Ticket IT00012484","helpdesk","thread",DateTime.Now,"helpdesk@example.org");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.SubmitChosenAsync(job,mail,null,Store,NullSecurityAudit.Instance));
    }

    [Fact]
    public void PasswordResultUsesMatchingRequestAndOnlyVerifiedFlagsWithoutSensitiveDetail()
    {
        var request=Event(SecurityEventType.PasswordResetRequested,"Ticket/reason: 12484. SecretPassword=DO-NOT-EMAIL",at:"2026-11-10T14:59:59Z");
        var completed=Event(SecurityEventType.PasswordResetCompleted,"Password reset confirmed. Unlock confirmed: True. Change at next sign-in applied: False. Error payload SECRET-TOKEN");
        var job=TicketUpdateEvidence.From(completed,[request,completed])!;
        Assert.Equal("IT00012484",job.Ticket);Assert.False(job.CreateNew);
        var body=TicketUpdateEvidence.Body(job);Assert.Contains("unlock confirmed: Yes",body);Assert.Contains("sign-in applied: No",body);
        Assert.DoesNotContain("SECRET",body);Assert.DoesNotContain("DO-NOT-EMAIL",body);Assert.Equal("PC1",job.Machine);
    }
    [Fact]
    public void OtherOperatorsRequestCannotAttachItsTicket()
    {
        var request=Event(SecurityEventType.AccountUnlockRequested,"ticket IT00012484",actor:"other");
        var job=TicketUpdateEvidence.From(Event(SecurityEventType.AccountUnlockCompleted,"Confirmed"),[request])!;
        Assert.Empty(job.Ticket);Assert.False(job.CreateNew);Assert.Equal("WaitingForTicket",job.State);
    }
    [Theory]
    [InlineData(SecurityEventType.LoginSuccess)]
    [InlineData(SecurityEventType.PersonRecordOpened)]
    [InlineData(SecurityEventType.AccessViewerOpened)]
    [InlineData(SecurityEventType.TicketUpdateSubmitted)]
    [InlineData(SecurityEventType.InventoryFieldChanged)]
    public void ReadOnlyAndEmailAuditEventsNeverGenerateTicketLoops(SecurityEventType type)=>Assert.Null(TicketUpdateEvidence.From(Event(type,"ticket IT00012484"),[]));

    [Fact]
    public void DistributionUpdateReportsPendingSynchronizationInsteadOfCloudRemoval()
    {
        var job=TicketUpdateEvidence.From(Event(SecurityEventType.DistributionMembershipCompleted,"Remove distribution membership staff@example.org (id), source AD synchronized. AD accepted the update; Exchange visibility awaits directory synchronization."),[])!;
        Assert.Contains("staff@example.org",job.Summary);Assert.Contains("awaiting directory synchronization",job.Summary);
    }
    [Fact]
    public void QueueDeduplicatesReplayedAuditEventsAndRejectsDoubleClaim()
    {
        var job=Job();Store.Add(job);Store.Add(job);Assert.Single(Store.Load());
        Store.Begin(job,"draft");Assert.Throws<InvalidOperationException>(()=>Store.Begin(job,"duplicate"));
        Assert.Equal("Sending",Store.Load()[0].State);
    }
    [Fact]
    public void UncertainAndSubmittedJobsCannotBeRetriedOrCancelled()
    {
        var job=Job();Store.Add(job);Store.Begin(job,"draft");Store.Attention(job.Id,"Send outcome uncertain");
        Assert.Equal("Unknown",Store.Load()[0].State);
        Assert.Throws<InvalidOperationException>(()=>Store.Configure(job.Id,job.Actor,"12484",false));
        Assert.Throws<InvalidOperationException>(()=>Store.Cancel(job.Id,job.Actor));
        var second=job with{Id="event-2"};Store.Add(second);Store.Begin(second,"draft2");Store.Submitted(second.Id,"operator@example.org");
        Assert.Throws<InvalidOperationException>(()=>Store.Configure(second.Id,second.Actor,"12484",false));
        Store.Attention(second.Id,"late error");Assert.Equal("Submitted",Store.Load().Single(j=>j.Id==second.Id).State);
    }
    [Fact]
    public void ChangedTicketPreventsSubmissionOfStalePreparedReply()
    {
        var job=Job();Store.Add(job);Store.Configure(job.Id,job.Actor,"12485",false);
        Assert.Throws<InvalidOperationException>(()=>Store.Begin(job,"draft"));
        Assert.Equal("IT00012485",Store.Load()[0].Ticket);
    }
    [Fact]
    public void SuppliedNumberStillSearchesExistingTicketWhenCreateIsChecked()
    {
        var job=Job();Store.Add(job);Store.Configure(job.Id,job.Actor,"12484",true);
        Assert.Equal("IT00012484",Store.Load()[0].Ticket);Assert.False(Store.Load()[0].CreateNew);
    }
    [Fact]
    public void BrokenQueueIsNotReplaced()
    {
        Directory.CreateDirectory(_folder);var path=Path.Combine(_folder,"updates.json");File.WriteAllText(path,"broken");
        Assert.ThrowsAny<Exception>(()=>Store.Add(Job()));Assert.Equal("broken",File.ReadAllText(path));
    }
    private static OffboardingSessionRecord Session(bool test=false,string result="Verified")=>new(){SchemaVersion=2,Runs=[new(){SamAccountName="person",UserSid="S-1-5-21-1-2-3-1001",ObjectGuid=Guid.NewGuid().ToString(),PlanHash="offline-plan",TestMode=test,Ticket="12484",StartedAt="2026-11-10T15:00:00Z",CompletedAt="2026-11-10T15:01:00Z",PlannedSteps=["DisableAD"],Steps=[new(){Id="DisableAD",Result=result,Error="SECRET-TOKEN"}]}]};
    [Fact]
    public void DetailedOffboardingEmailUsesVerifiedMailboxAndSafeDeviceFieldsOnly()
    {
        var session=Session();
        session.Runs[0].AccountInformation=new(){DisplayName="Test Person",Email="person@example.org",MailboxVerified=true,
            MailboxType="SharedMailbox",ForwardingEnabled=true,ForwardingTo="manager@example.org",DeliverToMailboxAndForward=true};
        var device=new InventoryManager.Core.Models.InventoryItem{Id=1,DeviceName="LAPTOP-1",Username="person",Description="PRIVATE-NOTE"};
        device["Model"]="Latitude 5430";device["SerialNumber"]="SERIAL-123";
        var payload=TicketUpdateEvidence.Offboarding(session,"person","S-1-5-21-1-2-3-1001",[device])!;
        var body=payload.Summary;
        Assert.Contains("Account Information",body);Assert.Contains("LAPTOP-1",body);Assert.Contains("Latitude 5430",body);Assert.Contains("SERIAL-123",body);
        Assert.Contains("Shared mailbox: Yes",body);Assert.Contains("Enabled to manager@example.org",body);Assert.Contains("Keep a copy in this mailbox: Yes",body);
        Assert.DoesNotContain("SECRET",body);Assert.DoesNotContain("PRIVATE-NOTE",body);Assert.DoesNotContain("returned",body,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnverifiedMailboxSnapshotCannotClaimSharedConversionOrForwarding()
    {
        var session=Session();session.Runs[0].AccountInformation=new(){MailboxVerified=false,MailboxType="SharedMailbox",ForwardingEnabled=true,ForwardingTo="unverified@example.org"};
        var payload=TicketUpdateEvidence.Offboarding(session,"person","S-1-5-21-1-2-3-1001",[])!;
        Assert.Contains("Shared mailbox: Not verified",payload.Summary);Assert.DoesNotContain("unverified@example.org",payload.Summary);
        Assert.DoesNotContain("Shared mailbox: Yes",payload.Summary);
    }
    [Fact]
    public void OffboardingDoesNotInferPhysicalReturnsOrExposeErrors()
    {
        var payload=TicketUpdateEvidence.Offboarding(Session(),"person","S-1-5-21-1-2-3-1001")!;
        Assert.StartsWith("Offboarding for person has been successfully completed.",payload.Summary);
        var job=Job() with{Action=payload.Action,Summary=payload.Summary};Assert.StartsWith("Offboarding has been completed for user person by IT administrator suagent on ",TicketUpdateEvidence.Body(job));
        Assert.DoesNotContain("SECRET",payload.Summary);
        var incomplete=TicketUpdateEvidence.Offboarding(Session(result:"Failed"),"person","S-1-5-21-1-2-3-1001")!;
        Assert.Null(incomplete);
    }
    [Fact]
    public void UpdateIdentifiersAreNotIncludedInAnyEmailBody()
    {
        Assert.DoesNotContain("InventoryApp update ID",TicketUpdateEvidence.Body(Job()));
        Assert.DoesNotContain(Job().Id,TicketUpdateEvidence.Body(Job()));
        var legacy=Job() with{Action="Account offboarding",Summary="Account offboarding completed successfully for person.\r\nOld verbose step list"};
        Assert.StartsWith("Offboarding has been completed for user person by IT administrator suagent on ",TicketUpdateEvidence.Body(legacy));
    }
    [Theory]
    [InlineData("2026-12-01T18:05:06Z","12/01/2026 1:05:06 PM")]
    [InlineData("2026-07-01T04:05:06Z","07/01/2026 12:05:06 AM")]
    public void OffboardingMessageUsesOperatorAndEasternTwelveHourTime(string timestamp,string expected)
    {
        var job=Job() with {Action="Account offboarding",Actor="suexampleowner",Target="sampleu",
            Summary="Offboarding for sampleu has been successfully completed.\r\n\r\nAccount Information\r\nOld details",
            At=DateTimeOffset.Parse(timestamp)};
        Assert.Equal($"Offboarding has been completed for user sampleu by IT administrator suexampleowner on {expected}.",TicketUpdateEvidence.Body(job));
        Assert.Throws<InvalidOperationException>(()=>TicketUpdateEvidence.Body(job with {Summary="Offboarding for sampleu is not yet complete."}));
    }
    [Fact]
    public void TestRunsAndWrongIdentitiesNeverProduceOffboardingSuccessEmail()
    {
        Assert.Null(TicketUpdateEvidence.Offboarding(Session(test:true),"person","S-1-5-21-1-2-3-1001"));
        Assert.Null(TicketUpdateEvidence.Offboarding(Session(),"other","S-1-5-21-1-2-3-1001"));
        var mismatch=TicketUpdateEvidence.Offboarding(Session(),"person","S-1-5-21-1-2-3-9999");
        Assert.True(mismatch is null||!mismatch.Summary.Contains("successfully"));
    }
    [Fact]
    public void LoanerNewTicketFallbackUsesSameDurableClaimAndGuard()
    {
        var queue=new LoanerTicketEmailStore(Path.Combine(_folder,"loaner.json"));
        var loan=new LoanerTicketEmail("loan","IT00012484","Person","person","ORIGINAL","LOANER","suagent","Agent",DateTimeOffset.UtcNow);
        queue.Add(loan);Assert.Throws<InvalidOperationException>(()=>queue.BeginNewTicket(loan,"draft",()=>throw new InvalidOperationException("stale assignment")));
        Assert.Equal("Pending",queue.Load()[0].State);
        queue.BeginNewTicket(loan,"draft",()=>{});queue.Submitted(loan.Id);
        Assert.Throws<InvalidOperationException>(()=>queue.BeginNewTicket(loan,"duplicate",()=>{}));
    }
    [Fact]
    public async Task CompletedEmptySearchAllowsNewTicketButSearchFailureDoesNot()
    {
        Assert.Null(await OutlookTicketUpdate.ResolveAsync(Job(),()=>Task.FromResult<IReadOnlyList<TicketMail>>([])));
        await Assert.ThrowsAsync<TimeoutException>(()=>OutlookTicketUpdate.ResolveAsync(Job(),()=>throw new TimeoutException("Search incomplete")));
    }
    [Fact]
    public async Task AmbiguousReplyDestinationsDoNotFallBackToNewTicket()
    {
        var first=new TicketMail("1","store","Ticket IT00012484","Helpdesk","1",DateTime.Now,"first@example.org");
        var second=first with{EntryId="2",ReplyAddress="other@example.org"};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.ResolveAsync(Job(),()=>Task.FromResult<IReadOnlyList<TicketMail>>([first,second])));
    }
    [Fact]
    public async Task NoNumberCreatesNewTicketWithoutSearchingForAnEmptyString()
    {
        var job=Job() with{Ticket="",CreateNew=true};
        Assert.Null(await OutlookTicketUpdate.ResolveAsync(job,()=>throw new InvalidOperationException("Should not search")));
    }
    [Fact]
    public async Task ExistingTicketUsesNewestNotificationAtSameVerifiedReplyDestination()
    {
        var first=new TicketMail("1","store","Ticket IT00012484","Helpdesk","1",DateTime.Now.AddMinutes(-1),"ticket@example.org");
        var latest=first with{EntryId="2",Received=DateTime.Now};
        Assert.Equal(latest,await OutlookTicketUpdate.ResolveAsync(Job(),()=>Task.FromResult<IReadOnlyList<TicketMail>>([first,latest])));
    }
    private static TicketUpdate OnboardingMail(string id)=>new(id,"suagent","person","Onboarding Completed","Completed.","",DateTimeOffset.Parse("2026-11-10T15:00:00Z"),"Pending",true,Machine:"PC1",EpisodeKey:"onboarding:episode1",EpisodeStartedUtc:"2026-11-10T14:59:00Z");
    [Fact]
    public void OnboardingRetryAfterSubmissionWaitsForExistingTicketInsteadOfCreatingAnother()
    {
        var first=OnboardingMail("first");Store.Add(first);Store.Begin(first,"draft");Store.Submitted(first.Id,"operator@example.org");
        Store.Add(OnboardingMail("retry") with{At=first.At.AddMinutes(2)});
        var retry=Store.Load().Single(r=>r.Id=="retry");
        Assert.False(retry.CreateNew);Assert.False(retry.AllowMissingTicketCreation);Assert.Equal("WaitingForTicket",retry.State);
        Assert.Throws<InvalidOperationException>(()=>Store.Configure(retry.Id,"suagent","",true));
        Store.Configure(retry.Id,"suagent","12484",false);
        Assert.Equal("IT00012484",Store.Load().Single(r=>r.Id==retry.Id).Ticket);
    }
    [Fact]
    public void PendingOnboardingOutcomesAreConsolidatedBeforeFirstSend()
    {
        var first=OnboardingMail("first");Store.Add(first);
        Store.Add(OnboardingMail("success") with{At=first.At.AddMinutes(1),Action="Onboarding Completed",Summary="Completed."});
        var pending=Assert.Single(Store.Load().Where(r=>r.State=="Pending"));
        Assert.Equal("Completed.",pending.Summary);Assert.True(pending.CreateNew);
        Assert.Equal("Cancelled",Store.Load().Single(r=>r.Id=="success").State);
    }
    [Fact]
    public void ExistingSubmittedLegacyOnboardingEmailIsAdoptedForDeduplication()
    {
        var legacy=OnboardingMail("old") with{EpisodeKey="",EpisodeStartedUtc=""};Store.Add(legacy);Store.Begin(legacy,"draft");Store.Submitted(legacy.Id,"operator@example.org");
        Store.Add(OnboardingMail("retry") with{At=legacy.At.AddMinutes(1)});
        Assert.Equal("onboarding:episode1",Store.Load().Single(r=>r.Id=="old").EpisodeKey);
        Assert.Equal("WaitingForTicket",Store.Load().Single(r=>r.Id=="retry").State);
    }
    [Fact]
    public async Task OnboardingFollowupNeverFallsBackToAnotherNewTicket()
    {
        var followup=OnboardingMail("retry") with{Ticket="IT00012484",CreateNew=false,AllowMissingTicketCreation=false};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>OutlookTicketUpdate.ResolveAsync(followup,()=>Task.FromResult<IReadOnlyList<TicketMail>>([])));
        var mail=new TicketMail("1","store","Ticket IT00012484","Helpdesk","1",DateTime.Now,"ticket@example.org");
        Assert.Equal(mail,await OutlookTicketUpdate.ResolveAsync(followup,()=>Task.FromResult<IReadOnlyList<TicketMail>>([mail])));
    }
    [Fact]
    public void OnboardingEpisodeRemainsStableAcrossAttempts()
    {
        var id="33333333333343338333333333333333";
        var start=Event(SecurityEventType.OnboardingStarted,"Queued onboarding attempt "+id,at:"2026-11-10T14:59:00Z");
        var retry=Event(SecurityEventType.OnboardingStarted,"Queued onboarding attempt "+id,at:"2026-11-10T15:01:00Z");
        var failed=Event(SecurityEventType.OnboardingFailed,"Queued onboarding incomplete.",at:"2026-11-10T15:02:00Z");
        var result=TicketUpdateEvidence.From(failed,[start,retry,failed])!;
        Assert.Equal("onboarding-failure:onboarding:"+id,result.EpisodeKey);Assert.Equal(start.TimestampUtc,result.EpisodeStartedUtc);
    }
    public void Dispose(){if(Directory.Exists(_folder))Directory.Delete(_folder,true);}
}

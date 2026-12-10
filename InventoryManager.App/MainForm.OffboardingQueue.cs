using InventoryManager.App.Dialogs;
using InventoryManager.Core;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private OffboardingQueueStore OffboardingQueue => new(Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "offboarding-queue.json"));
    private readonly Queue<string> _offboardingBatch = new();
    private OffboardingQueueEntry? _queuedOffboarding;
    private bool _launchingQueuedOffboarding;

    private void AddPeopleToOffboardingQueue()
    {
        if(!OwnerToolsVisible)return;
        try
        {
            var people = _gridPeople.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<PersonSummary>()
                .Where(p => !string.IsNullOrWhiteSpace(p.Username)).DistinctBy(p => p.Username, StringComparer.OrdinalIgnoreCase).ToList();
            if (people.Count == 0) return;
            using var ticketScope = InventoryManager.Core.Tickets.TicketRequirement.Begin();
            var ticket = InventoryManager.Core.Tickets.TicketRequirement.Current;
            var entries = new List<OffboardingQueueEntry>();
            foreach (var person in people)
            {
                if (HoneytokenPolicy.IsHoneytokenUser(person.Username))
                {
                    _audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, _suUsername, person.Username,
                        $"Adding honeytoken account '{person.Username}' to the offboarding queue was refused; nothing was queued.");
                    MessageBox.Show(this, $"'{person.Username}' is a monitored decoy account. This attempt has been logged and alerted. Nothing was queued.", "Offboarding queue", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                if (RefuseIfProtectedAccount(person.Username, "Add to offboarding queue")) return;
                entries.Add(new()
                {
                    Username = person.Username,
                    UserSid = _adService.GetUserSid(person.Username) ?? throw new InvalidOperationException("AD identity unavailable: " + person.Username),
                    DisplayName = $"{person.LastName}, {person.FirstName}", Ticket = ticket, AddedBy = _suUsername,
                });
            }
            var queue = OffboardingQueue;
            var before = queue.Load().Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var count = queue.Add(entries);
            foreach (var added in queue.Load().Where(e => !before.Contains(e.Id)))
                _audit.Record(SecurityEventType.OffboardingQueueAdded, SecuritySeverity.Info, _suUsername, added.Username,
                    $"Queued for offboarding by {_suUsername}; ticket {added.Ticket}; identity {added.UserSid}. No accounts changed.");
            Log($"Offboarding queue: added {count} of {entries.Count} people ({entries.Count - count} already queued). Ticket {ticket}. No accounts changed.");
            ShowOffboardingQueue();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Offboarding queue", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void ShowOffboardingQueue()
    {
        using var dialog = new OffboardingQueueDialog(OffboardingQueue, m => Log(m), _audit, _suUsername, id => _queuedOffboarding?.Id == id);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (_queuedOffboarding is not null || _offboardingBatch.Count > 0)
        { MessageBox.Show(this, "A queue batch is already open. Finish or close its current offboarding window first."); return; }
        foreach (var entry in dialog.RequestedEntries) _offboardingBatch.Enqueue(entry.Id);
        StartNextQueuedOffboarding();
    }

    private void StartNextQueuedOffboarding()
    {
        if (IsDisposed || _queuedOffboarding is not null || _offboardingBatch.Count == 0) return;
        var id = _offboardingBatch.Dequeue();
        try
        {
            var entry = OffboardingQueue.Claim(id, _suUsername);
            if (entry is null) { BeginInvoke(StartNextQueuedOffboarding); return; }
            _queuedOffboarding = entry;
            _audit.Record(SecurityEventType.OffboardingQueueClaimed, SecuritySeverity.Info, _suUsername, entry.Username,
                $"Claimed by {_suUsername}; ticket {entry.Ticket}; queued identity {entry.UserSid}.");
            if (!string.Equals(_adService.GetUserSid(entry.Username), entry.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                _audit.Record(SecurityEventType.OffboardingQueueIdentityMismatch, SecuritySeverity.Warning, _suUsername, entry.Username,
                    $"The AD identity of '{entry.Username}' no longer matches the queued identity {entry.UserSid}; nothing was launched.");
                throw new InvalidOperationException("Queued AD identity changed. Review the person before retrying.");
            }
            _store.Load();
            var person = PeopleView.Build(_store.Items, _adPeople).FirstOrDefault(p => p.Username.Equals(entry.Username, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Queued person no longer resolves in All Staff. Refresh AD and review.");
            var record = ResolvePeopleRecord(person) ?? throw new InvalidOperationException("No person record was selected.");
            _launchingQueuedOffboarding = true;
            try { if (!StartOffboarding(record)) throw new InvalidOperationException("Offboarding was cancelled or could not start."); }
            finally { _launchingQueuedOffboarding = false; }
            Log($"Offboarding queue opened {entry.Username}, ticket {entry.Ticket}. {_offboardingBatch.Count} remaining in this batch.");
        }
        catch (Exception ex)
        {
            if (_queuedOffboarding is { } entry)
            {
                OffboardingQueue.Complete(entry.Id, entry.ClaimToken, false, "", ex.Message);
                _audit.Record(SecurityEventType.OffboardingQueueCompleted, SecuritySeverity.Warning, _suUsername, entry.Username,
                    "Needs review - the offboarding window was not opened: " + ex.Message);
            }
            Log("Offboarding queue needs review: " + ex.Message);
            _queuedOffboarding = null;
            // A launch failure stops the batch. Unstarted entries stay queued.
            _offboardingBatch.Clear();
        }
    }

    /// <summary>Called ONLY when an offboarding window launched from the queue has really closed (the
    /// finally of OnOffboardingToolClosed). The person is marked "Accounts verified" only when the saved
    /// run shows a real, successful run for the queued identity and the queued ticket, nobody started an
    /// Undo, and the account in AD is still the one that was queued. Everything else needs review.
    /// "Accounts verified" says nothing about the device - retiring it is a separate, reviewed action.</summary>
    private void CompleteQueuedOffboarding(string username, string sessionPath, bool undoStarted, bool forceCompleted=false)
    {
        if (_queuedOffboarding is not { } entry || !entry.Username.Equals(username, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var result = OffboardingOutcomeEvaluator.Evaluate(OffboardingOutcomeEvaluator.TryParseSession(TryReadAllText(sessionPath)), username, entry.UserSid);
            string liveSid;
            try { liveSid = _adService.GetUserSid(username) ?? ""; } catch { liveSid = ""; }
            var identityUnchanged = string.Equals(liveSid, entry.UserSid, StringComparison.OrdinalIgnoreCase);
            var ticketMatches = InventoryManager.Core.Transfer.LoanerTicketMessage.SameTicket(result.Ticket, entry.Ticket);
            var verified = !undoStarted && identityUnchanged && (result.Kind == OffboardingOutcomeKind.Succeeded || (forceCompleted&&OwnerToolsVisible&&result.Kind==OffboardingOutcomeKind.CompletedWithErrors)) && ticketMatches;

            var reasons = new List<string>();
            if (undoStarted) reasons.Add("an Undo was started");
            if (!identityUnchanged) reasons.Add("the AD identity changed or could not be re-verified after the run");
            if (result.Kind != OffboardingOutcomeKind.Succeeded) reasons.Add(result.Kind + (result.FailedSteps.Count > 0 ? ": " + string.Join("; ", result.FailedSteps) : ""));
            if (result.Kind == OffboardingOutcomeKind.Succeeded && !ticketMatches) reasons.Add($"the run's ticket ({result.Ticket}) differs from the queued ticket ({entry.Ticket})");
            var detail = verified
                ? forceCompleted?"Owner force completed account offboarding; unfinished steps remain in the original log. Device retirement is a separate reviewed action.":"Account actions verified; device retirement is a separate reviewed action."
                : "Review the saved run before requeuing - " + string.Join("; ", reasons) + ".";

            if (!OffboardingQueue.Complete(entry.Id, entry.ClaimToken, verified, sessionPath, detail))
                throw new InvalidOperationException("Queue claim changed; completion was not recorded.");
            _audit.Record(SecurityEventType.OffboardingQueueCompleted, verified ? SecuritySeverity.Info : SecuritySeverity.Warning, _suUsername, username,
                (verified ? "Accounts verified. " : "Needs review. ") + detail);
            Log($"Offboarding queue: {username} - {(verified ? "account actions verified" : "needs review")}.");
            _queuedOffboarding = null;
            if (undoStarted)
            {
                // An Undo window for this person is open: stop the batch so nobody is offboarded while it is being reviewed.
                _offboardingBatch.Clear();
                Log("Offboarding queue batch stopped because an Undo was started. Unstarted entries remain queued.");
            }
            else if (!IsDisposed) BeginInvoke(StartNextQueuedOffboarding);
        }
        catch (Exception ex) { _offboardingBatch.Clear(); _queuedOffboarding = null; Log("Queue stopped; review running entry: " + ex.Message); }
    }
}

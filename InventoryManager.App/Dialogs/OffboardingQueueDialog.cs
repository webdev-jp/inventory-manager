using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// The shared offboarding queue: people added from the All Staff tab, reviewed and offboarded one at a time.
/// "Accounts verified" means the account actions were checked; it says nothing about the device.
/// A person stuck at Running (the app closed while their window was open) can be handed to review - never
/// replayed automatically - and then requeued by an admin.
/// </summary>
public sealed class OffboardingQueueDialog : Form
{
    private readonly OffboardingQueueStore _store;
    private readonly Action<string> _log;
    private readonly ISecurityAudit _audit;
    private readonly string _actor;
    private readonly Func<string, bool> _isRunningInThisWindow;
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, MultiSelect = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, RowHeadersVisible = false
    };
    public IReadOnlyList<OffboardingQueueEntry> RequestedEntries { get; private set; } = [];

    public OffboardingQueueDialog(OffboardingQueueStore store, Action<string> log, ISecurityAudit audit, string actor, Func<string, bool> isRunningInThisWindow)
    {
        _store = store; _log = log; _audit = audit; _actor = actor; _isRunningInThisWindow = isRunningInThisWindow;
        Text = "Offboarding queue"; Size = new Size(1100, 540); MinimumSize = new Size(800, 380);
        StartPosition = FormStartPosition.CenterParent;
        var help = new Label { Dock = DockStyle.Top, Height = 74, Padding = new Padding(10),
            Text = "Select queued people and choose Review selected: each person opens, one at a time, in the offboarding tool for you to review and run. "
                 + "\"Accounts verified\" means the account actions were checked - the device is retired separately. Failed work is marked Needs review and must be reviewed before it is requeued. "
                 + "A person stuck at Running (the app closed while their window was open) can be handed to review with \"Review interrupted run...\"." };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(6) };
        var process = new Button { Text = "Review selected...", AutoSize = true };
        var retry = new Button { Text = "Requeue after review", AutoSize = true };
        var interrupted = new Button { Text = "Review interrupted run...", AutoSize = true };
        var cancel = new Button { Text = "Remove from queue", AutoSize = true };
        var clearFinished = new Button { Text = "Clear finished", AutoSize = true };
        var clearAll = new Button { Text = "Clear everything...", AutoSize = true };
        var refresh = new Button { Text = "Refresh", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([process, retry, interrupted, cancel, clearFinished, clearAll, refresh, close]);
        Controls.Add(_grid); Controls.Add(help); Controls.Add(buttons);
        _grid.Columns.Add("Person", "Person"); _grid.Columns.Add("Username", "Username");
        _grid.Columns.Add("Ticket", "Ticket"); _grid.Columns.Add("State", "State");
        _grid.Columns.Add("AddedBy", "Added by"); _grid.Columns.Add("Detail", "Latest result");
        refresh.Click += (_, _) => Safe(Reload);
        process.Click += (_, _) => Safe(() =>
        {
            var ids = Selected().Select(e => e.Id).ToHashSet();
            RequestedEntries = _store.Load().Where(e => ids.Contains(e.Id) && e.State == OffboardingQueueStates.Queued).ToList();
            if (RequestedEntries.Count == 0) { MessageBox.Show(this, "Select one or more Queued people."); return; }
            if (MessageBox.Show(this, $"Open {RequestedEntries.Count} queued people for supervised offboarding, one at a time? Review the identity, ticket and actions for each person.", "Review queue", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            DialogResult = DialogResult.OK; Close();
        });
        retry.Click += (_, _) => Safe(() =>
        {
            var entries = Selected().Where(e => e.State == OffboardingQueueStates.NeedsReview).ToList();
            if (entries.Count == 0) { MessageBox.Show(this, "Select one or more entries marked Needs review."); return; }
            if (MessageBox.Show(this, "Have you reviewed the saved results? Requeue these entries using their existing tickets. Successful changes remain protected by offboarding checkpoints.", "Confirm review", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            foreach (var entry in entries)
                if (_store.Retry(entry.Id))
                {
                    _log($"Offboarding queue requeued after review: {entry.Username}; ticket {entry.Ticket}.");
                    _audit.Record(SecurityEventType.OffboardingQueueRequeued, SecuritySeverity.Info, _actor, entry.Username, $"Requeued after review by {_actor}; ticket {entry.Ticket}.");
                }
            Reload();
        });
        interrupted.Click += (_, _) => Safe(() =>
        {
            var entries = Selected().Where(e => e.State == OffboardingQueueStates.Running).ToList();
            if (entries.Count == 0) { MessageBox.Show(this, "Select one or more entries that are stuck at Running."); return; }
            if (entries.Any(e => _isRunningInThisWindow(e.Id)))
            { MessageBox.Show(this, "One of these is open in an offboarding window on this PC right now. Close that window first."); return; }
            var who = string.Join(", ", entries.Select(e => $"{e.Username} (claimed by {e.ClaimedBy})").Take(6));
            if (MessageBox.Show(this,
                $"Only do this if the offboarding window for these people is NOT open on anyone's PC (the app was closed or crashed): {who}.\r\n\r\n" +
                "They move to Needs review - nothing is replayed and no account is changed. Check the saved run (its log folder) before you requeue them.",
                "Review interrupted run", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            foreach (var entry in entries)
                if (_store.MarkInterrupted(entry.Id, _actor, "Confirmed the offboarding window is no longer open."))
                {
                    _log($"Offboarding queue: interrupted run marked for review: {entry.Username} (claimed by {entry.ClaimedBy}).");
                    _audit.Record(SecurityEventType.OffboardingQueueInterrupted, SecuritySeverity.Warning, _actor, entry.Username,
                        $"Running entry claimed by {entry.ClaimedBy} marked Needs review by {_actor}; ticket {entry.Ticket}. Nothing replayed.");
                }
            Reload();
        });
        cancel.Click += (_, _) => Safe(() =>
        {
            var entries = Selected().Where(e => e.State is OffboardingQueueStates.Queued or OffboardingQueueStates.NeedsReview).ToList();
            if (entries.Count == 0) { MessageBox.Show(this, "Select entries that are Queued or Needs review. A Running entry can't be removed."); return; }
            if (MessageBox.Show(this, $"Remove {entries.Count} entries from the queue? This does not undo account changes.", "Remove queued entries", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var entry in entries)
                if (_store.Cancel(entry.Id))
                {
                    _log($"Offboarding queue entry cancelled: {entry.Username}; ticket {entry.Ticket}.");
                    _audit.Record(SecurityEventType.OffboardingQueueCancelled, SecuritySeverity.Info, _actor, entry.Username, $"Removed from the queue by {_actor}; ticket {entry.Ticket}; state was {entry.State}.");
                }
            Reload();
        });
        clearFinished.Click += (_, _) => Safe(() =>
        {
            var finished = _store.Load().Where(e => e.State is OffboardingQueueStates.AccountsVerified or OffboardingQueueStates.Cancelled).ToList();
            if (finished.Count == 0) { MessageBox.Show(this, "Nothing has finished yet - there are no verified or removed entries to clear."); return; }
            if (MessageBox.Show(this, $"Clear {finished.Count} finished entr{(finished.Count == 1 ? "y" : "ies")} from the queue (Accounts verified and removed)? " +
                "People still Queued, Running or in Needs review stay. What was done to each person stays in the Security Log and the run logs.",
                "Clear finished", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            AuditCleared(_store.ClearFinished(), "finished");
            Reload();
        });
        clearAll.Click += (_, _) => Safe(() =>
        {
            var all = _store.Load();
            var removable = all.Where(e => e.State != OffboardingQueueStates.Running).ToList();
            var running = all.Count(e => e.State == OffboardingQueueStates.Running);
            if (removable.Count == 0) { MessageBox.Show(this, running > 0 ? "Only Running entries are left, and those can't be cleared. Use Review interrupted run if their window is gone." : "The queue is already empty."); return; }
            var pending = removable.Count(e => e.State is OffboardingQueueStates.Queued or OffboardingQueueStates.NeedsReview);
            if (MessageBox.Show(this,
                $"Empty the whole queue ({removable.Count} entr{(removable.Count == 1 ? "y" : "ies")})?" +
                (pending > 0 ? Environment.NewLine + Environment.NewLine + $"{pending} of them are still Queued or need review and have NOT been offboarded - they will be forgotten here." : "") +
                (running > 0 ? Environment.NewLine + Environment.NewLine + $"{running} Running entr{(running == 1 ? "y is" : "ies are")} kept." : "") +
                Environment.NewLine + Environment.NewLine + "No account is changed. What was done to each person stays in the Security Log and the run logs.",
                "Clear everything", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            AuditCleared(_store.ClearAllExceptRunning(), "everything not running");
            Reload();
        });
        Shown += (_, _) => Safe(Reload);
    }
    private void AuditCleared(IReadOnlyList<OffboardingQueueEntry> removed, string what)
    {
        if (removed.Count == 0) return;
        _log($"Offboarding queue cleared ({what}): {removed.Count} entr{(removed.Count == 1 ? "y" : "ies")} removed: {string.Join(", ", removed.Select(e => e.Username + " [" + e.State + "]").Take(20))}{(removed.Count > 20 ? ", ..." : "")}.");
        _audit.Record(SecurityEventType.OffboardingQueueCleared, SecuritySeverity.Info, _actor, string.Join(", ", removed.Select(e => e.Username).Take(20)),
            $"Queue cleared by {_actor} ({what}); {removed.Count} entries removed: " + string.Join("; ", removed.Select(e => $"{e.Username} [{e.State}] ticket {e.Ticket}")));
    }
    private List<OffboardingQueueEntry> Selected() => _grid.SelectedRows.Cast<DataGridViewRow>()
        .Select(r => r.Tag).OfType<OffboardingQueueEntry>().ToList();
    private void Reload()
    {
        var entries = _store.Load().Where(e => e.State != OffboardingQueueStates.Cancelled).OrderBy(e => e.AddedAtUtc).ToList();
        _grid.Rows.Clear();
        foreach (var e in entries)
        {
            var state = e.State == OffboardingQueueStates.Running ? $"Running ({e.ClaimedBy})" : e.State;
            var index = _grid.Rows.Add(e.DisplayName, e.Username, e.Ticket, state, e.AddedBy, e.Detail);
            _grid.Rows[index].Tag = e;
        }
    }
    private void Safe(Action work)
    {
        try { work(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Offboarding queue", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}

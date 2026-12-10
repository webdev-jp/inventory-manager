using InventoryManager.App.Onboarding;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _openingOnboardingFromTicket;

    private void AddTicketOnboardingMenu(DataGridView grid)
    {
        var menu = new ContextMenuStrip();
        var details = new ToolStripMenuItem("Open ticket details");
        var process = new ToolStripMenuItem("Process new hire…");
        var resume = new ToolStripMenuItem("Continue onboarding…");
        var status = new ToolStripMenuItem { Enabled = false };
        menu.Items.AddRange([details, process, resume, status]);
        grid.ContextMenuStrip = menu;
        FormClosed += (_, _) => menu.Dispose();

        grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && e.ColumnIndex >= 0)
                grid.CurrentCell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
        };

        AssetTicketCase? selected = null;
        int menuVersion = 0;
        menu.Closed += (_, _) => menuVersion++;
        menu.Opening += async (_, e) =>
        {
            var version = ++menuVersion;
            var id = grid.CurrentRow?.Cells["LocalTicket"].Value?.ToString();
            selected = OwnerToolsVisible ? _ticketCases.FirstOrDefault(c => c.Id == id) : null;
            if (selected is null) { e.Cancel = true; return; }

            var ticket = selected;
            process.Visible = resume.Visible = status.Visible = false;
            if (_openingOnboardingFromTicket || AssetTicketEditsStore.StaffTicketUrl(ticket.HappyFoxTicket) is null) return;
            status.Text = "Checking onboarding…";
            status.Visible = true;
            try
            {
                var matches = await Task.Run(() => FindOnboardingForTicket(ticket.HappyFoxTicket));
                if (menu.IsDisposed || version != menuVersion) return;
                var pending = PendingRequests(matches).Any();
                var canProcess = pending || (matches.Requests.Count == 0 && matches.Jobs.Count == 0 && LooksLikeNewHire(ticket));
                var canResume = matches.Jobs.Any(IsIncomplete);
                process.Visible = canProcess;
                resume.Visible = canResume;
                status.Visible = !canResume && !canProcess && (matches.Requests.Count > 0 || matches.Jobs.Count > 0);
                status.Text = matches.Jobs.Any(j => !IsIncomplete(j)) ? "Onboarding completed" : "New hire request archived";
            }
            catch (Exception ex)
            {
                if (menu.IsDisposed || version != menuVersion) return;
                status.Text = "Could not check onboarding";
                Log("Ticket onboarding lookup failed: " + ex.Message, AppLogLevel.Warning);
            }
        };
        details.Click += (_, _) => OpenTicketDetails();
        process.Click += async (_, _) => { if (selected is { } ticket) await OpenOnboardingFromTicketAsync(ticket, resume: false); };
        resume.Click += async (_, _) => { if (selected is { } ticket) await OpenOnboardingFromTicketAsync(ticket, resume: true); };
    }

    private OnboardingTicketMatches FindOnboardingForTicket(string reference) =>
        OnboardingTicketMatch.Find(reference, _newHireRequestQueue.GetAll(), new OnboardingJobStore(_store.DataFilePath).All());

    private static bool IsIncomplete(OnboardingJob job) => !job.Complete && job.Status != "Completed";

    private static IEnumerable<NewHireRequestDraft> PendingRequests(OnboardingTicketMatches matches) => matches.Requests
        .Where(r => r.Status == "Pending" && !matches.Jobs.Any(j => j.EmailRequestId == r.Id));

    private static bool LooksLikeNewHire(AssetTicketCase ticket) => NewHireFormParser.IsFormCandidate(ticket.Subject, ticket.Imported?.Description ?? "");

    private async Task OpenOnboardingFromTicketAsync(AssetTicketCase ticket, bool resume)
    {
        if (!OwnerToolsVisible || _openingOnboardingFromTicket) return;
        _openingOnboardingFromTicket = true;
        try
        {
            var reference = ticket.HappyFoxTicket;
            var matches = await Task.Run(() => FindOnboardingForTicket(reference));
            if (IsDisposed || !OwnerToolsVisible) return;
            if (resume)
            {
                var job = PickTicketOnboardingItem(matches.Jobs.Where(IsIncomplete).ToArray(), "Continue onboarding",
                    j => $"{j.Plan.FirstName} {j.Plan.LastName} ({j.Plan.SamAccountName}) — {j.Plan.TicketNumber}");
                if (job is null) return;
                var open = OwnedForms.OfType<OnboardingJobForm>().FirstOrDefault(f => f.JobId == job.Id);
                if (open is not null) { open.Activate(); return; }
                new OnboardingJobForm(_adService, _store.DataFilePath, _suUsername, _audit, Log, job.Id,
                    changed: () => { _store.Load(); RefreshAllTabs(); UpdatePendingNewHireMenuText(); }, autoRun: false).Show(this);
                return;
            }

            var pending = PendingRequests(matches).ToArray();
            if (pending.Length == 0 && matches.Requests.Count == 0 && matches.Jobs.Count == 0 && LooksLikeNewHire(ticket))
            {
                var source = ticket.Imported;
                var parsed = source is null ? null : OnboardingTicketMatch.ParseForm(reference,
                    $"{source.Subject} #{reference}", "", source.Description, source.Created.LocalDateTime);
                var sharedForm = parsed is null
                    ? await Task.Run(() => HappyFoxHrTickets().Load()?.Tickets.FirstOrDefault(row => row.Number.Equals(reference, StringComparison.OrdinalIgnoreCase))?.Form)
                    : null;
                NewHireRequestDraft[] forms = (parsed ?? sharedForm) is { } available ? [available] : [];
                if (IsDisposed || !OwnerToolsVisible) return;
                if (forms.Length == 0) throw new InvalidOperationException("HappyFox did not return a readable new-hire form. Open the original PAF in HappyFox and use its ticket number to start onboarding manually.");
                var form = PickTicketOnboardingItem(forms.DistinctBy(r => r.EmployeeName, StringComparer.OrdinalIgnoreCase).ToArray(),
                    "Choose new hire", r => $"{r.EmployeeName} — {r.JobTitle} — {r.WorkLocation}");
                if (form is null) return;
                await Task.Run(() => _newHireRequestQueue.AddNew([form]));
                matches = await Task.Run(() => FindOnboardingForTicket(reference));
                if (IsDisposed || !OwnerToolsVisible) return;
                UpdatePendingNewHireMenuText();
                pending = PendingRequests(matches).ToArray();
            }

            if (pending.Length == 0)
                throw new InvalidOperationException("There is no unprocessed new hire form for this ticket. Check the New Hire Queue / History and any onboarding already saved for the employee.");
            var request = PickTicketOnboardingItem(pending, "Process new hire", r => $"{r.EmployeeName} — {r.JobTitle} — {r.WorkLocation}");
            if (request is not null) OpenOnboardingWizard(request, reference);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            Log("Could not open onboarding from ticket: " + ex.Message, AppLogLevel.Warning);
            MessageBox.Show(this, ex.Message, "Ticket onboarding", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _openingOnboardingFromTicket = false; }
    }

    private T? PickTicketOnboardingItem<T>(IReadOnlyList<T> items, string title, Func<T, string> label) where T : class
    {
        if (items.Count <= 1) return items.FirstOrDefault();
        using var dialog = new Form { Text = title, Icon = AppIcon.Shared, ClientSize = new Size(540, 240), StartPosition = FormStartPosition.CenterParent };
        var list = new ListBox { Dock = DockStyle.Fill };
        list.Items.AddRange(items.Select(item => (object)label(item)).ToArray());
        var select = new Button { Text = "Select", Dock = DockStyle.Bottom, Height = 36, Enabled = false };
        list.SelectedIndexChanged += (_, _) => select.Enabled = list.SelectedIndex >= 0;
        select.Click += (_, _) => dialog.DialogResult = DialogResult.OK;
        dialog.Controls.Add(list);
        dialog.Controls.Add(select);
        dialog.AcceptButton = select;
        return dialog.ShowDialog(this) == DialogResult.OK && list.SelectedIndex >= 0 ? items[list.SelectedIndex] : null;
    }
}

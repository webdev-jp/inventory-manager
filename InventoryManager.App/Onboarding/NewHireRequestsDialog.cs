using System.Text;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Onboarding;

public sealed class NewHireRequestsDialog : Form
{
    private readonly NewHireRequestQueueStore _queue;
    private readonly HappyFoxHrTicketStore _pafs;
    private readonly TicketUpdateStore _pafReplies;
    private readonly string _actor;
    private readonly ISecurityAudit _audit;
    private readonly ComboBox _view=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=150};
    private readonly ListBox _requests = new() { Dock = DockStyle.Fill };
    private readonly TextBox _details = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Button _start = new() { Text = "Continue to Onboarding...", AutoSize = true, Enabled = false };
    private readonly Button _dismiss = new() { Text = "Dismiss", AutoSize = true, Enabled = false };
    private readonly Button _processed=new(){Text="Mark processed",AutoSize=true,Enabled=false};
    private readonly Button _openPaf = new() { Text = "Open in HappyFox", AutoSize = true, Enabled = false };
    private readonly Button _reopen=new(){Text="Reopen for review",AutoSize=true,Enabled=false};
    private readonly Label _sourceStatus = new() { AutoSize = true, Padding = new Padding(8, 5, 0, 0) };
    private IReadOnlyList<NewHireRequestDraft> _history = [];
    private Dictionary<string, HappyFoxHrTicket> _ticketByNumber = new(StringComparer.OrdinalIgnoreCase);
    private ILookup<string, TicketUpdate> _repliesByNumber = Array.Empty<TicketUpdate>().ToLookup(update => update.Ticket);
    private int _refreshVersion;

    public NewHireRequestDraft? SelectedRequest { get; private set; }

    public NewHireRequestsDialog(NewHireRequestQueueStore queue, HappyFoxHrTicketStore pafs, TicketUpdateStore pafReplies,
        string actor = "", ISecurityAudit? audit = null)
    {
        _queue = queue; _pafs = pafs; _pafReplies = pafReplies; _actor = actor; _audit = audit ?? NullSecurityAudit.Instance;
        Text = "New Hire Queue / History";
        Icon = AppIcon.Shared;
        Width = 1050;
        Height = 620;
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(800, 450);

        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 360 };
        split.FixedPanel=FixedPanel.Panel1;
        Shown+=(_,_)=>split.SplitterDistance=Math.Min(320,Math.Max(220,split.Width-400));
        split.Panel1.Controls.Add(_requests);
        split.Panel2.Controls.Add(_details);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 45, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(close);
        buttons.Controls.Add(_start);
        buttons.Controls.Add(_dismiss);
        buttons.Controls.Add(_processed);buttons.Controls.Add(_reopen);buttons.Controls.Add(_openPaf);
        _openPaf.Click += (_, _) => OpenSelectedInHappyFox();
        var refresh=new Button{Text="Refresh",AutoSize=true};refresh.Click+=(_,_)=>RefreshQueue();buttons.Controls.Add(refresh);
        var filter=new FlowLayoutPanel{Dock=DockStyle.Top,Height=42,Padding=new Padding(8)};
        _view.Items.AddRange(["Open PAFs","Processed","Dismissed","All history"]);_view.SelectedIndex=0;
        filter.Controls.AddRange([new Label{Text="Show:",AutoSize=true,Padding=new Padding(0,5,0,0)},_view,_sourceStatus]);
        Controls.Add(split);
        Controls.Add(filter);
        Controls.Add(buttons);
        CancelButton = close;

        _requests.SelectedIndexChanged += (_, _) => ShowSelected();
        _start.Click += (_, _) =>
        {
            SelectedRequest = _requests.SelectedItem as NewHireRequestDraft;
            if (CanStart(SelectedRequest)) DialogResult = DialogResult.OK;
        };
        _dismiss.Click += (_, _) => DismissSelected();
        _processed.Click+=(_,_)=>ChangeStatus("Completed");_reopen.Click+=(_,_)=>ChangeStatus("Pending");_view.SelectedIndexChanged+=(_,_)=>RenderQueue();
        Shown += (_, _) => RefreshQueue();
    }

    private async void RefreshQueue()
    {
        var version = ++_refreshVersion;
        try
        {
            var (index, history, replies) = await Task.Run(() => (_pafs.Load(), _queue.GetAll(), _pafReplies.Load()));
            if (IsDisposed || version != _refreshVersion) return;
            _history = history;
            _ticketByNumber = index?.Tickets.Where(ticket => !ticket.IsTermination)
                .ToDictionary(ticket => ticket.Number, StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
            _repliesByNumber = replies.ToLookup(update => update.Ticket, StringComparer.OrdinalIgnoreCase);
            _sourceStatus.Text = index is null ? "Waiting for the shared HappyFox sync"
                : $"HappyFox checked {index.CheckedAt.ToLocalTime():g}" +
                  (DateTimeOffset.UtcNow - index.CheckedAt > TimeSpan.FromMinutes(15) ? " • May be out of date" : "");
            RenderQueue();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && version == _refreshVersion) _sourceStatus.Text = "Could not refresh HappyFox PAFs: " + ex.Message;
        }
    }

    private HappyFoxHrTicket? Paf(NewHireRequestDraft row) =>
        _ticketByNumber.GetValueOrDefault(OnboardingTicketMatch.ReferenceFromSubject(row.Subject));

    private bool CanStart(NewHireRequestDraft? row) => row?.Status == "Pending" && Paf(row) is { IsClosed: false };

    private void RenderQueue()
    {
        Text = $"New Hire Queue / History — {_history.Count(CanStart)} open PAFs";
        var view = _view.SelectedIndex switch
        {
            0 => _history.Where(CanStart).DistinctBy(row => OnboardingTicketMatch.ReferenceFromSubject(row.Subject), StringComparer.OrdinalIgnoreCase),
            1 => _history.Where(row => row.Status == "Completed"),
            2 => _history.Where(row => row.Status == "Dismissed"),
            _ => _history
        };
        var selected = (_requests.SelectedItem as NewHireRequestDraft)?.Id;
        var rows = view.OrderByDescending(row => row.ProcessedUtc ?? row.ReceivedUtc).ToArray();
        _requests.DisplayMember = nameof(NewHireRequestDraft.QueueLabel);
        _requests.DataSource = rows;
        if (selected is not null)
        {
            var index = Array.FindIndex(rows, row => row.Id == selected);
            if (index >= 0) _requests.SelectedIndex = index;
        }
        if (rows.Length == 0) _details.Text = "No requests in this view.";
        ShowSelected();
    }

    private void ShowSelected()
    {
        var selected = _requests.SelectedItem as NewHireRequestDraft;
        _start.Enabled = _dismiss.Enabled = _processed.Enabled = CanStart(selected);
        _reopen.Enabled = selected is not null && selected.Status != "Pending" && Paf(selected) is { IsClosed: false };
        _openPaf.Enabled = selected is not null && Paf(selected) is not null;
        if (selected is null) return;
        var text = new StringBuilder();
        text.AppendLine($"Employee: {selected.QueueLabel}");
        if (Paf(selected) is { } ticket)
        {
            text.AppendLine($"HappyFox: {ticket.Number} ({ticket.Status})");
            foreach (var update in _repliesByNumber[ticket.Number].OrderByDescending(row => row.At).Take(1))
                text.AppendLine($"Completion reply: {update.State}. {update.Detail}");
        }
        if (string.IsNullOrWhiteSpace(selected.EmployeeName))
            text.AppendLine("Open this PAF in HappyFox and enter the employee details in the onboarding wizard.");
        text.AppendLine("Status: "+(selected.Status=="Completed"?"Processed":selected.Status));
        if(selected.ProcessedUtc is {} at)text.AppendLine("Last marked processed / dismissed: "+at.ToLocalTime().ToString("g"));
        if(selected.ProcessedBy.Length>0)text.AppendLine("Marked processed / dismissed by: "+selected.ProcessedBy);
        text.AppendLine($"Supervisor: {selected.Supervisor}");
        text.AppendLine($"Position: {selected.JobTitle}");
        text.AppendLine($"Location: {selected.WorkLocation}");
        text.AppendLine($"Received: {selected.ReceivedUtc.ToLocalTime():g}");
        text.AppendLine($"From: {selected.Sender}");
        text.AppendLine($"Subject: {selected.Subject}");
        text.AppendLine();
        text.AppendLine("Form fields:");
        foreach (var field in selected.FormFields) text.AppendLine($"{field.Key}: {field.Value}");
        _details.Text = text.ToString();
    }

    private void OpenSelectedInHappyFox()
    {
        if (_requests.SelectedItem is not NewHireRequestDraft selected || Paf(selected) is not { } ticket ||
            AssetTicketEditsStore.StaffTicketUrl(ticket.Number) is not { } url) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "HappyFox"); }
    }

    private void DismissSelected()
    {
        if (_requests.SelectedItem is not NewHireRequestDraft selected) return;
        if (MessageBox.Show(this, $"Dismiss the request for {selected.QueueLabel}? It will remain in the queue history but won't be offered for onboarding.",
                "Dismiss New Hire Request", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try{_queue.SetStatus(selected.Id, "Dismissed",_actor);
            _audit.Record(SecurityEventType.NewHireRequestStatusChanged,SecuritySeverity.Info,_actor,selected.Id,"Dismissed new-hire request; shared history retained to prevent reimport.");RefreshQueue();
        }catch(Exception ex){MessageBox.Show(this,ex.Message,"New-hire queue");}
    }
    private void ChangeStatus(string status)
    {
        if(_requests.SelectedItem is not NewHireRequestDraft selected)return;
        var message=status=="Completed"
            ?$"Mark {selected.QueueLabel} as already processed?\r\n\r\nThis archives the request and prevents rescans from re-adding the person. It does not run or complete AD/Microsoft 365 onboarding tasks."
            :$"Reopen {selected.QueueLabel} for review?\r\n\r\nThis changes the queue status only. It does not create an account or run onboarding.";
        if(MessageBox.Show(this,message,status=="Completed"?"Mark processed":"Reopen request",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        try{
            _queue.SetStatus(selected.Id,status,_actor);
            _audit.Record(SecurityEventType.NewHireRequestStatusChanged,SecuritySeverity.Info,_actor,selected.Id,$"New-hire request {selected.QueueLabel}: {selected.Status} → {status}; queue/history change only.");if(status=="Pending")_view.SelectedIndex=0;RefreshQueue();
        }catch(Exception ex){MessageBox.Show(this,ex.Message,"New-hire queue");}
    }
}

using InventoryManager.Core.Tickets;
using InventoryManager.Core.Logging;

namespace InventoryManager.App;
public sealed partial class MainForm
{
    private TabPage? _ticketsTab;
    private DataGridView? _ticketsGrid;
    private TextBox? _ticketsSearch,_ticketHistory;
    private Label? _ticketsStatus;
    private IReadOnlyList<AssetTicketCase> _ticketCases=[];
    private AssetTicketCase[] _visibleTicketCases = [];
    private int _ticketSortColumn = -1;
    private bool _ticketSortDescending;
    private bool _loadingTickets;
    private bool _renderingTickets;
    private int _ticketEditsVersion;
    private (DateTime Updates, DateTime Failures, DateTime Loaners, DateTime Edits, DateTime PafReplies, DateTime AccountReplies)? _ticketFilesStamp;

    private string TicketEditsPath => Path.ChangeExtension(LoanerEmailFolderPath(_suUsername), "ticket-edits.json");
    private AssetTicketEditsStore TicketEdits() => new(TicketEditsPath);

    private IReadOnlyList<AssetTicketCase> LoadTicketCases() => AssetTicketHistory.Build(
        TicketUpdates().Load().Concat(OnboardingFailureNotices().Load())
            .Concat(HappyFoxOnboardingReplies.Queue(_store.DataFilePath).Load())
            .Concat(HappyFoxAccountReplies.Queue(_store.DataFilePath).Load()), LoanerEmailQueue().Load(), TicketEdits().Load());

    private void InitializeTicketsTab()
    {
        if(!OwnerToolsVisible)return;
        _ticketsTab=new TabPage("Tickets");
        var toolbar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=42,Padding=new Padding(6)};
        _ticketsSearch=new TextBox{Width=300,PlaceholderText="Search person, device, ticket or technician"};
        var refresh=new Button{Text="Refresh",AutoSize=true};var create=new Button{Text="New Ticket",AutoSize=true,BackColor=Color.FromArgb(25,125,65),ForeColor=Color.White};var email=new Button{Text="Email queue / retry...",AutoSize=true};
        var import = new Button { Text = "Import from Outlook", AutoSize = true };
        var api = new Button { Text = "HappyFox API…", AutoSize = true };
        toolbar.Controls.AddRange([_ticketsSearch,refresh,create,email,import,api]);
        _ticketsStatus=new Label{Dock=DockStyle.Top,Height=30,Text="Shared ticket history for all technicians. Outlook submission does not confirm HappyFox assignment, delivery or closure."};
        _ticketsGrid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,VirtualMode=true};
        (string Name, string Header)[] columns =
        [
            ("LocalTicket", "Local ticket"), ("HappyFox", "HappyFox"), ("Action", "Action"),
            ("PersonOrDevice", "Person / device"), ("Technicians", "Technicians"),
            ("Updated", "Updated"), ("Email", "Email"), ("HappyFoxStatus", "Status")
        ];
        foreach (var (name, header) in columns)
            _ticketsGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                FillWeight = name == "Action" ? 190 : name == "Technicians" ? 120 : 90,
                SortMode = DataGridViewColumnSortMode.Programmatic
            });
        _ticketsGrid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _visibleTicketCases.Length)
                e.Value = TicketCellValue(_visibleTicketCases[e.RowIndex], _ticketsGrid.Columns[e.ColumnIndex].Name);
        };
        _ticketsGrid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (_ticketSortColumn >= 0) _ticketsGrid.Columns[_ticketSortColumn].HeaderCell.SortGlyphDirection = SortOrder.None;
            _ticketSortDescending = _ticketSortColumn == e.ColumnIndex && !_ticketSortDescending;
            _ticketSortColumn = e.ColumnIndex;
            _ticketsGrid.Columns[e.ColumnIndex].HeaderCell.SortGlyphDirection =
                _ticketSortDescending ? SortOrder.Descending : SortOrder.Ascending;
            RenderTicketsTab();
        };
        _ticketHistory=new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,Font=new Font("Segoe UI",9)};
        var split=new SplitContainer{Size=new Size(800,500),Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,SplitterDistance=240};split.Panel1.Controls.Add(_ticketsGrid);split.Panel2.Controls.Add(_ticketHistory);
        _ticketsTab.Controls.Add(split);_ticketsTab.Controls.Add(_ticketsStatus);_ticketsTab.Controls.Add(toolbar);
        _tabs.TabPages.Add(_ticketsTab);
        refresh.Click += async (_, _) => await RefreshTicketsTabAsync(force: true);
        create.Click+=(_,_)=>{if(OwnerToolsVisible)ShowCreateOnBehalfTicket();};
        email.Click+=(_,_)=>{if(OwnerToolsVisible)ShowTicketUpdates();};
        var searchTimer = new System.Windows.Forms.Timer { Interval = 170 };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RenderTicketsTab(); };
        _ticketsSearch.TextChanged += (_, _) => { searchTimer.Stop(); searchTimer.Start(); };
        FormClosed += (_, _) => searchTimer.Dispose();
        _ticketsGrid.SelectionChanged+=(_,_)=>ShowTicketCase();
        _ticketsGrid.CellDoubleClick+=(_,e)=>{if(e.RowIndex>=0)OpenTicketDetails();};
        _ticketsGrid.KeyDown+=(_,e)=>{if(e.KeyCode==Keys.Enter){e.Handled=true;e.SuppressKeyPress=true;OpenTicketDetails();}};
        AddTicketOnboardingMenu(_ticketsGrid);
        _tabs.SelectedIndexChanged+=async(_,_)=>{if(_tabs.SelectedTab==_ticketsTab)await RefreshTicketsTabAsync();};
        var timer=new System.Windows.Forms.Timer{Interval=15000};timer.Tick+=async(_,_)=>{if(_tabs.SelectedTab==_ticketsTab)await RefreshTicketsTabAsync();};timer.Start();FormClosed+=(_,_)=>timer.Dispose();
        InitializeHappyFoxImport(import, api);
    }
    private void UpdateTicketsTabVisibility()
    {
        if(_ticketsTab is null)return;
        if(!OwnerToolsVisible)_tabs.TabPages.Remove(_ticketsTab);
        else if(!_tabs.TabPages.Contains(_ticketsTab))_tabs.TabPages.Add(_ticketsTab);
    }
    private async Task RefreshTicketsTabAsync(bool force = false)
    {
        if (_loadingTickets || !OwnerToolsVisible || _ticketsTab is null || IsDisposed) return;
        _loadingTickets = true;
        var editsVersion = _ticketEditsVersion;
        var previous = _ticketFilesStamp;
        try
        {
            var (stamp, cases) = await Task.Run(() =>
            {
                // Capture the timestamps before reading. A concurrent replacement then triggers another refresh.
                var current = (File.GetLastWriteTimeUtc(TicketUpdatesPath), File.GetLastWriteTimeUtc(OnboardingFailureNoticesPath),
                    File.GetLastWriteTimeUtc(LoanerEmailQueuePath), File.GetLastWriteTimeUtc(TicketEditsPath),
                    HappyFoxOnboardingReplies.Queue(_store.DataFilePath).LastWriteUtc,
                    HappyFoxAccountReplies.Queue(_store.DataFilePath).LastWriteUtc);
                return (current, force || previous != current ? LoadTicketCases() : null);
            });
            if (IsDisposed || !OwnerToolsVisible || editsVersion != _ticketEditsVersion || cases is null) return;
            _ticketFilesStamp = stamp;
            _ticketCases = cases;
            RenderTicketsTab();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && _ticketsStatus is not null) _ticketsStatus.Text = "Ticket history could not load: " + ex.Message;
            Log("Ticket history read failed: " + ex.Message, AppLogLevel.Warning);
        }
        finally { _loadingTickets = false; }
    }
    private static string TicketAssignee(AssetTicketCase ticket) => ticket.Imported switch
    {
        { Assignee.Length: > 0 } imported => imported.Assignee,
        { Source: "HappyFox API" } => "Unassigned",
        _ => ""
    };

    private static string TicketCellValue(AssetTicketCase ticket, string column) => column switch
    {
        "LocalTicket" => ticket.Id,
        "HappyFox" => ticket.HappyFoxTicket,
        "Action" => ticket.Subject,
        "PersonOrDevice" => ticket.Targets,
        "Technicians" => TicketAssignee(ticket),
        "Updated" => ticket.UpdatedAt.ToLocalTime().ToString("M/d/yyyy h:mm tt"),
        "Email" => ticket.EmailStatus,
        "HappyFoxStatus" => ticket.Imported?.Status ?? "",
        _ => ""
    };

    private void RenderTicketsTab(string? selectedId = null)
    {
        if (!OwnerToolsVisible || _ticketsGrid is null || _ticketsSearch is null) return;
        var id = selectedId ?? _ticketsGrid.CurrentRow?.Cells["LocalTicket"].Value?.ToString();
        var firstRow = _ticketsGrid.FirstDisplayedScrollingRowIndex;
        var firstId = firstRow >= 0 && firstRow < _visibleTicketCases.Length ? _visibleTicketCases[firstRow].Id : null;
        var search = _ticketsSearch.Text;
        IEnumerable<AssetTicketCase> cases = search.Length == 0 ? _ticketCases : _ticketCases.Where(c =>
            string.Join(" ", c.Id, c.HappyFoxTicket, c.Subject, c.Targets, c.Operators, c.EmailStatus,
                c.Imported?.Status, TicketAssignee(c), string.Join(" ", c.Updates.Select(j => j.Summary)))
            .Contains(search, StringComparison.OrdinalIgnoreCase));
        if (_ticketSortColumn >= 0)
        {
            var sortColumn = _ticketsGrid.Columns[_ticketSortColumn].Name;
            if (sortColumn == "Updated")
                cases = _ticketSortDescending ? cases.OrderByDescending(c => c.UpdatedAt) : cases.OrderBy(c => c.UpdatedAt);
            else
                cases = _ticketSortDescending
                    ? cases.OrderByDescending(c => TicketCellValue(c, sortColumn), StringComparer.CurrentCultureIgnoreCase)
                    : cases.OrderBy(c => TicketCellValue(c, sortColumn), StringComparer.CurrentCultureIgnoreCase);
        }

        var visible = cases.ToArray();
        _renderingTickets = true;
        try
        {
            _visibleTicketCases = visible;
            _ticketsGrid.RowCount = visible.Length;
            if (visible.Length > 0)
            {
                var selected = Array.FindIndex(visible, c => c.Id == id);
                var row = Math.Max(0, selected);
                if (_ticketsGrid.CurrentCell?.RowIndex != row)
                    _ticketsGrid.CurrentCell = _ticketsGrid.Rows[row].Cells[0];
                var scrollTo = Array.FindIndex(visible, c => c.Id == firstId);
                if (selected >= 0 && scrollTo >= 0 && _ticketsGrid.DisplayedRowCount(false) > selected - scrollTo
                    && selected >= scrollTo && _ticketsGrid.FirstDisplayedScrollingRowIndex != scrollTo)
                    _ticketsGrid.FirstDisplayedScrollingRowIndex = scrollTo;
            }
            _ticketsGrid.Invalidate();
        }
        finally { _renderingTickets = false; }
        UpdateTicketsStatus();
        ShowTicketCase();
    }

    private void UpdateTicketsStatus()
    {
        if (_ticketsStatus is not null && _ticketsGrid is not null)
            _ticketsStatus.Text = $"{_ticketsGrid.RowCount} tickets shown  •  {_happyFoxImportStatus}";
    }

    private void ShowTicketCase()
    {
        if(_renderingTickets||!OwnerToolsVisible||_ticketsGrid is null||_ticketHistory is null)return;
        var id=_ticketsGrid.CurrentRow?.Cells["LocalTicket"].Value?.ToString();var ticket=_ticketCases.FirstOrDefault(c=>c.Id==id);
        var history=ticket is null?"":string.Join("\r\n\r\n────────────────────────────\r\n\r\n",ticket.Updates.Where(j => j.State != "Local only").Select(j=>$"{j.At.ToLocalTime():M/d/yyyy h:mm:ss tt} | {j.Actor} | {j.Machine}\r\n{j.Action} — {j.Target}\r\nEmail: {j.State}\r\n{j.Detail}\r\n\r\n{j.Summary}"));
        if (_ticketHistory.Text != history) _ticketHistory.Text = history;
    }

    private void OpenTicketDetails(AssetTicketCase? selectedTicket = null, IWin32Window? owner = null)
    {
        if (!OwnerToolsVisible) return;
        var id = _ticketsGrid?.CurrentRow?.Cells["LocalTicket"].Value?.ToString();
        var ticket = selectedTicket ?? _ticketCases.FirstOrDefault(c => c.Id == id);
        if (ticket is null) return;
        using var dialog=new Form{Text="Ticket details — "+ticket.Id,Icon=AppIcon.Shared,ClientSize=new Size(850,648),MinimumSize=new Size(620,468),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false};
        var summary = new Label { Dock = DockStyle.Top, Height = 112, Padding = new Padding(12) };
        var details = new Dialogs.TicketConversationPanel();
        var copyText = "";
        var composer = new Panel { Dock = DockStyle.Bottom, Height = 228, Padding = new Padding(8) };
        var comment = new Dialogs.TicketMessageTextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
        var sendReply = new Button { Text = "Send reply", AutoSize = true };
        var closeTicket = new Button { Text = "Close ticket", AutoSize = true };
        var privateNote = new Button { Text = "Add private note", AutoSize = true };
        var editProperties = new Button { Text = "Edit assignee / status…", AutoSize = true };
        var screenshots = new Dialogs.TicketScreenshots(comment) { Dock = DockStyle.Bottom };
        var feedback = new Label { Dock = DockStyle.Bottom, Height = 22, AutoEllipsis = true };
        var commentActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 35 };
        commentActions.Controls.AddRange([sendReply, privateNote, closeTicket, editProperties]);
        composer.Controls.Add(comment);
        composer.Controls.Add(new Label { Text = "Reply or private note", Dock = DockStyle.Top, Height = 22 });
        composer.Controls.Add(screenshots);
        composer.Controls.Add(commentActions);
        composer.Controls.Add(feedback);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 45, Padding = new Padding(6), FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var copy = new Button { Text = "Copy details", AutoSize = true };
        var open = new Button { Text = "Open in HappyFox", AutoSize = true };
        var link = new Button { Text = "Link HappyFox ticket…", AutoSize = true };
        var pull = new Button { Text = "Pull requester replies", AutoSize = true };
        bool busy = false;

        void RenderDetails()
        {
            var remote = ticket.Imported;
            summary.Text = $"{ticket.Subject}\r\nLocal ticket: {ticket.Id}     HappyFox: {ticket.HappyFoxTicket}\r\nPerson / device: {ticket.Targets}\r\nActivity by: {ticket.Operators}\r\nEmail status: {ticket.EmailStatus}";
            if (remote is not null)
            {
                summary.Text += $"\r\n{remote.Source}   |   {remote.Category}";
                if (remote.Source == "HappyFox API") summary.Text += $"   |   {remote.Status}   |   Assignee: {TicketAssignee(ticket)}";
            }
            var conversation = ticket.Updates.Where(update => update.State != "Local only").ToArray();
            details.ShowMessages(conversation, _suUsername);
            copyText = string.Join("\r\n\r\n────────────────────────────\r\n\r\n", conversation.Select(j => j.State == "Received" || j.Action == AssetTicketComment.Action
                ? $"{j.At.ToLocalTime():M/d/yyyy h:mm:ss tt} | {j.Actor}\r\n{(j.State == "Received" ? j.Action : (j.HappyFoxPrivateNote ? "HappyFox private note · " : j.CloseRequested ? "HappyFox closure request · " : "Reply to HappyFox · ") + j.State)}\r\n\r\n{j.Summary}"
                : $"{j.At.ToLocalTime():M/d/yyyy h:mm:ss tt} | {j.Actor} | {j.Machine}\r\n{j.Action} — {j.Target}\r\nEmail: {j.State}\r\n" +
                (j.SubmittedAs.Length > 0 ? $"Sending account: {j.SubmittedAs}\r\n" : "") +
                (j.Detail.Length > 0 ? $"Result: {j.Detail}\r\n" : "") +
                (j.RequesterEmail.Length > 0 ? $"Requested for: {j.RequesterName} <{j.RequesterEmail}>\r\n" : "") + $"\r\n{j.Summary}"));
            open.Enabled = AssetTicketEditsStore.StaffTicketUrl(ticket.HappyFoxTicket) is not null;
            pull.Enabled = open.Enabled && !busy;
            link.Enabled = !busy && ticket.HappyFoxTicket == "Awaiting HappyFox number";
            UpdateComposer();
        }

        void UpdateComposer()
        {
            var hasReply = !string.IsNullOrWhiteSpace(comment.Text) || screenshots.HasImages;
            var canSend = open.Enabled && !busy;
            screenshots.Enabled = comment.Enabled = canSend;
            privateNote.Enabled = sendReply.Enabled = canSend && hasReply;
            closeTicket.Enabled = editProperties.Enabled = canSend;
            if (!open.Enabled && !busy) feedback.Text = "Link a HappyFox ticket to send a reply.";
        }

        async Task SaveEditAsync(Func<Task<string>> change, Action? onSaved = null)
        {
            if (!OwnerToolsVisible || busy) return;
            busy = true;
            link.Enabled = sendReply.Enabled = privateNote.Enabled = pull.Enabled = screenshots.Enabled = comment.Enabled = closeTicket.Enabled = editProperties.Enabled = close.Enabled = false;
            var saved = false;
            try
            {
                var success = await change();
                saved = true;
                if (dialog.IsDisposed) return;
                _ticketEditsVersion++;
                onSaved?.Invoke();
                feedback.Text = success;
                var cases = await Task.Run(LoadTicketCases);
                if (dialog.IsDisposed) return;
                var anchorIds = ticket.Updates.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
                ticket = cases.FirstOrDefault(c => c.Updates.Any(j => anchorIds.Contains(j.Id))) ?? ticket;
                _ticketCases = cases;
                RenderTicketsTab(ticket.Id);
            }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed)
                {
                    if (saved) feedback.Text = "Saved. Reopen the ticket to view changes.";
                    else MessageBox.Show(dialog, ex.Message, "Ticket update");
                }
                Log("Ticket details update: " + ex.Message, AppLogLevel.Warning);
            }
            finally
            {
                busy = false;
                if (!dialog.IsDisposed)
                {
                    close.Enabled = comment.Enabled = true;
                    RenderDetails();
                    details.ScrollToLatest();
                }
            }
        }

        dialog.FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        comment.TextChanged += (_, _) => UpdateComposer();
        screenshots.Changed += (_, _) => UpdateComposer();
        link.Click += async (_, _) =>
        {
            using var prompt = new Dialogs.SimpleTextPromptDialog("Link HappyFox ticket", "Enter the number of the existing HappyFox ticket.");
            if (prompt.ShowDialog(dialog) != DialogResult.OK) return;
            var localId = ticket.Id;
            var reference = prompt.Value;
            await SaveEditAsync(() => Task.Run(() =>
            {
                TicketEdits().Link(localId, reference);
                return "Ticket linked.";
            }));
        };
        HappyFoxApiCredentials RequireHappyFoxCredentials() => HappyFoxCredentials().Load()
            ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab.");

        async Task<string?> ReviewClosureFieldsAsync(string reference)
        {
            if (busy) return null;
            var priorFeedback = feedback.Text;
            busy = true;
            link.Enabled = pull.Enabled = close.Enabled = false;
            UpdateComposer();
            feedback.Text = "Checking HappyFox closure requirements…";
            try { return await PromptForHappyFoxClosureFieldsAsync(dialog, reference); }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed) MessageBox.Show(dialog, ex.Message, "HappyFox closure requirements");
                return null;
            }
            finally
            {
                busy = false;
                if (!dialog.IsDisposed)
                {
                    feedback.Text = priorFeedback;
                    close.Enabled = true;
                    RenderDetails();
                }
            }
        }

        editProperties.Click += async (_, _) =>
        {
            if (busy || !OwnerToolsVisible) return;
            var reference = ticket.HappyFoxTicket;
            var previousFeedback = feedback.Text;
            HappyFoxTicketProperties properties;
            HappyFoxApiCredentials credentials;
            busy = true;
            link.Enabled = pull.Enabled = close.Enabled = false;
            UpdateComposer();
            feedback.Text = "Loading assignee and status from HappyFox…";
            try
            {
                credentials = RequireHappyFoxCredentials();
                properties = await HappyFoxTicketApi.ReadTicketPropertiesAsync(credentials, reference);
            }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed) MessageBox.Show(dialog, ex.Message, "Edit HappyFox ticket");
                return;
            }
            finally
            {
                busy = false;
                if (!dialog.IsDisposed)
                {
                    feedback.Text = previousFeedback;
                    pull.Enabled = close.Enabled = true;
                    link.Enabled = ticket.HappyFoxTicket == "Awaiting HappyFox number";
                    UpdateComposer();
                }
            }

            if (dialog.IsDisposed || !OwnerToolsVisible) return;
            using var editor = new Dialogs.HappyFoxTicketPropertiesDialog(properties);
            if (editor.ShowDialog(dialog) != DialogResult.OK) return;
            var assignee = editor.AssigneeId;
            var status = editor.StatusId;
            var fields = status != properties.StatusId && properties.Statuses.Any(item => item.Id == status && item.IsCompleted)
                ? await ReviewClosureFieldsAsync(reference) : "";
            if (fields is null || dialog.IsDisposed) return;
            feedback.Text = "Updating HappyFox ticket…";
            await SaveEditAsync(async () =>
            {
                var updated = await HappyFoxTicketApi.UpdateTicketPropertiesAsync(credentials, properties, assignee, status, fields);
                try
                {
                    await Task.Run(() => TicketEdits().ImportTickets([updated], "HappyFox ticket properties", DateTimeOffset.UtcNow));
                    return "Changes confirmed in HappyFox.";
                }
                catch (Exception ex)
                {
                    Log("Could not refresh cached HappyFox ticket properties: " + ex.Message, AppLogLevel.Warning);
                    return "Changes confirmed in HappyFox. Refresh the Tickets tab to update this view.";
                }
            });
        };

        async Task SubmitReplyAsync(bool requestClose, bool isPrivateNote = false)
        {
            if (busy || !OwnerToolsVisible) return;
            var selected = ticket;
            var text = comment.Text.Trim();
            var images = screenshots.Snapshot();
            if (text.Length == 0 && images.Count > 0) text = "Screenshot attached.";
            if (!requestClose && text.Length == 0) return;
            var fields = "";
            if (requestClose)
            {
                var prompt = text.Length > 0
                    ? $"Send this reply and close {selected.HappyFoxTicket} in HappyFox?"
                    : $"Close {selected.HappyFoxTicket} in HappyFox?";
                if (MessageBox.Show(dialog, prompt, "Close ticket", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                var enteredFields = await ReviewClosureFieldsAsync(selected.HappyFoxTicket);
                if (enteredFields is null || dialog.IsDisposed) return;
                fields = enteredFields;
            }

            feedback.Text = isPrivateNote ? "Posting private note…" : requestClose ? "Submitting to HappyFox…" : "Sending reply to HappyFox…";
            await SaveEditAsync(async () =>
            {
                var queued = await Task.Run(() =>
                {
                    _ = RequireHappyFoxCredentials();
                    var staged = HappyFoxScreenshots.Stage(images);
                    try { return TicketEdits().QueueHappyFoxReply(selected, _suUsername, text, requestClose, staged, isPrivateNote, fields); }
                    catch { HappyFoxScreenshots.Delete(staged); throw; }
                });
                var pendingMessage = isPrivateNote ? "HappyFox private note queued."
                    : requestClose ? "HappyFox closure queued." : "HappyFox reply queued.";
                try
                {
                    await ProcessTicketUpdatesAsync(queued.Id);
                    var result = await Task.Run(() => TicketUpdates().Load().FirstOrDefault(update => update.Id == queued.Id));
                    return string.IsNullOrWhiteSpace(result?.Detail) ? pendingMessage : result.Detail;
                }
                catch (Exception ex)
                {
                    Log("Could not check the queued HappyFox reply: " + ex.Message, AppLogLevel.Warning);
                    return pendingMessage;
                }
            }, () => { comment.Clear(); screenshots.Reset(); });
        }

        sendReply.Click += async (_, _) => await SubmitReplyAsync(requestClose: false);
        closeTicket.Click += async (_, _) => await SubmitReplyAsync(requestClose: true);
        privateNote.Click += async (_, _) => await SubmitReplyAsync(requestClose: false, isPrivateNote: true);
        pull.Click += async (_, _) =>
        {
            if (busy || !OwnerToolsVisible) return;
            var reference = ticket.HappyFoxTicket;
            feedback.Text = "Reading the HappyFox conversation…";
            await SaveEditAsync(async () =>
            {
                var count = await Task.Run(async () =>
                {
                    var replies = await HappyFoxTicketApi.ReadRequesterRepliesAsync(RequireHappyFoxCredentials(), reference);
                    return TicketEdits().ImportReplies(replies);
                });
                return count == 0 ? "No new requester replies in HappyFox." : $"Imported {count} requester replies from HappyFox.";
            });
        };
        copy.Click += (_, _) => { try { Clipboard.SetText(summary.Text + "\r\n\r\n" + copyText); } catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Copy details"); } };
        open.Click += (_, _) =>
        {
            if (!OwnerToolsVisible || AssetTicketEditsStore.StaffTicketUrl(ticket.HappyFoxTicket) is not { } url) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Open ticket"); }
        };

        buttons.Controls.AddRange([close, open, link, pull, copy]);
        dialog.Controls.Add(details);
        dialog.Controls.Add(summary);
        dialog.Controls.Add(composer);
        dialog.Controls.Add(buttons);
        dialog.CancelButton = close;
        RenderDetails();
        dialog.Shown += (_, _) => details.ScrollToLatest();
        dialog.ShowDialog(owner ?? this);
    }
}

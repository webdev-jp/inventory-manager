using System.Text.Json;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private System.Windows.Forms.Timer? _ticketUpdatesTimer;
    private bool _ticketUpdatesRunning;
    private DateTimeOffset _ticketUpdatesFloor;
    private DateTimeOffset _ticketUpdatesFrom;
    private string _ticketUpdatesCursor="";
    private ToolStripMenuItem? _ticketUpdatesMenu;
    private string? _ticketUpdatesLastError;
    private string TicketUpdatesPath => Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "ticket-updates.json");
    private string OnboardingFailureNoticesPath => Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "onboarding-failure-notifications.json");
    private TicketUpdateStore TicketUpdates() => new(TicketUpdatesPath);
    private TicketUpdateStore OnboardingFailureNotices() => new(OnboardingFailureNoticesPath);
    private sealed record TicketCursor(DateTimeOffset EnabledAt,DateTimeOffset Cursor);
    private void InitializeTicketUpdates()
    {
        _ticketUpdatesCursor=Path.ChangeExtension(LoanerEmailFolderPath(_suUsername),"ticket-cursor.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_ticketUpdatesCursor)!);
        if(File.Exists(_ticketUpdatesCursor)){
            var cursor=JsonSerializer.Deserialize<TicketCursor>(File.ReadAllText(_ticketUpdatesCursor))??throw new InvalidDataException("Ticket cursor is unreadable.");
            if(cursor.EnabledAt==default||cursor.Cursor<cursor.EnabledAt||cursor.Cursor>DateTimeOffset.UtcNow.AddMinutes(5))throw new InvalidDataException("Ticket cursor has invalid dates. Existing history was preserved; no backfill was started.");
            _ticketUpdatesFloor=cursor.EnabledAt;_ticketUpdatesFrom=cursor.Cursor;
        }else{
            _ticketUpdatesFloor=_ticketUpdatesFrom=DateTimeOffset.UtcNow;
            File.WriteAllText(_ticketUpdatesCursor,JsonSerializer.Serialize(new TicketCursor(_ticketUpdatesFloor,_ticketUpdatesFrom)));
        }
        _ticketUpdatesTimer = new();
        UpdateTicketUpdatePolling();
        _ticketUpdatesTimer.Tick+=async(_,_)=>await ProcessTicketUpdatesAsync();
        _ticketUpdatesTimer.Start();
        FormClosed+=(_,_)=>_ticketUpdatesTimer.Dispose();
        Shown+=async(_,_)=>await ProcessTicketUpdatesAsync();
    }
    private void UpdateTicketUpdatePolling()
    {
        if (_ticketUpdatesTimer is not null)
            _ticketUpdatesTimer.Interval = OwnerToolsVisible ? 10_000 : 30_000;
    }

    private bool CanAccessTicketUpdate(TicketUpdate update) => InventoryActionPolicy.CanAccessTicketUpdate(_suUsername, update, _basicSuView);

    private void ReportTicketAction(string action,string target,string summary,string? ticket=null)
    {
        if(TicketRequirement.IsDeviceImport||TicketRequirement.IsAdReconciliation)return;
        if (TicketRequirement.HasScopedBypass) ticket = TicketRequirement.Current;
        if(string.IsNullOrWhiteSpace(ticket??TicketRequirement.Current))ticket=TicketRequirement.Require();
        if(TicketRequirement.IsBypass(ticket??TicketRequirement.Current))
        {
            TicketRequirement.Require(ticket??TicketRequirement.Current);
            _audit.Record(SecurityEventType.OwnerTicketBypassUsed,SecuritySeverity.Info,_suUsername,target,$"Ticket email skipped for {action}; override reference: {ticket??TicketRequirement.Current}. Action results remain in the audit history.");
            return;
        }
        _audit.Record(SecurityEventType.TicketActionReported,SecuritySeverity.Info,_suUsername,target,
            JsonSerializer.Serialize(new TicketActionPayload(action,summary,TicketReference.Normalize(ticket??TicketRequirement.Current))));
    }
    private void ReportOffboardingTicket(string sessionPath,string username,string expectedSid)
    {
        var session=InventoryManager.Core.Offboarding.OffboardingOutcomeEvaluator.TryParseSession(TryReadAllText(sessionPath));
        var payload=TicketUpdateEvidence.Offboarding(session,username,expectedSid,_store.Items);
        if(payload is not null)ReportTicketAction(payload.Action,username,payload.Summary,payload.Ticket);
    }
    private Task<bool> ConfirmTicketClosureAsync(TicketUpdate job,TicketMail source)
        =>ReviewTicketClosureAsync(job,source,[job]);
    private Task<bool> ReviewTicketClosureAsync(TicketUpdate job,TicketMail source,IReadOnlyList<TicketUpdate> related)
    {
        if(job.Action=="Repair completed"&&HappyFoxTicketRouting.ShouldClose(job))return Task.FromResult(true);
        if(IsDisposed||Disposing||!HappyFoxTicketRouting.IsClosePromptPilot(_suUsername)||!job.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase))return Task.FromResult(false);
        var actions=string.Join("\r\n",related.Select(j=>$"• {j.Action}: {j.Target}").Distinct());
        var close=MessageBox.Show(this,
            $"Found ticket {job.Ticket} in Outlook:\r\n{source.Subject}\r\n\r\nUpdates in this batch:\r\n{actions}\r\n\r\nClose this ticket when sending these updates? This choice applies once to the listed updates in this batch.\r\n\r\nYes: request Closed and assign it to {HappyFoxTicketRouting.Assignee(job.Actor)}.\r\nNo: send the updates without changing status or assignee.\r\n\r\nThe email match does not confirm the ticket's current HappyFox status.",
            "Close existing ticket?",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
        _audit.Record(SecurityEventType.TicketUpdateRequested,SecuritySeverity.Info,_suUsername,job.Target,$"Existing-ticket closure review for update {job.Id}; ticket {job.Ticket}; operator selected {(close?"Close":"Leave unchanged")}; reviewed batch updates: {string.Join(", ",related.Select(j=>j.Id))}. No email submitted by this review.");
        return Task.FromResult(close);
    }
    private async Task ProcessTicketUpdatesAsync(string? priorityReply = null)
    {
        if(_ticketUpdatesRunning||IsDisposed)return;_ticketUpdatesRunning=true;
        try{
            await CheckBackgroundOnboardingAsync();
            var to=DateTimeOffset.UtcNow;var from=_ticketUpdatesFrom;var actor=_suUsername;var queue=TicketUpdates();
            var ownerTicketTools = OwnerToolsVisible;
            await Task.Run(()=>{
                queue.CancelOnboardingFailureReplies();
                var onboarding=new InventoryManager.Core.Onboarding.OnboardingJobStore(_store.DataFilePath);
                var failureNotices=OnboardingFailureNotices();
                var staged = new List<TicketUpdate>();
                var stagedFailures = new List<TicketUpdate>();
                var stagedAccounts = new List<TicketUpdate>();
                var knownFailures=failureNotices.Load().Select(j=>j.Id).ToHashSet(StringComparer.Ordinal);
                foreach(var job in onboarding.All().Where(j=>!j.Complete))
                {
                    if(knownFailures.Contains("onboarding-background-failure-"+job.Id))continue;
                    var requestPath=Path.Combine(onboarding.Root,job.Id+".automation.request.json");
                    var statusPath=Path.Combine(onboarding.Root,job.Id+".automation.status.json");
                    if(!File.Exists(requestPath)||!File.Exists(statusPath))continue;
                    var request=JsonSerializer.Deserialize<InventoryManager.Core.Onboarding.OnboardingAutomationRequest>(File.ReadAllText(requestPath));
                    if(request is null || !request.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase) ||
                        !request.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase))continue;
                    using var status=JsonDocument.Parse(File.ReadAllText(statusPath));
                    if(status.RootElement.GetProperty("RequestId").GetString()!=request.RequestId)continue;
                    var notice=OnboardingMailPolicy.BackgroundFailure(status.RootElement,request,job);
                    if (notice is not null) stagedFailures.Add(notice);
                }
                var inventory = new InventoryManager.Core.Persistence.InventoryStore(_store.DataFilePath);
                inventory.Load();
                if (ownerTicketTools)
                {
                    var queuedIds = queue.Load().Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var comment in TicketEdits().Load().Comments.Where(c => c.SendToHappyFox &&
                        c.Actor.Equals(actor, StringComparison.OrdinalIgnoreCase) &&
                        c.Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && !queuedIds.Contains(c.Id)))
                        staged.Add(comment.ToUpdate());
                }
                foreach (var update in inventory.Items.Where(i => i["AssetDetails"].Contains("RepairOrders", StringComparison.Ordinal))
                    .SelectMany(DeviceRepairs.TicketUpdates)
                    .Where(j => j.Actor.Equals(actor, StringComparison.OrdinalIgnoreCase) &&
                        j.Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ))
                    staged.Add(update);
                var events=new[]{_audit,_inventoryAudit}.OfType<ISecurityLogReader>().SelectMany(r=>r.ReadAll()).Select(r=>r.Event)
                    .Where(e=>e.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase)&&e.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e=>e.TimestampUtc,StringComparer.Ordinal).ToArray();
                foreach(var e in events){
                    if(!DateTimeOffset.TryParse(e.TimestampUtc,out var at)||at<from||at<_ticketUpdatesFloor||at>to)continue;
                    var update=TicketUpdateEvidence.From(e,events);
                    if (update is null) continue;
                    if (HappyFoxAccountReplies.Handles(update)) stagedAccounts.Add(HappyFoxAccountReplies.Prepare(update));
                    else (OnboardingMailPolicy.IsFailureNotice(update) ? stagedFailures : staged).Add(update);
                }
                if (stagedAccounts.Count > 0)
                {
                    var priorIds = queue.Load().Select(job => job.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    HappyFoxAccountReplies.Queue(_store.DataFilePath).AddRange(stagedAccounts.Where(job => !priorIds.Contains(job.Id)).ToArray());
                }
                queue.AddRange(staged);
                failureNotices.AddRange(stagedFailures);
                var next=to.AddMinutes(-2);if(next<_ticketUpdatesFloor)next=_ticketUpdatesFloor;
                var tmp=_ticketUpdatesCursor+".tmp";File.WriteAllText(tmp,JsonSerializer.Serialize(new TicketCursor(_ticketUpdatesFloor,next)));File.Move(tmp,_ticketUpdatesCursor,true);
            });
            _ticketUpdatesFrom=to.AddMinutes(-2);if(_ticketUpdatesFrom<_ticketUpdatesFloor)_ticketUpdatesFrom=_ticketUpdatesFloor;
            await Task.Run(()=>queue.HoldUnapprovedNameChanges(actor,Environment.MachineName));
            var pending=await Task.Run(()=>queue.Load().Where(j=>j.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase)&&j.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase)&&j.State=="Pending" && !HappyFoxAccountReplies.Handles(j) && !HappyFoxTicketApi.IsRepairReply(j) && InventoryActionPolicy.CanAccessTicketUpdate(actor, j, basicView: !ownerTicketTools)).OrderByDescending(j => j.Id == priorityReply).Take(10).ToArray());
            var failureQueue=OnboardingFailureNotices();
            var notices=await Task.Run(()=>failureQueue.Load().Where(j=>j.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase)&&j.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase)&&j.State=="Pending").Take(5).ToArray());
            pending=pending.Concat(notices).ToArray();
            var closureReview=new TicketClosureBatchReview(pending);
            foreach(var job in pending){
                if(IsDisposed)break;
                if (!CanAccessTicketUpdate(job)) continue;
                try{
                    if (job.CreateViaHappyFox)
                    {
                        var number = await Task.Run(async () =>
                        {
                            var saved = HappyFoxCredentials().Load()
                                ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab, then retry this entry.");
                            return await HappyFoxTicketApi.SubmitCreateAsync(saved, job, queue);
                        });
                        _audit.Record(SecurityEventType.TicketUpdateSubmitted, SecuritySeverity.Info, actor, job.Target,
                            $"Update {job.Id} created HappyFox ticket {number}.");
                        Log($"HappyFox ticket {number} created for {job.RequesterName}.");
                        if (_tabs.SelectedTab == _ticketsTab) await RefreshTicketsTabAsync();
                        continue;
                    }
                    if (job.Action == AssetTicketComment.Action)
                    {
                        await Task.Run(async () =>
                        {
                            var credentials = HappyFoxCredentials().Load()
                                ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab, then retry this reply.");
                            await HappyFoxTicketApi.SubmitReplyAsync(credentials, job, queue);
                        });
                        _audit.Record(SecurityEventType.TicketUpdateSubmitted, SecuritySeverity.Info, actor, job.Target,
                            $"Update {job.Id} posted directly to HappyFox ticket {job.Ticket}; closure requested: {job.CloseRequested}; private note: {job.HappyFoxPrivateNote}.");
                        Log(job.HappyFoxPrivateNote ? $"Private note posted in HappyFox: {job.Ticket}."
                            : job.CloseRequested ? $"Closure request processed by HappyFox: {job.Ticket}." : $"Reply posted in HappyFox: {job.Ticket}.");
                        continue;
                    }
                    await OutlookTicketUpdate.SubmitAsync(job,LoadLoanerEmailFolder(actor),OnboardingMailPolicy.IsFailureNotice(job)?failureQueue:queue,_audit,
                        (update,mail)=>closureReview.Review(update,mail,related=>ReviewTicketClosureAsync(update,mail,related)));
                    Log(OnboardingMailPolicy.IsFailureNotice(job)?$"Onboarding failure notice submitted to Outlook for {job.Target}; recipient {OnboardingMailPolicy.FailureRecipient}. No helpdesk reply was sent.":$"Ticket update submitted to Outlook: {job.Action}; {job.Target}; {(job.Ticket.Length>0?job.Ticket:"new helpdesk ticket requested")}. Helpdesk delivery is not independently confirmed.");
                }catch(Exception ex){
                    await Task.Run(()=>(OnboardingMailPolicy.IsFailureNotice(job)?failureQueue:queue).Attention(job.Id,ex.Message));
                    _audit.Record(SecurityEventType.TicketUpdateFailed,SecuritySeverity.Warning,actor,job.Target,$"Update {job.Id}: {ex.Message}");
                    Log($"Ticket update needs attention for {job.Target}: {ex.Message}. Use File > Ticket email updates.",AppLogLevel.Warning);
                }
            }
            var count=await Task.Run(()=>queue.Load().Concat(failureQueue.Load()).Count(j=>CanAccessTicketUpdate(j)&&InventoryActionPolicy.CanViewTicketEmailUpdate(actor,j.Actor,_basicSuView)&&j.State is "WaitingForTicket" or "NeedsAttention" or "Unknown" or "Sending" or "Pending"));
            if(_ticketUpdatesMenu is not null)_ticketUpdatesMenu.Text=$"Ticket email updates ({count})...";
            _ticketUpdatesLastError=null;
        }catch(Exception ex){if(_ticketUpdatesLastError!=ex.Message){_ticketUpdatesLastError=ex.Message;Log("Ticket updates could not be processed: "+ex.Message,AppLogLevel.Warning);}}
        finally{_ticketUpdatesRunning=false;}
    }
    private void ShowTicketUpdates(bool happyFoxAccountsOnly = false)
    {
        if (happyFoxAccountsOnly ? !OwnerToolsVisible : !CanShowAction(RestrictedInventoryAction.TicketEmailUpdates)) return;
        using var dialog=new Form{Text=happyFoxAccountsOnly ? "HappyFox action updates" : OwnerToolsVisible?"Ticket email updates — all operators":"Ticket email updates",ClientSize=new Size(1000,610),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false};
        var list=new ListBox{Dock=DockStyle.Top,Height=210,HorizontalScrollbar=true};
        var search=new TextBox{Dock=DockStyle.Top,PlaceholderText="Filter by operator, user/device, ticket, status or error"};
        var preview=new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both};
        var ticket=new TextBox{Width=140,PlaceholderText="Ticket #"};var create=new CheckBox{Text="Create ticket",AutoSize=true};
        create.CheckedChanged+=(_,_)=>ticket.Enabled=!create.Checked;
        var laptop=new CheckBox{Text="Laptop physically received",AutoSize=true};var phone=new CheckBox{Text="Phone physically received",AutoSize=true};
        var controls=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=135,Padding=new Padding(8),WrapContents=true};
        var hint=new Label{Dock=DockStyle.Bottom,Height=42,Text="Check the result for each submission. Sending or Unknown entries cannot be retried automatically. Other operators’ entries are read-only."};
        TicketUpdate[] rows = [], loadedRows = [];
        var reloadVersion = 0;
        TicketUpdate? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < rows.Length ? rows[list.SelectedIndex] : null;
        var manageButtons=new List<Button>();
        Button? chooseControl=null;
        var accountQueue = HappyFoxAccountReplies.Queue(_store.DataFilePath);
        bool CanManage(TicketUpdate row)=>CanAccessTicketUpdate(row)&&row.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase)&&!OnboardingMailPolicy.IsFailureNotice(row);
        async void Reload()
        {
            var version = ++reloadVersion;
            var actor = _suUsername;
            var basicView = _basicSuView;
            try
            {
                var snapshot = await Task.Run(() =>
                {
                    if (happyFoxAccountsOnly)
                        return accountQueue.Load().Where(job =>
                                InventoryActionPolicy.CanViewTicketEmailUpdate(actor, job.Actor, basicView))
                            .OrderByDescending(job => job.At).ToArray();
                    var queue = TicketUpdates();
                    var entries = queue.Load();
                    var auditEvents = new[] { _audit, _inventoryAudit }.OfType<ISecurityLogReader>()
                        .SelectMany(reader => reader.ReadAll())
                        .Where(row => SecurityEventChain.ComputeHash(row.PrevHash, row.Event) == row.Hash)
                        .Select(row => row.Event).Distinct().ToArray();
                    var recovered = TicketUpdateRecovery.MissingPasswordEmails(auditEvents, entries)
                        .Where(job => InventoryActionPolicy.CanViewTicketEmailUpdate(actor, job.Actor, basicView)).ToArray();
                    if (recovered.Length > 0)
                    {
                        queue.AddRange(recovered);
                        entries = queue.Load();
                    }
                    return entries.Concat(OnboardingFailureNotices().Load())
                        .Where(job => InventoryActionPolicy.CanAccessTicketUpdate(actor, job, basicView)
                            && InventoryActionPolicy.CanViewTicketEmailUpdate(actor, job.Actor, basicView))
                        .DistinctBy(job => job.Id).OrderByDescending(job => job.At).ToArray();
                });
                if (dialog.IsDisposed || version != reloadVersion) return;
                var id = Selected()?.Id;
                loadedRows = snapshot;
                RenderRows(id);
            }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed && version == reloadVersion) MessageBox.Show(dialog, ex.Message, "Ticket updates");
            }
        }
        void RenderRows(string? id)
        {
            var term = search.Text;
            rows = term.Length == 0 ? loadedRows : loadedRows.Where(job =>
                string.Join(" ", job.Actor, job.Target, job.Machine, job.Ticket, job.Action, job.State, job.Detail, job.Summary)
                    .Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var row in rows) list.Items.Add($"{row.At.ToLocalTime():g} | {row.Actor} | {row.Machine} | {row.State} | {row.Ticket} | {row.Action} | {row.Target}");
                if (rows.Length > 0) list.SelectedIndex = Math.Max(0, Array.FindIndex(rows, row => row.Id == id));
                else
                {
                    preview.Clear();
                    foreach (var button in manageButtons) button.Enabled = false;
                    if (chooseControl is not null) chooseControl.Enabled = false;
                }
            }
            finally { list.EndUpdate(); }
        }
        void Button(string label,Action work){
            var button=new Button{Text=label,AutoSize=true};
            var changes=label is "Retry selected" or "Cancel update" or "Send confirmed equipment receipt";
            if(changes)manageButtons.Add(button);
            button.Click+=(_,_)=>{try{if(changes&&(Selected() is not {} row||!CanManage(row)))throw new InvalidOperationException("Entries from other operators are available for review. Send or retry through the originating account.");work();Reload();}catch(Exception ex){MessageBox.Show(dialog,ex.Message,"Ticket update");}};
            controls.Controls.Add(button);
        }
        list.SelectedIndexChanged+=(_,_)=>{
            if(Selected() is not {} row)return;
            string message;try{message=TicketUpdateEvidence.Body(row);}catch(InvalidOperationException ex){message=row.Summary+"\r\n\r\nEmail blocked: "+ex.Message;}
            preview.Text=$"Operator: {row.Actor}\r\nOriginating computer: {row.Machine}\r\nSubmitted as: {row.SubmittedAs}\r\nStatus: {row.State}\r\nResult / error: {row.Detail}\r\n\r\n{message}";
            ticket.Text=row.Ticket;create.Checked=row.CreateNew;
            var manage=CanManage(row);ticket.ReadOnly=!manage || row.CreateViaHappyFox || HappyFoxTicketApi.IsRepairReply(row);create.Enabled=!happyFoxAccountsOnly && manage&&row.AllowMissingTicketCreation&&!row.CreateViaHappyFox;
            laptop.Checked=phone.Checked=false;laptop.Enabled=phone.Enabled=manage;
            foreach(var button in manageButtons)button.Enabled=manage;
            if(chooseControl is not null)chooseControl.Enabled=manage&&!row.CreateViaHappyFox&&row.Action!=AssetTicketComment.Action&&!HappyFoxAccountReplies.Handles(row)&&!HappyFoxTicketApi.IsRepairReply(row);
        };
        controls.Controls.Add(ticket);
        if (!happyFoxAccountsOnly) controls.Controls.Add(create);
        var retry = new Button { Text = "Retry selected", AutoSize = true };
        manageButtons.Add(retry);
        controls.Controls.Add(retry);
        retry.Click += async (_, _) =>
        {
            if (Selected() is not { } row || !CanManage(row) || _ticketUpdatesRunning) return;
            retry.Enabled = false;
            try
            {
                if (!row.Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Retry this update on its originating PC: " + row.Machine);
                var queue = happyFoxAccountsOnly ? accountQueue : TicketUpdates();
                if (OwnerToolsVisible && row.State == "NeedsAttention" && (row.CloseRequested && row.Action == AssetTicketComment.Action
                    || HappyFoxTicketApi.IsRepairReply(row) && HappyFoxTicketRouting.ShouldClose(row)))
                {
                    var fields = await PromptForHappyFoxClosureFieldsAsync(dialog, row.Ticket);
                    if (fields is null || dialog.IsDisposed) return;
                    await Task.Run(() => queue.ConfigureClosureRetry(row, _suUsername, fields));
                }
                else if (row.CreateViaHappyFox && row.HappyFoxOptions is { } options && row.State == "NeedsAttention")
                {
                    var fields = await Task.Run(async () =>
                    {
                        var credentials = HappyFoxCredentials().Load()
                            ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab.");
                        return await HappyFoxTicketApi.ReadTicketFieldsAsync(credentials, options.CategoryId);
                    });
                    if (dialog.IsDisposed) return;
                    var values = options.CustomFieldsJson;
                    if (fields.Count > 0)
                    {
                        using var customFields = new Dialogs.HappyFoxTicketFieldsDialog(fields, values);
                        if (customFields.ShowDialog(dialog) != DialogResult.OK) return;
                        values = customFields.ValuesJson;
                    }
                    await Task.Run(() => queue.ConfigureHappyFoxCreateRetry(row, values));
                }
                else
                {
                    if (HappyFoxAccountReplies.Handles(row))
                    {
                        var reference = TicketReference.Normalize(ticket.Text);
                        if (AssetTicketEditsStore.StaffTicketUrl(reference) is null)
                            throw new InvalidOperationException("Enter the existing HappyFox ticket number.");
                        if (row.Action == "User name changed")
                            _audit.Record(SecurityEventType.TicketUpdateRequested, SecuritySeverity.Info, _suUsername, row.Target,
                                $"Operator approved name-change ticket update {row.Id} for submission.");
                        if (!happyFoxAccountsOnly)
                            TicketUpdates().MoveAccountUpdateTo(row, accountQueue);
                        _audit.Record(SecurityEventType.TicketUpdateRequested, SecuritySeverity.Info, _suUsername, row.Target,
                            $"Operator linked HappyFox account update {row.Id} to {reference}.");
                        accountQueue.Configure(row.Id, _suUsername, reference, createNew: false);
                    }
                    else queue.Configure(row.Id, _suUsername, create.Checked ? "" : ticket.Text, create.Checked);
                }
                if (!HappyFoxAccountReplies.Handles(row)) await ProcessTicketUpdatesAsync();
            }
            catch (Exception ex)
            {
                if (!dialog.IsDisposed) MessageBox.Show(dialog, ex.Message, "Ticket update");
            }
            finally
            {
                if (!dialog.IsDisposed) Reload();
            }
        };
        Button("Cancel update",()=>{if(Selected() is {} row){(happyFoxAccountsOnly ? accountQueue : TicketUpdates()).Cancel(row.Id,_suUsername);_audit.Record(SecurityEventType.TicketUpdateCancelled,SecuritySeverity.Info,_suUsername,row.Target,$"Update {row.Id} cancelled; original action retained.");}});
        if (!happyFoxAccountsOnly && OwnerToolsVisible)
        {
            var retryStatus = new Button { Text = "Retry HappyFox status", AutoSize = true, Visible = false };
            controls.Controls.Add(retryStatus);
            list.SelectedIndexChanged += (_, _) => retryStatus.Visible = Selected() is { HappyFoxStatusPending: true } statusJob && CanManage(statusJob);
            retryStatus.Click += async (_, _) =>
            {
                if (Selected() is not { HappyFoxStatusPending: true } job || !CanManage(job) || _ticketUpdatesRunning) return;
                _ticketUpdatesRunning = true;
                retryStatus.Enabled = false;
                try
                {
                    await Task.Run(async () =>
                    {
                        var credentials = HappyFoxCredentials().Load() ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab.");
                        await HappyFoxTicketApi.RetryCreatedTicketStatusAsync(credentials, job, TicketUpdates());
                    });
                }
                catch (Exception ex)
                {
                    if (!dialog.IsDisposed) MessageBox.Show(dialog, ex.Message, "HappyFox status");
                }
                finally
                {
                    _ticketUpdatesRunning = false;
                    if (!dialog.IsDisposed) { retryStatus.Enabled = true; Reload(); }
                }
            };
        }
        Button("Refresh",()=>{});
        if (!happyFoxAccountsOnly)
        {
            controls.Controls.AddRange([laptop,phone]);
            Button("Loaner updates...",()=>ShowLoanerTicketEmailUpdates(true));
            var choose=new Button{Text="Choose matching email...",AutoSize=true};chooseControl=choose;controls.Controls.Add(choose);
            choose.Click+=async(_,_)=>{
                var job=Selected();if(job is null || job.CreateViaHappyFox || job.Action == AssetTicketComment.Action || HappyFoxAccountReplies.Handles(job) || HappyFoxTicketApi.IsRepairReply(job))return;
                if(!CanManage(job)){MessageBox.Show(dialog,"This entry belongs to another operator and is available for review only.");return;}
                if(_ticketUpdatesRunning){MessageBox.Show(dialog,"Wait for the current ticket processing to finish, then try again.");return;}
                _ticketUpdatesRunning=true;choose.Enabled=false;
                try{
                    if(job.State is "Sending" or "Unknown" or "Submitted")throw new InvalidOperationException("Check Outlook/helpdesk before attempting another submission.");
                    if(!job.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Review on the originating PC: "+job.Machine);
                    if(create.Checked)throw new InvalidOperationException("Uncheck Create ticket to choose an existing ticket email.");
                    var reference=TicketReference.Normalize(ticket.Text);if(reference.Length==0)throw new InvalidOperationException("Enter the existing ticket number first.");
                    var folder=LoadLoanerEmailFolder(_suUsername);var matches=await OutlookLoanerTicketReply.FindAsync(reference,folder);
                    if(matches.Count==0)throw new InvalidOperationException("No matching email was found. Retry selected will request a new ticket from the helpdesk.");
                    using var picker=new Form{Text="Choose the ticket email to reply to",ClientSize=new Size(900,330),StartPosition=FormStartPosition.CenterParent};
                    var mails=matches.OrderByDescending(m=>m.Received).ToArray();var options=new ListBox{Dock=DockStyle.Fill,HorizontalScrollbar=true};
                    foreach(var mail in mails)options.Items.Add($"{mail.Received:g} | {mail.ReplyAddress} | {mail.Subject}");
                    options.SelectedIndex=-1;var send=new Button{Text="Reply to selected email",Dock=DockStyle.Bottom,Height=36};
                    send.Click+=(_,_)=>{if(options.SelectedIndex>=0)picker.DialogResult=DialogResult.OK;};picker.Controls.Add(options);picker.Controls.Add(send);
                    if(picker.ShowDialog(dialog)!=DialogResult.OK)return;
                    var queue=TicketUpdates();queue.Configure(job.Id,_suUsername,reference,false);job=queue.Load().Single(j=>j.Id==job.Id);
                    await OutlookTicketUpdate.SubmitChosenAsync(job,mails[options.SelectedIndex],folder,queue,_audit,ConfirmTicketClosureAsync);
                    Log($"Ticket update submitted to the selected Outlook thread: {job.Target}, {job.Ticket}.");
                }catch(Exception ex){try{TicketUpdates().Attention(job.Id,ex.Message);}catch{}Log("Ticket email review failed: "+ex.Message,AppLogLevel.Warning);MessageBox.Show(dialog,ex.Message,"Ticket update");}
                finally{_ticketUpdatesRunning=false;choose.Enabled=true;Reload();}
            };
            Button("Send confirmed equipment receipt",()=>{
                if(Selected() is not {} row)return;
                if(!laptop.Checked&&!phone.Checked)throw new InvalidOperationException("Select only equipment you have physically received.");
                var text="Operator confirmed physical receipt: "+string.Join(" and ",new[]{laptop.Checked?"laptop":null,phone.Checked?"phone":null}.OfType<string>())+".";
                ReportTicketAction("Equipment physically received",row.Target,text,create.Checked?TicketRequirement.NewRequest():TicketRequirement.Validate(ticket.Text));_ = ProcessTicketUpdatesAsync();
            });
        }
        search.TextChanged+=(_,_)=>RenderRows(Selected()?.Id);
        dialog.Shown += (_, _) => Reload();
        dialog.Controls.Add(preview);dialog.Controls.Add(list);dialog.Controls.Add(hint);dialog.Controls.Add(controls);dialog.Controls.Add(search);RenderRows(null);dialog.ShowDialog(this);
    }
}



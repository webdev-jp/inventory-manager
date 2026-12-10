using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Logging;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private readonly SemaphoreSlim _loanerEmailGate = new(1, 1);
    private string LoanerEmailQueuePath => Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "loaner-ticket-emails.json");
    private LoanerTicketEmailStore LoanerEmailQueue() => new(LoanerEmailQueuePath);
    private static string LoanerEmailFolderPath(string actor) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InventoryManager", "LoanerTicketEmail", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor.ToLowerInvariant()))) + ".json");
    private static TicketEmailFolder? LoadLoanerEmailFolder(string actor)
    {
        var path = LoanerEmailFolderPath(actor);
        return File.Exists(path) ? JsonSerializer.Deserialize<TicketEmailFolder>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Loaner ticket email folder settings are unreadable. Choose the folder again.") : null;
    }
    private void ChooseLoanerEmailFolder()
    {
        try
        {
            var chosen = ClassicOutlookNewHireReader.PickFolder(); if (chosen is null) return;
            var settings = new TicketEmailFolder(chosen.Value.EntryId, chosen.Value.StoreId, chosen.Value.FolderPath);
            var path = LoanerEmailFolderPath(_suUsername); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
            _audit.Record(SecurityEventType.TicketUpdateRequested, SecuritySeverity.Info, _suUsername, "Folder configuration", "Task and loaner ticket replies will search " + settings.FolderPath + " and its subfolders in this Windows Outlook profile.");
            Log($"Ticket email folder: {settings.FolderPath}. Task and loaner updates use this mailbox's sending account.");
        }
        catch (Exception ex) { Log("Could not configure ticket email folder: " + ex.Message, AppLogLevel.Warning); MessageBox.Show(this, ex.Message, "Ticket email folder"); }
    }

    private async Task QueueLoanerTicketEmailAsync(LoanerLink link, string person, string original, string loaner, InventoryManager.Core.Ad.IAdService ad,
        bool returned = false, string loanerModel = "", string loanerSerial = "")
    {
        var completedAt = DateTimeOffset.UtcNow;
        if(Core.Tickets.TicketRequirement.IsBypass(link.Ticket))
        {
            Core.Tickets.TicketRequirement.Require(link.Ticket);
            _audit.Record(SecurityEventType.OwnerTicketBypassUsed,SecuritySeverity.Info,_suUsername,person,$"Loaner ticket email skipped; override reference: {link.Ticket}; loaner {loaner}; returned: {returned}.");
            return;
        }
        try
        {
            var signature = link.Actor;
            try
            {
                var operatorUser = await Task.Run(() => ad.GetUser(link.Actor));
                if (operatorUser is not null && !string.IsNullOrWhiteSpace(operatorUser.GivenName + operatorUser.Surname))
                    signature = (operatorUser.GivenName + " " + operatorUser.Surname).Trim();
            }
            catch { /* The verified signed-in operator name remains a usable signature. */ }
            var timestamp = returned ? completedAt : new DateTimeOffset(DateTime.SpecifyKind(link.StartedAtUtc, DateTimeKind.Utc));
            var assigned = TimeZoneInfo.ConvertTime(timestamp, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
            var repair = _store.Items.FirstOrDefault(i => i.Id == link.OriginalId) is { } device ? DeviceRepairs.Current(device) : null;
            var job = new LoanerTicketEmail(link.SessionId + (returned ? ":return" : ""), link.Ticket, person, link.Username, original, loaner, link.Actor, signature, assigned,
                EventKind: returned ? "Returned" : "Assigned", LoanerModel: loanerModel, LoanerSerial: loanerSerial,
                RepairProblem: repair?.Problem ?? "", PlannedRepairs: repair?.PlannedRepairs ?? "");
            var queue = LoanerEmailQueue(); job = await Task.Run(() => queue.Add(job));
            Log($"Loaner {(returned ? "returned" : "assigned")}; looking for ticket {job.Ticket} in Outlook. Email update is queued; you can continue using Inventory Manager.");
            await ProcessLoanerTicketEmailAsync(job, false);
        }
        catch (Exception ex)
        {
            _audit.Record(SecurityEventType.LoanerTicketEmailFailed, SecuritySeverity.Warning, link.Actor, link.Ticket, $"Loaner {(returned ? "return" : "assignment")} is saved, but its email update could not be queued: " + ex.Message);
            Log($"Loaner {(returned ? "return" : "assignment")} is saved. Ticket email needs attention: {ex.Message}. Use File > Loaner ticket email updates.", AppLogLevel.Warning);
        }
    }

    private async Task ProcessLoanerTicketEmailAsync(LoanerTicketEmail job, bool review)
    {
        await _loanerEmailGate.WaitAsync();
        var queue = LoanerEmailQueue();
        try
        {
            var current = await Task.Run(() => queue.Load().Single(e => e.Id == job.Id)); job = current;
            if (job.State == "Submitted") { Log($"Ticket {job.Ticket}: loaner update was already submitted to Outlook."); return; }
            if (job.State is "Sending" or "Unknown") { Log($"Ticket {job.Ticket}: email submission is unconfirmed. Check Outlook Sent Items/Outbox; automatic resend is blocked.", AppLogLevel.Warning); return; }
            if (!job.Actor.Equals(_suUsername, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sign in as the operator who assigned this loaner to update their ticket email.");
            if(job.EventKind=="Assigned")
            {
                var primary=await Task.Run(()=>{var inventory=new InventoryManager.Core.Persistence.InventoryStore(_store.DataFilePath);inventory.Load();return inventory.Items.Select(LoanerAssignment.Get).FirstOrDefault(link=>link?.SessionId==job.Id);});
                if(primary is not null&&!LoanerTicketMessage.SameTicket(primary.Ticket,job.Ticket))
                {
                    await Task.Run(()=>queue.LinkActiveLoanerTicket(job.Id,primary.Ticket,()=>{}));
                    job=await Task.Run(()=>queue.Load().Single(e=>e.Id==job.Id));
                }
            }
            if(job.EventKind=="Returned")
            {
                var assignment=await Task.Run(()=>queue.Load().FirstOrDefault(e=>e.Id==job.Id.Replace(":return","",StringComparison.Ordinal)));
                if(assignment is not null&&!InventoryManager.Core.Tickets.TicketRequirement.IsCreate(assignment.Ticket)&&InventoryManager.Core.Tickets.TicketRequirement.IsCreate(job.Ticket))
                {
                    await Task.Run(()=>queue.LinkActiveLoanerTicket(assignment.Id,assignment.Ticket,()=>{}));
                    job=await Task.Run(()=>queue.Load().Single(e=>e.Id==job.Id));
                }
                if(InventoryManager.Core.Tickets.TicketRequirement.IsCreate(job.Ticket))
                    throw new InvalidOperationException("The original new-ticket request has not been linked to its HappyFox ticket number. Use Link original ticket below, then Review / retry. No second ticket was created.");
            }
            var folder = await Task.Run(() => LoadLoanerEmailFolder(job.Actor));
            var matches = InventoryManager.Core.Tickets.TicketRequirement.IsCreate(job.Ticket)?Array.Empty<TicketMail>():await OutlookLoanerTicketReply.FindAsync(job.Ticket, folder);
            if (matches.Count == 0)
            {
                await InventoryManager.Core.Tickets.OutlookTicketUpdate.SubmitMissingLoanerTicketAsync(job,folder,queue,_audit,_store.DataFilePath);
                Log($"Loaner ticket {job.Ticket} was not found. A new ticket request was submitted to Outlook for helpdesk@contoso.example. Helpdesk creation is not independently confirmed.");
                return;
            }
            var selected = LoanerTicketMessage.UniqueThread(matches);
            if (review) selected = ReviewLoanerTicketMail(job, matches);
            else if (selected is null) throw new InvalidOperationException("Several email conversations match this ticket. Open Loaner ticket email updates, select it and choose Review / retry to select the correct message.");
            if (selected is null) return;
            if (!job.Actor.Equals(_suUsername, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The operator changed. Reload the ticket update.");
            var close=await InventoryManager.Core.Tickets.OutlookTicketUpdate.ReplyClosureDecisionAsync(
                InventoryManager.Core.Tickets.HappyFoxTicketRouting.LoanerUpdate(job),selected,ConfirmTicketClosureAsync);
            await OutlookLoanerTicketReply.SendAsync(job, selected, queue, _audit, _store.DataFilePath,close);
            Log($"Loaner update for ticket {job.Ticket} submitted to Outlook as a reply to '{selected.Subject}'. HappyFox delivery is not independently confirmed.");
        }
        catch (Exception ex)
        {
            try
            {
                var state = await Task.Run(() => queue.Load().Single(e => e.Id == job.Id).State);
                if (state is "Pending" or "NeedsAttention") await Task.Run(() => queue.Attention(job.Id, ex.Message));
            }
            catch (Exception recordError) { Log("Could not record ticket email status: " + recordError.Message, AppLogLevel.Warning); }
            _audit.Record(SecurityEventType.LoanerTicketEmailFailed, SecuritySeverity.Warning, job.Actor, job.Ticket, ex.Message);
            Log($"Loaner {(job.EventKind == "Returned" ? "return" : "assignment")} is saved. Ticket {job.Ticket} email needs attention: {ex.Message}", AppLogLevel.Warning);
        }
        finally { _loanerEmailGate.Release(); }
    }

    private TicketMail? ReviewLoanerTicketMail(LoanerTicketEmail job, IReadOnlyList<TicketMail> matches)
    {
        using var dialog = new Form { Text = $"Reply to loaner ticket {job.Ticket}", ClientSize = new Size(850, 500), StartPosition = FormStartPosition.CenterParent, MinimizeBox = false };
        var list = new ListBox { Dock = DockStyle.Top, Height = 170, HorizontalScrollbar = true };
        var ordered = matches.OrderByDescending(m => m.Received).ToArray();
        foreach (var match in ordered) list.Items.Add($"{match.Received:g} | Reply to: {match.ReplyAddress} | {match.Subject}");
        var preview = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, Text = LoanerTicketMessage.Text(job), ScrollBars = ScrollBars.Vertical };
        var send = new Button { Text = "Reply to selected email", Dock = DockStyle.Bottom, Height = 38, DialogResult = DialogResult.OK, Enabled = false };
        list.SelectedIndexChanged += (_, _) => send.Enabled = list.SelectedIndex >= 0;
        dialog.Controls.Add(preview); dialog.Controls.Add(list); dialog.Controls.Add(send);
        return dialog.ShowDialog(this) == DialogResult.OK && list.SelectedIndex >= 0 ? ordered[list.SelectedIndex] : null;
    }

    private async void RetryPersonLoanerTicketEmail()
    {
        if(!OwnerToolsVisible)return;
        if (SelectedPeoplePerson() is not { } person) return;
        try
        {
            _store.Load(); var row = _store.Items.FirstOrDefault(i => i.Username.Equals(person.Username, StringComparison.OrdinalIgnoreCase) && LoanerAssignment.Get(i) is not null);
            var link = row is null ? null : LoanerAssignment.Get(row);
            if (link is null) { MessageBox.Show(this, "No active loaner is linked. Use File > Loaner ticket email updates for previous loans."); return; }
            var existing = await Task.Run(() => LoanerEmailQueue().Load().SingleOrDefault(e => e.Id == link.SessionId));
            if (existing is null)
                await QueueLoanerTicketEmailAsync(link, row!.FullName, _store.Items.Single(i => i.Id == link.OriginalId).DeviceName, _store.Items.Single(i => i.Id == link.LoanerId).DeviceName, _adService);
            else await ProcessLoanerTicketEmailAsync(existing, true);
        }
        catch (Exception ex) { Log("Ticket email retry failed: " + ex.Message, AppLogLevel.Warning); MessageBox.Show(this, ex.Message, "Loaner ticket email"); }
    }

    private async void ShowLoanerTicketEmailUpdates(bool fromAllTasks=false)
    {
        if (!OwnerToolsVisible&&!fromAllTasks) return;
        using var dialog = new Form { Text = OwnerToolsVisible?"Loaner ticket email updates — all operators":"Loaner ticket email updates", ClientSize = new Size(1000, 620), StartPosition = FormStartPosition.CenterParent };
        var grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AutoGenerateColumns = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false };
        foreach (var (key, label, width) in new[] { ("Actor", "Operator", 120), ("AssignedAt", "Date / time", 150), ("Ticket", "Ticket", 120), ("EventKind", "Update", 85), ("Person", "Person", 150), ("LoanerDevice", "Loaner", 100), ("State", "Email status", 110), ("Detail", "Result / next step", 460) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = key, HeaderText = label, Width = width });
        var retry = new Button { Text = "Review / retry selected", Dock = DockStyle.Bottom, Height = 35 };
        async Task Reload() { grid.DataSource = (await Task.Run(() => LoanerEmailQueue().Load())).Where(e => InventoryManager.Core.Security.InventoryActionPolicy.CanViewTicketEmailUpdate(_suUsername,e.Actor,_basicSuView)).OrderByDescending(e => e.AssignedAt).ToList(); }
        retry.Click += async (_, _) =>
        {
            if (grid.CurrentRow?.DataBoundItem is not LoanerTicketEmail selected) return;
            if(!selected.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase)){MessageBox.Show(dialog,"Entries from other operators are read-only.");return;}
            retry.Enabled = false;
            try { await ProcessLoanerTicketEmailAsync(selected, true); await Reload(); }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message); }
            finally { retry.Enabled = true; }
        };
        var linkTicket=new Button{Text="Link original ticket...",Dock=DockStyle.Bottom,Height=35};
        linkTicket.Click+=async(_,_)=>{
            if(grid.CurrentRow?.DataBoundItem is not LoanerTicketEmail selected)return;
            try{
                if(!selected.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Entries from other operators are read-only.");
                if(selected.EventKind!="Returned"||selected.State is not ("Pending" or "NeedsAttention"))throw new InvalidOperationException("Select an unsent loaner return. Submitted messages cannot be resent.");
                using var prompt=new InventoryManager.App.Dialogs.SimpleTextPromptDialog("Link original ticket","Enter the HappyFox ticket number created when this loaner was assigned:");
                if(prompt.ShowDialog(dialog)!=DialogResult.OK)return;
                var reference=LoanerTicketMessage.Ticket(prompt.Value);
                var sessionId=selected.Id.EndsWith(":return",StringComparison.Ordinal)?selected.Id[..^7]:selected.Id;
                await Task.Run(()=>LoanerEmailQueue().LinkActiveLoanerTicket(sessionId,reference,()=>{}));
                await Reload();
            }catch(Exception ex){MessageBox.Show(dialog,ex.Message,"Link original ticket");}
        };
        var preview=new TextBox{Dock=DockStyle.Bottom,Height=170,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
        grid.SelectionChanged+=(_,_)=>{
            if(grid.CurrentRow?.DataBoundItem is not LoanerTicketEmail selected){preview.Clear();return;}
            preview.Text=$"Operator: {selected.Actor}\r\nStatus: {selected.State}\r\nResult / error: {selected.Detail}\r\nReply subject: {selected.Subject}\r\n\r\n{LoanerTicketMessage.Text(selected)}";
            var own=selected.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase);
            retry.Enabled=own;linkTicket.Enabled=own&&selected.EventKind=="Returned"&&selected.State is "Pending" or "NeedsAttention";
        };
        dialog.Controls.Add(grid);dialog.Controls.Add(preview);dialog.Controls.Add(retry);dialog.Controls.Add(linkTicket);
        try { await Reload(); if (!IsDisposed) dialog.ShowDialog(this); }
        catch (Exception ex) { Log("Could not open loaner email queue: " + ex.Message, AppLogLevel.Warning); MessageBox.Show(this, ex.Message, "Loaner ticket email updates"); }
    }
}

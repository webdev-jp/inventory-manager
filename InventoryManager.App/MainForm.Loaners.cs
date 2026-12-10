using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Security;
using InventoryManager.Core.Transfer;
namespace InventoryManager.App;
public sealed partial class MainForm
{
    private bool _loanerChangeRunning;
    private void AssignLoanerForPerson()
    {
        if(SelectedPeoplePerson() is not { } person)return;
        try {var row=ResolvePeopleRecord(person);if(row is not null)AssignLoanerDevice(row);}
        catch(Exception ex){LoanerFailure("Assign loaner",ex);}
    }
    private void ReturnLoanerForPerson()
    {
        if(SelectedPeoplePerson() is not { } person)return;
        try {
            _store.Load();var row=_store.Items.FirstOrDefault(i=>i.Username.Equals(person.Username,StringComparison.OrdinalIgnoreCase)&&LoanerAssignment.Get(i) is not null);
            if(row is null)throw new InvalidOperationException("This person has no active loaner.");
            ReturnLoanerDevice(row);
        }catch(Exception ex){LoanerFailure("Return loaner",ex);}
    }
    private bool RefuseActiveLoaner(IEnumerable<InventoryItem> items)
    {
        var ids=items.Select(i=>i.Id).ToHashSet();
        var fresh=new InventoryManager.Core.Persistence.InventoryStore(_store.DataFilePath);fresh.Load();
        var active=fresh.Items.FirstOrDefault(i=>ids.Contains(i.Id)&&LoanerAssignment.Get(i) is not null);
        if(active is null)return false;
        MessageBox.Show(this,$"'{active.DeviceName}' is part of an active loaner assignment. Use Return Loaner / Restore Original first.","Active loaner",MessageBoxButtons.OK,MessageBoxIcon.Information);
        return true;
    }
    private async void AssignLoanerDevice(InventoryItem chosen)
    {
        if(_loanerChangeRunning)return;
        var id=chosen.Id;
        string? claim=null;
        try
        {
            _store.Load();var original=_store.Items.Single(i=>i.Id==id);
            if(RefuseActiveLoaner([original]))return;
            if(original.Status!="Current"||string.IsNullOrWhiteSpace(original.Username)||original.IsSharedGeneric)
                throw new InvalidOperationException("Select the person's currently assigned device in Device Inventory.");
            if (DeviceRepairs.Current(original) is { ClosedAt: null })
                throw new InvalidOperationException("This device already has an open repair order. Review it before assigning a loaner.");
            var candidates=_store.Items.Where(i=>LoanerAssignment.Available(i,true)).Where(i=>i.Id!=id&&string.IsNullOrEmpty(i.EditLockedBy)).OrderBy(i=>i.DeviceName).ToList();
            if(candidates.Count==0)throw new InvalidOperationException("No unassigned loaner devices are available. Clear the previous assignment first; active and disabled unassigned devices are supported.");
            using var dialog=new Form{Text=$"Assign Loaner — {original.FullName}",Size=new Size(740,690),MinimumSize=new Size(680,620),StartPosition=FormStartPosition.CenterParent,MinimizeBox=false};
            var heading=new Label{UseMnemonic=false,Dock=DockStyle.Top,Height=55,Padding=new Padding(10),Text=$"Original: {original.DeviceName}. It stays linked to {original.Username} in Loaners & Repairs. Choose the temporary loaner:"};
            var list=new ListBox{Dock=DockStyle.Fill,FormattingEnabled=true,HorizontalScrollbar=true};
            string Display(InventoryItem item)=>$"{item.DeviceName} — {(item.Status=="DisabledDevices"?"Disabled — will enable":"Active")} — {item["Model"]} — Serial: {item["SerialNumber"]}";
            list.Format+=(_,e)=>{if(e.ListItem is InventoryItem item)e.Value=Display(item);};
            var searchPanel=new Panel{Dock=DockStyle.Top,Height=36,Padding=new Padding(10,4,10,4)};
            var search=new TextBox{Dock=DockStyle.Fill,PlaceholderText="Device name, model, serial, active or disabled"};
            var searchLabel=new Label{Text="Search:",Dock=DockStyle.Left,Width=60,TextAlign=ContentAlignment.MiddleLeft};
            var count=new Label{Dock=DockStyle.Right,Width=95,TextAlign=ContentAlignment.MiddleRight};
            searchPanel.Controls.Add(search);searchPanel.Controls.Add(searchLabel);searchPanel.Controls.Add(count);
            void FilterLoaners()
            {
                var selected=list.SelectedItem as InventoryItem;
                var term=search.Text.Trim();
                list.BeginUpdate();
                try
                {
                    list.Items.Clear();
                    foreach(var item in candidates.Where(i=>Display(i).Contains(term,StringComparison.OrdinalIgnoreCase)))list.Items.Add(item);
                    if(selected is not null&&list.Items.Contains(selected))list.SelectedItem=selected;
                    count.Text=$"{list.Items.Count} of {candidates.Count}";
                }
                finally{list.EndUpdate();}
            }
            search.TextChanged+=(_,_)=>FilterLoaners();
            FilterLoaners();
            var ticketPanel=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=40,Padding=new Padding(6)};
            ticketPanel.Controls.Add(new Label{Text="Ticket / repair reference:",AutoSize=true});var ticket=new TextBox{Width=270};ticketPanel.Controls.Add(ticket);
            InventoryManager.App.Dialogs.RequiredTicketField.Attach(ticket); ticketPanel.Height=65;ticketPanel.SetFlowBreak(ticket,false);
            ticketPanel.Controls.Add(new Label{Text="After assignment, the matching Outlook ticket email receives a loaner update.",AutoSize=true});
            var repairPanel = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 190, ColumnCount = 1, RowCount = 4, Padding = new Padding(10, 0, 10, 8) };
            repairPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
            repairPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            repairPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
            repairPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            var problem = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
            var repairs = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
            repairPanel.Controls.Add(new Label { Text = "Reason for loaner", AutoSize = true }, 0, 0);
            repairPanel.Controls.Add(problem, 0, 1);
            repairPanel.Controls.Add(new Label { Text = "Additional details / next steps", AutoSize = true }, 0, 2);
            repairPanel.Controls.Add(repairs, 0, 3);
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=42,Padding=new Padding(6)};
            var assign=new Button{Text="Assign Loaner",AutoSize=true};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel};
            assign.Click+=(_,_)=>{
                if(list.SelectedIndex<0||!InventoryManager.App.Dialogs.RequiredTicketField.HasChoice(ticket)){
                    MessageBox.Show(dialog,"Choose a loaner and enter a ticket reference.");return;
                }
                try { if(string.IsNullOrWhiteSpace(problem.Text)||string.IsNullOrWhiteSpace(repairs.Text))throw new ArgumentException("Enter the loaner reason and additional details / next steps."); dialog.DialogResult=DialogResult.OK; dialog.Close(); }
                catch(ArgumentException ex){ MessageBox.Show(dialog,ex.Message,"Repair order"); }
            };
            buttons.Controls.AddRange([assign,cancel]);dialog.Controls.Add(list);dialog.Controls.Add(searchPanel);dialog.Controls.Add(heading);dialog.Controls.Add(repairPanel);dialog.Controls.Add(ticketPanel);dialog.Controls.Add(buttons);dialog.CancelButton=cancel;
            dialog.Shown+=(_,_)=>search.Focus();
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            var loaner=(InventoryItem)list.SelectedItem!;var detail=$"User {original.Username}; original {original.DeviceName}; loaner {loaner.DeviceName}; prior status {loaner.Status}; prior description {loaner.Description}; ticket {InventoryManager.App.Dialogs.RequiredTicketField.Read(ticket)}.";
            var actor=_suUsername;var ad=_adService;var reference=InventoryManager.App.Dialogs.RequiredTicketField.Read(ticket);
            using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(reference);
            _loanerChangeRunning=true;
            _audit.Record(SecurityEventType.LoanerAssignRequested,SecuritySeverity.Warning,actor,original.DeviceName,detail+" SU will enable/restore the loaner in AD before assignment.");
            claim=_store.ReserveLoaner(id,loaner.Id,original.Username,actor,reference);
            var reserved=_store.Items.Single(i=>i.Id==loaner.Id).Clone();
            Log($"Checking/enabling loaner {loaner.DeviceName} in AD as {actor}. Ticket {reference}.");
            var assignedAt=DateTimeOffset.UtcNow;
            var assignmentDescription=LoanerAssignment.AssignmentDescription(original.Username,assignedAt);
            await Task.Run(()=>LoanerActivation.EnableAndVerify(ad,reserved,DisabledComputersOuDn,LaptopOuDn,assignmentDescription));
            Log($"Loaner {loaner.DeviceName} active state verified. Saving assignment.");
            _store.CommitReservedLoaner(id,loaner.Id,original.Username,actor,reference,claim,problem.Text.Trim(),repairs.Text.Trim(),assignedAt);
            _audit.Record(SecurityEventType.LoanerAssigned,SecuritySeverity.Info,actor,original.DeviceName,detail+" AD active state verified.");
            LoanerRefresh();Log($"Loaner assigned: {loaner.DeviceName} to {original.Username}. {original.DeviceName} is in Loaners & Repairs. Ticket {reference}.");
            var completedLink=LoanerAssignment.Get(_store.Items.Single(i=>i.Id==id));
            if(completedLink is not null)_=QueueLoanerTicketEmailAsync(completedLink,original.FullName,original.DeviceName,loaner.DeviceName,ad);
            else Log("Loaner assignment is saved, but its email session could not be loaded. Use Retry loaner ticket email.",InventoryManager.Core.Logging.AppLogLevel.Warning);
        }catch(Exception ex){LoanerFailure("Assign loaner (AD updates may have applied before inventory confirmation)",ex);}
        finally {
            if(claim is not null)try{_store.ReleaseLoanerReservation(claim);}catch(Exception ex){Log("Loaner reservation release needs review: "+ex.Message,InventoryManager.Core.Logging.AppLogLevel.Warning);}
            _loanerChangeRunning=false;
        }
    }
    private async void ReturnLoanerDevice(InventoryItem selected)
    {
        if(_loanerChangeRunning)return;
        string? claim=null;
        try
        {
            _store.Load();var current=_store.Items.Single(i=>i.Id==selected.Id);
            var link=LoanerAssignment.Get(current)??throw new InvalidOperationException("No active loaner is linked to this device.");
            var original=_store.Items.Single(i=>i.Id==link.OriginalId);var loaner=_store.Items.Single(i=>i.Id==link.LoanerId);
            if(MessageBox.Show(this,$"Confirm {loaner.DeviceName} has been returned by {original.FullName}?\r\n\r\nThe loaner must be disabled in AD, then it will be moved to Disabled Devices and unassigned. Updating its AD description and moving it to the Disabled Computers OU are attempted; failures are logged without blocking the return. The original device stays assigned to the user.\r\nTicket: {Core.Tickets.TicketRequirement.Display(link.Ticket)}","Return Loaner / Restore Original",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            var reference = Dialogs.RequiredTicketField.ChooseLinkedAction(this, link.Ticket, "Loaner return ticket");
            if (reference is null) return;
            var skip = Core.Tickets.TicketRequirement.IsBypass(reference);
            using var requiredTicket = Core.Tickets.TicketRequirement.Begin(reference);
            var actor=_suUsername;var ad=_adService;var person=original.FullName;var originalName=original.DeviceName;var loanerName=loaner.DeviceName;
            var loanerModel=loaner["Model"];var loanerSerial=loaner["SerialNumber"];
            _loanerChangeRunning=true;
            var detail=$"Session {link.SessionId}; user {link.Username}; original {original.DeviceName}; loaner {loaner.DeviceName}; ticket {link.Ticket}.";
            _audit.Record(SecurityEventType.LoanerReturnRequested,SecuritySeverity.Warning,actor,loanerName,detail+" Will disable/verify only the temporary loaner.");
            claim=_store.ReserveLoanerReturn(current.Id,link.SessionId,actor);
            var reservedLoaner=_store.Items.Single(i=>i.Id==link.LoanerId).Clone();
            Log($"Disabling returned loaner '{loanerName}' in AD as {actor}. Original '{originalName}' stays assigned. Ticket {link.Ticket}.");
            var warnings=await Task.Run(()=>LoanerReturn.DisableAndVerify(ad,reservedLoaner,DisabledComputersOuDn,link.Ticket));
            foreach(var warning in warnings)
            {
                Log($"Loaner {loanerName}: {warning} Return can complete because AD disable was verified.",InventoryManager.Core.Logging.AppLogLevel.Warning);
                _audit.Record(SecurityEventType.LoanerReturnRequested,SecuritySeverity.Warning,actor,loanerName,detail+" "+warning+" AD disable verified; continuing return.");
            }
            _store.CommitReservedLoanerReturn(current.Id,link.SessionId,actor,claim);
            _audit.Record(SecurityEventType.LoanerReturned,SecuritySeverity.Info,actor,loanerName,detail+" Loaner disabled and verified in AD; moved to Disabled Devices; assignment cleared. Original restored.");
            LoanerRefresh();Log($"Loaner returned: {loanerName} disabled and unassigned in Disabled Devices; {originalName} restored to {link.Username}. Ticket {link.Ticket}.");
            if (!skip) _=QueueLoanerTicketEmailAsync(link with{Actor=actor},person,originalName,loanerName,ad,true,loanerModel,loanerSerial);
        }catch(Exception ex){LoanerFailure("Return loaner (AD updates may have applied before inventory confirmation)",ex);}
        finally{
            if(claim is not null)try{_store.ReleaseLoanerReservation(claim);}catch(Exception ex){Log("Loaner return reservation release needs review: "+ex.Message,InventoryManager.Core.Logging.AppLogLevel.Warning);}
            _loanerChangeRunning=false;
        }
    }
    private void LoanerRefresh(){if(IsDisposed)return;_lastKnownFileWriteTimeUtc=File.GetLastWriteTimeUtc(_store.DataFilePath);RefreshAllTabs();}
    private void LoanerFailure(string action,Exception ex)
    {
        _audit.Record(SecurityEventType.LoanerChangeFailed,SecuritySeverity.Warning,_suUsername,action,ex.Message);
        Log($"{action} failed: {ex.Message}",InventoryManager.Core.Logging.AppLogLevel.Error);
        try{_store.Load();LoanerRefresh();}catch(Exception reload){Log("Inventory refresh failed: "+reload.Message,InventoryManager.Core.Logging.AppLogLevel.Error);}
        if(!IsDisposed)MessageBox.Show(this,ex.Message,action,MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }
}

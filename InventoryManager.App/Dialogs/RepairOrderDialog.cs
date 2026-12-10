using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public sealed class RepairOrderDialog : Form
{
    private InventoryItem _item;
    private readonly TextBox _problem = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
    private readonly TextBox _repairs = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
    private readonly TextBox _history = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox _note = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, MaxLength = 12000 };
    private readonly TextBox _ticket = new() { Width = 340 };
    private readonly FlowLayoutPanel _ticketPanel = new() { Dock = DockStyle.Fill, WrapContents = false };
    private string _reference = "";
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoSize = true };
    private readonly Button _save = new() { Text = "Save and update ticket", AutoSize = true };
    private readonly Button _openTicket = new() { Text = "Open ticket", AutoSize = true };
    private bool _saving;
    private string _entryId = Guid.NewGuid().ToString("N");

    public RepairOrderDialog(InventoryItem item, Func<InventoryItem, string?, string, string, string, string, string, Task<InventoryItem>> save,
        Func<InventoryItem, Task<InventoryItem>> linkTicket, Func<IWin32Window, string, Task> openTicket, bool allowTicketLink = false)
    {
        _item = item.Clone();
        Text = "Repair order — " + item.DeviceName;
        ClientSize = new Size(680, 500);
        MinimumSize = new Size(600, 460);
        StartPosition = FormStartPosition.CenterParent;
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 10, Padding = new Padding(10) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
        foreach (var height in new[] { 34, 20, 28, 20, 62, 20 })
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        var loaner = LoanerAssignment.Get(item);
        body.Controls.Add(new Label { Dock = DockStyle.Fill, Text = item.DeviceName + " — " + item.FullName +
            (loaner is null ? "" : "\r\nTemporary loaner is linked to this repair.") }, 0, 0);
        body.Controls.Add(new Label { Text = "Linked ticket", AutoSize = true }, 0, 1);
        _ticketPanel.Controls.Add(_ticket);
        body.Controls.Add(_ticketPanel, 0, 2);
        body.Controls.Add(new Label { Text = "Reported problem", AutoSize = true }, 0, 3);
        body.Controls.Add(_problem, 0, 4);
        body.Controls.Add(new Label { Text = "Repairs planned or in progress", AutoSize = true }, 1, 3);
        body.Controls.Add(_repairs, 1, 4);
        body.Controls.Add(new Label { Text = "Repair history — technician and date/time", AutoSize = true }, 0, 5);
        body.Controls.Add(_history, 0, 6);
        body.Controls.Add(new Label { Text = "Add a repair note", AutoSize = true }, 0, 7);
        body.Controls.Add(_note, 0, 8);
        body.Controls.Add(_status, 0, 9);
        foreach(Control control in body.Controls)
            if(body.GetRow(control) is not (3 or 4))body.SetColumnSpan(control,2);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 45, Padding = new Padding(10, 3, 0, 0) };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var link = new Button { Text = "Link to ticket...", AutoSize = true, Visible = allowTicketLink };
        bar.Controls.AddRange([_save, link, _openTicket, close]);
        _openTicket.Click += async (_, _) =>
        {
            if (_saving) return;
            _openTicket.Enabled = false;
            try { await openTicket(this, _reference); }
            catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Open repair ticket"); }
            finally { if (!IsDisposed) UpdateOpenTicket(); }
        };
        link.Click += async (_, _) => {
            if (_saving || !allowTicketLink) return;
            try {
                _saving = true;
                UpdateOpenTicket();
                _save.Enabled = link.Enabled = close.Enabled = false;
                _item = await linkTicket(_item);
                LoadTicket();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Repair ticket"); }
            finally { _saving = false; _save.Enabled = DeviceRepairs.Current(_item)?.ClosedAt is null; link.Enabled = close.Enabled = true; UpdateOpenTicket(); }
        };
        Controls.Add(body);
        Controls.Add(bar);
        CancelButton = close;
        LoadOrder();
        _save.Click += async (_, _) => {
            if (_saving) return;
            try
            {
                DeviceRepairs.Validate(_problem.Text, _repairs.Text);
                var current = DeviceRepairs.Current(_item);
                if (current is not null && current.Problem == _problem.Text.Trim() &&
                    current.PlannedRepairs == _repairs.Text.Trim() && string.IsNullOrWhiteSpace(_note.Text))
                {
                    _status.Text = "Add a note or update the repair details before saving.";
                    return;
                }
                var reference = _reference.Length > 0
                    ? RequiredTicketField.ChooseLinkedAction(this, _reference, "Save repair notes")
                    : RequiredTicketField.Read(_ticket);
                if (reference is null) return;
                if (InventoryManager.Core.Tickets.TicketRequirement.IsCreate(reference))
                    throw new InvalidOperationException("Use Link to ticket to enter the new ticket number before posting repair notes.");
                _saving = true;
                UpdateOpenTicket();
                _save.Enabled = link.Enabled = close.Enabled = _problem.Enabled = _repairs.Enabled = _note.Enabled = _ticket.Enabled = false;
                _status.Text = "Saving repair notes and queuing the ticket update...";
                _item = await save(_item, DeviceRepairs.Current(_item)?.Id, reference, _problem.Text.Trim(),
                    _repairs.Text.Trim(), _note.Text.Trim(), _entryId);
                _entryId = Guid.NewGuid().ToString("N");
                _note.Clear();
                LoadOrder();
                _status.Text = InventoryManager.Core.Tickets.TicketRequirement.IsBypass(reference)
                    ? "Saved without sending a ticket update."
                    : "Saved. The repair update is queued for HappyFox.";
            }
            catch (Exception ex) { _status.Text = ex.Message; MessageBox.Show(this, ex.Message, "Repair order"); }
            finally
            {
                _saving = false;
                _save.Enabled = DeviceRepairs.Current(_item)?.ClosedAt is null;
                link.Enabled = close.Enabled = _problem.Enabled = _repairs.Enabled = _note.Enabled = _ticket.Enabled = true;
                UpdateOpenTicket();
            }
        };
        FormClosing += (_, e) => { if (_saving) e.Cancel = true; };
    }

    private void LoadOrder()
    {
        var order = DeviceRepairs.Current(_item);
        _save.Enabled=order?.ClosedAt is null;
        _problem.ReadOnly=_repairs.ReadOnly=_note.ReadOnly=order?.ClosedAt is not null;
        _problem.Text = order?.Problem ?? "";
        _repairs.Text = order?.PlannedRepairs ?? "";
        LoadTicket();
        _history.Text = string.Join("\r\n\r\n", DeviceRepairs.History(_item).Select(o =>
            "Repair opened " + o.OpenedAt.ToLocalTime().ToString("g") +
            (o.ClosedAt is {} closed ? " — Closed " + closed.ToLocalTime().ToString("g") : " — In progress") +
            "\r\n\r\n" + string.Join("\r\n\r\n", o.Entries.Select(e =>
                e.At.ToLocalTime().ToString("g") + " — " + e.Actor + "\r\n" + e.Text))));
        _history.SelectionStart = _history.TextLength;
        _history.ScrollToCaret();
    }

    private void UpdateOpenTicket() => _openTicket.Enabled = !_saving && AssetTicketEditsStore.StaffTicketUrl(_reference) is not null;

    private void LoadTicket()
    {
        var ticket = DeviceRepairs.Current(_item)?.Standalone==true?DeviceRepairs.Current(_item)!.Ticket:LoanerAssignment.Get(_item)?.Ticket ??
            InventoryTicketLinks.Get(_item).OrderByDescending(t => t.LinkedAtUtc).FirstOrDefault()?.Ticket ??
            DeviceRepairs.Current(_item)?.Ticket ?? "";
        _reference = ticket;
        UpdateOpenTicket();
        _ticket.Text = InventoryManager.Core.Tickets.TicketRequirement.Display(ticket);
        _ticket.ReadOnly = ticket.Length > 0;
        if (ticket.Length == 0) RequiredTicketField.Attach(_ticket);
        else foreach (Control control in _ticketPanel.Controls)
            if (control is CheckBox) control.Visible = false;
    }
}

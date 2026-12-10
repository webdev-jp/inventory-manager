using System.Diagnostics;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class HappyFoxHrTicketPicker : Form
{
    public HappyFoxHrTicket? SelectedTicket { get; private set; }

    public HappyFoxHrTicketPicker(HappyFoxHrTicketStore store, bool termination, string initialSearch = "")
    {
        Text = termination ? "Choose a HappyFox TERM ticket" : "Choose a HappyFox PAF";
        Icon = AppIcon.Shared;
        ClientSize = new Size(790, 440);
        MinimumSize = new Size(640, 340);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 41));
        var search = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "Search name, title, or ticket number", Text = initialSearch };
        var list = new ListBox { Dock = DockStyle.Fill, DisplayMember = nameof(Row.Label), HorizontalScrollbar = true };
        var status = new Label { Dock = DockStyle.Fill, Text = "Loading shared HappyFox tickets…" };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var manual = new Button { Text = "Enter manually", AutoSize = true, DialogResult = DialogResult.Ignore };
        var choose = new Button { Text = "Use ticket", AutoSize = true, Enabled = false };
        var open = new Button { Text = "Open in HappyFox", AutoSize = true, Enabled = false };
        var refresh = new Button { Text = "Refresh list", AutoSize = true };
        buttons.Controls.AddRange([cancel, manual, choose, open, refresh]);
        layout.Controls.Add(search, 0, 0);
        layout.Controls.Add(list, 0, 1);
        layout.Controls.Add(status, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);
        CancelButton = cancel;

        HappyFoxHrIndex? index = null;
        Row? Selection() => list.SelectedItem as Row;
        void Filter()
        {
            if (index is null) return;
            var terms = search.Text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var number = TicketReference.Normalize(search.Text);
            var selected = Selection()?.Ticket.Number;
            var rows = index.Tickets.Where(ticket => ticket.IsTermination == termination)
                .Where(ticket => ticket.Number.Equals(number, StringComparison.OrdinalIgnoreCase)
                    || terms.All(term => $"{ticket.Number} {ticket.Subject} {ticket.Form?.EmployeeName}".Contains(term, StringComparison.OrdinalIgnoreCase)))
                .Select(ticket => new Row(ticket)).ToArray();
            list.DataSource = rows;
            list.SelectedIndex = selected is null ? -1 : Array.FindIndex(rows, row => row.Ticket.Number == selected);
            status.Text = $"{rows.Length} matching ticket(s) • HappyFox checked {index.CheckedAt.ToLocalTime():g}";
            if (DateTimeOffset.UtcNow - index.CheckedAt > TimeSpan.FromMinutes(15))
                status.Text += " • Shared list may be out of date";
        }
        async Task LoadAsync()
        {
            refresh.Enabled = false;
            try
            {
                var snapshot = await Task.Run(store.Load);
                if (IsDisposed) return;
                index = snapshot;
                if (snapshot is null) status.Text = "The shared HappyFox lookup has not finished its first sync.";
                else Filter();
            }
            catch (Exception ex)
            {
                if (!IsDisposed) status.Text = "Could not read the shared HappyFox list: " + ex.Message;
            }
            finally { if (!IsDisposed) refresh.Enabled = true; }
        }
        void UseSelection()
        {
            if (Selection() is not { } selected) return;
            SelectedTicket = selected.Ticket;
            DialogResult = DialogResult.OK;
        }
        search.TextChanged += (_, _) => Filter();
        list.SelectedIndexChanged += (_, _) => choose.Enabled = open.Enabled = Selection() is not null;
        list.DoubleClick += (_, _) => UseSelection();
        choose.Click += (_, _) => UseSelection();
        open.Click += (_, _) =>
        {
            if (Selection() is not { } selected || AssetTicketEditsStore.StaffTicketUrl(selected.Ticket.Number) is not { } url) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        refresh.Click += async (_, _) => await LoadAsync();
        Shown += async (_, _) => await LoadAsync();
    }

    private sealed record Row(HappyFoxHrTicket Ticket)
    {
        public string Label => $"{Ticket.Number}   •   {Ticket.Created.ToLocalTime():M/d/yyyy}   •   {Ticket.Status}   •   " +
            (Ticket.Form is { } form ? $"{form.EmployeeName} — " : "") + Ticket.Subject;
    }
}

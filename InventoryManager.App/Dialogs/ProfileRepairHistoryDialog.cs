using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class ProfileRepairHistoryDialog : Form
{
    private sealed record Row(string Folder, SuccessfulProfileRepair Run, string TicketStatus, bool CanCreate);
    private readonly string _actor, _root;
    private readonly string? _username;
    private readonly TicketUpdateStore _queue;
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly TextBox _preview = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly Label _status = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Button _create = new() { Text = "Create helpdesk ticket", AutoSize = true, Enabled = false };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private bool _busy;
    private Row? Selected => _grid.CurrentRow?.Tag as Row;

    public ProfileRepairHistoryDialog(string dataPath, string actor, string? username)
    {
        ProfileRepairPolicy.CheckOwner(actor);
        _actor = actor;
        _username = username;
        var data = Path.GetDirectoryName(dataPath)!;
        _root = Path.Combine(data, "Logs", "ProfileRepairs");
        _queue = new(Path.Combine(data, "ticket-updates.json"));
        Text = "Successful profile repairs" + (username is null ? "" : " — " + username);
        Icon = AppIcon.Shared;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(820, 500);
        MinimumSize = new(620, 430);
        _grid.Columns.Add("when", "Completed (local time)");
        _grid.Columns.Add("person", "Account");
        _grid.Columns.Add("ticket", "Ticket");
        foreach (DataGridViewColumn column in _grid.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new(8) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Percent, 45));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 55));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([_create, _refresh, close]);
        layout.Controls.Add(_grid, 0, 0);
        layout.Controls.Add(new Label { Text = "Ticket preview", AutoSize = true }, 0, 1);
        layout.Controls.Add(_preview, 0, 2);
        layout.Controls.Add(_status, 0, 3);
        layout.Controls.Add(buttons, 0, 4);
        Controls.Add(layout);
        CancelButton = close;
        _grid.SelectionChanged += (_, _) => UpdateSelection();
        _refresh.Click += async (_, _) => await ReloadAsync();
        Shown += async (_, _) => await ReloadAsync();
        _create.Click += async (_, _) => await QueueSelectedAsync();
    }

    private void UpdateSelection()
    {
        _preview.Text = Selected is {} row ? TicketUpdateEvidence.Body(new TicketUpdate(row.Run.TicketUpdateId,
            row.Run.Plan.Actor, row.Run.Plan.Username, "Microsoft 365 profile repair completed", row.Run.Summary,
            row.Run.SkippedTicket || TicketRequirement.IsCreate(row.Run.Plan.Ticket) ? "" : row.Run.Plan.Ticket,
            row.Run.CompletedAt)) : "";
        _create.Enabled = !_busy && Selected?.CanCreate == true;
    }

    private (List<Row> Rows, int Unreadable) LoadRows()
    {
        var updates = _queue.Load().ToDictionary(update => update.Id);
        var rows = new List<Row>();
        int unreadable = 0;
        if (!Directory.Exists(_root)) return (rows, unreadable);
        foreach (var person in Directory.EnumerateDirectories(_root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(person), "N", out _)) continue;
            foreach (var folder in Directory.EnumerateDirectories(person))
            {
                try
                {
                    var run = ProfileRepairHistory.ReadRun(folder, _actor);
                    if (run is null || (_username is not null && !_username.Equals(run.Plan.Username, StringComparison.OrdinalIgnoreCase))) continue;
                    updates.TryGetValue(run.TicketUpdateId, out var update);
                    var status = update?.State switch
                    {
                        "Submitted" => "Sent via Outlook",
                        "Pending" => "Queued",
                        "Sending" or "Unknown" or "NeedsAttention" => "See Ticket email updates",
                        "Cancelled" => "Email cancelled",
                        _ => run.SkippedTicket ? "No ticket requested" : TicketRequirement.Display(run.Plan.Ticket)
                    };
                    rows.Add(new(folder, run, status, run.SkippedTicket && update is null));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                    or KeyNotFoundException or InvalidDataException or ArgumentOutOfRangeException) { unreadable++; }
            }
        }
        return (rows.OrderByDescending(row => row.Run.CompletedAt).ToList(), unreadable);
    }

    private async Task ReloadAsync()
    {
        if (_busy) return;
        var selectedId = Selected?.Run.TicketUpdateId;
        _busy = true;
        _create.Enabled = _refresh.Enabled = false;
        _status.Text = "Reading repair history…";
        try
        {
            var (rows, unreadable) = await Task.Run(LoadRows);
            if (IsDisposed) return;
            _grid.Rows.Clear();
            foreach (var row in rows)
            {
                int index = _grid.Rows.Add(row.Run.CompletedAt.ToLocalTime().ToString("g"), row.Run.Plan.UserPrincipalName, row.TicketStatus);
                _grid.Rows[index].Tag = row;
                if (row.Run.TicketUpdateId == selectedId) _grid.CurrentCell = _grid.Rows[index].Cells[0];
            }
            _status.Text = rows.Count == 0 ? "No successful repairs found." : "";
            if (unreadable > 0) _status.Text += $" {unreadable} repair log(s) could not be read.";
        }
        catch (Exception ex) { if (!IsDisposed) { _grid.Rows.Clear(); _status.Text = ex.Message; } }
        finally { if (!IsDisposed) { _busy = false; _refresh.Enabled = true; UpdateSelection(); } }
    }

    private async Task QueueSelectedAsync()
    {
        if (_busy || Selected is not { CanCreate: true } row) return;
        _busy = true;
        _create.Enabled = _refresh.Enabled = false;
        try
        {
            await Task.Run(() =>
            {
                var current = ProfileRepairHistory.ReadRun(row.Folder, _actor);
                if (current != row.Run) throw new InvalidOperationException("The repair log changed. Refresh and review it again.");
                _queue.Add(current.CreateTicket(_actor, Environment.MachineName));
            });
        }
        catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Repair ticket"); }
        finally { _busy = false; if (!IsDisposed) await ReloadAsync(); }
    }
}

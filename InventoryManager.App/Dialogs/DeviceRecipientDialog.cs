using InventoryManager.Core.Ad;

namespace InventoryManager.App.Dialogs;

/// <summary>Search and explicitly choose the new owner before any transfer writes.</summary>
public sealed class DeviceRecipientDialog : Form
{
    private readonly TextBox _search = new() { Dock = DockStyle.Fill };
    private readonly Button _find = new() { Text = "Search AD", AutoSize = true };
    private readonly Button _select = new() { Text = "Select recipient", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 28, Text = "Search by first name, last name or username." };
    private readonly DataGridView _grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private IReadOnlyList<AdUserSummary> _people = [];
    public AdUserSummary? Result { get; private set; }
    private readonly TextBox _ticket = new(){Width=240};
    public string Ticket => RequiredTicketField.Read(_ticket);

    public DeviceRecipientDialog(string device, Func<string, IReadOnlyList<AdUserSummary>> search)
    {
        Text = $"Transfer {device} — choose recipient";
        Icon = AppIcon.Shared;
        ClientSize = new Size(680, 390);
        MinimumSize = new Size(560, 320);
        StartPosition = FormStartPosition.CenterParent;
        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8), ColumnCount = 2 };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(_search, 0, 0); top.Controls.Add(_find, 1, 0);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        bottom.Controls.Add(cancel); bottom.Controls.Add(_select);
        var ticketRow=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=38,Padding=new Padding(6)};
        ticketRow.Controls.Add(new Label{Text="Existing ticket (optional)",AutoSize=true});ticketRow.Controls.Add(_ticket);RequiredTicketField.Attach(_ticket);
        Controls.Add(_grid); Controls.Add(_status); Controls.Add(ticketRow); Controls.Add(bottom); Controls.Add(top);
        CancelButton = cancel;
        AcceptButton = _find;
        _grid.SelectionChanged += (_, _) => _select.Enabled = _grid.SelectedRows.Count == 1;
        _select.Click += (_, _) => Choose();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Choose(); };
        _find.Click += async (_, _) =>
        {
            var term = _search.Text.Trim();
            if (term.Length < 2) { _status.Text = "Enter at least two characters to search."; return; }
            _find.Enabled = _search.Enabled = _select.Enabled = false;
            _grid.DataSource = null; _people = [];
            _status.Text = "Searching Active Directory…";
            try
            {
                var found = await Task.Run(() => search(term));
                if (IsDisposed) return;
                _people = found.OrderBy(p => p.Surname).ThenBy(p => p.GivenName).ToArray();
                _grid.DataSource = _people.Select(p => new { Name = $"{p.Surname}, {p.GivenName}", Username = p.SamAccountName }).ToList();
                _grid.ClearSelection();
                _status.Text = _people.Count == 0 ? "No users found. Try a different name or username." : $"{_people.Count} user(s) found. Select the recipient and click Select recipient.";
            }
            catch (Exception ex) { if (!IsDisposed) _status.Text = "Search failed: " + ex.Message; }
            finally { if (!IsDisposed) { _find.Enabled = _search.Enabled = true; _select.Enabled = _grid.SelectedRows.Count == 1; } }
        };
        Shown += (_, _) => _search.Focus();
    }

    private void Choose()
    {
        if (_grid.SelectedRows.Count != 1) return;
        var username = _grid.SelectedRows[0].Cells["Username"].Value as string;
        Result = _people.SingleOrDefault(p => p.SamAccountName.Equals(username, StringComparison.OrdinalIgnoreCase));
        if (Result is null) return;
        DialogResult = DialogResult.OK;
        Close();
    }
}


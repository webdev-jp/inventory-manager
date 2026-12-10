using InventoryManager.Core.Ad;

namespace InventoryManager.App.Onboarding;

/// <summary>Shared AD person picker for onboarding and permission-copy selections.</summary>
public sealed class ManagerPickerDialog : Form
{
    private readonly IAdService _adService;
    private readonly TextBox _txtSearch = new() { Dock = DockStyle.Fill };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, MultiSelect = false, RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };
    private readonly Label _lblCount = new()
    {
        Text = "Type a name to search. Double-click a person to select.",
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
    };
    private readonly Button _select = new() { Text = "Select", AutoSize = true, Enabled = false };
    private readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 300 };
    private int _searchVersion;
    private bool _searchRunning, _searchPending;

    public AdUserSummary? Selected { get; private set; }

    public ManagerPickerDialog(IAdService adService, string title = "Select Manager")
    {
        _adService = adService;
        Icon = AppIcon.Shared;
        Text = title;
        Size = new Size(650, 400);
        MinimumSize = new Size(540, 320);
        StartPosition = FormStartPosition.CenterParent;
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 43, Padding = new Padding(10, 7, 10, 3), ColumnCount = 3,
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
        var search = new Button { Text = "Search", Dock = DockStyle.Fill };
        top.Controls.Add(new Label { Text = "Name contains", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        top.Controls.Add(_txtSearch, 1, 0);
        top.Controls.Add(search, 2, 0);
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(10, 0, 10, 0) };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = 175, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Padding = new Padding(0, 8, 0, 0),
        };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([cancel, _select]);
        bottom.Controls.Add(_lblCount);
        bottom.Controls.Add(buttons);
        Controls.Add(_grid);
        Controls.Add(bottom);
        Controls.Add(top);
        AcceptButton = _select;
        CancelButton = cancel;

        _txtSearch.TextChanged += (_, _) =>
        {
            _searchVersion++;
            _searchDelay.Stop();
            _grid.DataSource = null;
            _select.Enabled = false;
            _lblCount.Text = string.IsNullOrWhiteSpace(_txtSearch.Text)
                ? "Type a name to search." : "Searching Active Directory...";
            if (!string.IsNullOrWhiteSpace(_txtSearch.Text)) _searchDelay.Start();
        };
        _searchDelay.Tick += async (_, _) => await DoSearchAsync();
        search.Click += async (_, _) => await DoSearchAsync();
        _txtSearch.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await DoSearchAsync();
        };
        _grid.SelectionChanged += (_, _) => _select.Enabled = _grid.SelectedRows.Count == 1;
        _select.Click += (_, _) => OnSelect();
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            _grid.ClearSelection();
            _grid.Rows[e.RowIndex].Selected = true;
            OnSelect();
        };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            OnSelect();
        };
        Shown += (_, _) => _txtSearch.Focus();
        FormClosed += (_, _) => { _searchVersion++; _searchDelay.Dispose(); };
    }

    private async Task DoSearchAsync()
    {
        _searchDelay.Stop();
        if (_searchRunning) { _searchPending = true; return; }
        var term = _txtSearch.Text.Trim();
        if (term.Length == 0) return;
        var version = _searchVersion;
        _searchRunning = true;
        _lblCount.Text = "Searching Active Directory...";
        try
        {
            var results = await Task.Run(() => _adService.SearchUsersByName(term)
                .OrderBy(u => u.Surname).ThenBy(u => u.GivenName).ToList());
            if (IsDisposed || Disposing || version != _searchVersion) return;
            _grid.DataSource = results;
            if (_grid.Columns["DistinguishedName"] is {} dn) dn.Visible = false;
            if (_grid.Columns["GivenName"] is {} first) first.HeaderText = "First name";
            if (_grid.Columns["Surname"] is {} last) last.HeaderText = "Last name";
            if (_grid.Columns["SamAccountName"] is {} account) account.HeaderText = "Username";
            if (_grid.Columns["Title"] is {} job) job.HeaderText = "Job title";
            _lblCount.Text = $"{results.Count} match(es). Double-click a person to select.";
            _select.Enabled = _grid.SelectedRows.Count == 1;
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && version == _searchVersion)
                _lblCount.Text = "Search failed: " + ex.Message;
        }
        finally
        {
            _searchRunning = false;
            if (_searchPending && !IsDisposed && !Disposing)
            {
                _searchPending = false;
                if (!string.IsNullOrWhiteSpace(_txtSearch.Text)) _searchDelay.Start();
            }
        }
    }

    private void OnSelect()
    {
        if (_grid.SelectedRows.Count != 1 || _grid.SelectedRows[0].DataBoundItem is not AdUserSummary user) return;
        Selected = user;
        DialogResult = DialogResult.OK;
        Close();
    }
}

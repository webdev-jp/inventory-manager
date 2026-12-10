using InventoryManager.App.Grid;
using InventoryManager.Core.Ad;

namespace InventoryManager.App.Dialogs;

public sealed class AdAttributesPanel : UserControl
{
    private readonly Func<IReadOnlyList<AdAttributeInfo>> _load;
    private readonly TextBox _search = new() { Width = 210 };
    private readonly CheckBox _empty = new() { Text = "Include empty / unreadable", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(6) };
    private readonly DoubleBufferedDataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
    };
    private readonly TextBox _value = new() { Dock = DockStyle.Bottom, Height = 110, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private IReadOnlyList<AdAttributeInfo> _attributes = [];
    private bool _busy;
    private bool _loaded;
    private string _loadedAt = "";

    public AdAttributesPanel(Func<IReadOnlyList<AdAttributeInfo>> load)
    {
        _load = load; Dock = DockStyle.Fill;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, WrapContents = false, Padding = new Padding(6) };
        var copy = new Button { Text = "Copy attribute", AutoSize = true };
        toolbar.Controls.AddRange([new Label { Text = "Find:", AutoSize = true, Margin = new Padding(0, 6, 4, 0) }, _search, _empty, _refresh, copy]);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Attribute", HeaderText = "AD attribute", Width = 240, SortMode = DataGridViewColumnSortMode.Automatic });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = "Value(s)", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, SortMode = DataGridViewColumnSortMode.Automatic });
        _search.TextChanged += (_, _) => Filter(); _empty.CheckedChanged += (_, _) => Filter();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _grid.SelectionChanged += (_, _) =>
        {
            _value.Text = _grid.SelectedRows.Count == 1 && _grid.SelectedRows[0].Tag is AdAttributeInfo a
                ? a.Name + Environment.NewLine + a.DisplayValue : "";
        };
        copy.Click += (_, _) => { if (_value.Text.Length > 0) { try { Clipboard.SetText(_value.Text); } catch { _status.Text = "Clipboard is busy; select and copy from the value box."; } } };
        Controls.Add(_grid); Controls.Add(_value); Controls.Add(_status); Controls.Add(toolbar);
        _status.Text = "Select AD Attributes to load this person's attributes. Values are read-only.";
    }

    public async Task EnsureLoadedAsync() { if (!_loaded && !_busy) await RefreshAsync(); }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true; _refresh.Enabled = false;
        _status.Text = "Reading AD attributes using the signed-in SU account...";
        try
        {
            var result = await Task.Run(_load);
            if (IsDisposed) return;
            _attributes = result; _loaded = true; _loadedAt = DateTime.Now.ToString("HH:mm:ss"); Filter();
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _status.Text = "Could not read AD attributes: " + ex.Message + (_loaded ? " Previous values are still shown." : "");
        }
        finally { _busy = false; if (!IsDisposed) _refresh.Enabled = true; }
    }

    private void Filter()
    {
        var term = _search.Text.Trim();
        var rows = new List<DataGridViewRow>();
        foreach (var attribute in _attributes)
        {
            if (!_empty.Checked && !attribute.IsSet) continue;
            if (term.Length > 0 && !attribute.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !attribute.Values.Any(v => v.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            var row = new DataGridViewRow(); row.CreateCells(_grid, attribute.Name, attribute.DisplayValue.Replace(Environment.NewLine, "; "));
            row.Tag = attribute; rows.Add(row);
        }
        _grid.SuspendLayout();
        try { _grid.Rows.Clear(); if (rows.Count > 0) _grid.Rows.AddRange(rows.ToArray()); }
        finally { _grid.ResumeLayout(); }
        _value.Clear();
        if (_grid.Rows.Count > 0) { _grid.Rows[0].Selected = true; _value.Text = ((AdAttributeInfo)_grid.Rows[0].Tag!).Name + Environment.NewLine + ((AdAttributeInfo)_grid.Rows[0].Tag!).DisplayValue; }
        if (_loaded) _status.Text = $"{rows.Count} of {_attributes.Count} attributes shown · read {_loadedAt}. Empty values may be unset or unreadable. Timestamps show UTC.";
    }
}

using InventoryManager.Core.Accessories;
using InventoryManager.Core.Ad;
using InventoryManager.App.Onboarding;
using System.Text;
namespace InventoryManager.App;

public sealed class AccessoriesTab : UserControl
{
    private readonly AccessoryStore _store;
    private readonly Func<IAdService> _ad;
    private readonly string _actor;
    private readonly Action<string,string>? _changed;
    private readonly ComboBox _category = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly ComboBox _status = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly TextBox _search = new() { Width = 190, PlaceholderText = "Search tag, person, serial..." };
    private readonly Label _count = new() { Dock = DockStyle.Bottom, Height = 30, Padding = new Padding(8) };
    private readonly DataGridView _grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private AccessoryData _data = new();
    private List<AccessoryItem> _shown = [];
    private bool _loading;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 15000 };
    public AccessoriesTab(AccessoryStore store, Func<IAdService> ad, string actor,Action<string,string>? changed=null)
    {
        _store = store; _ad = ad; _actor = actor; Dock = DockStyle.Fill;
        _changed=changed;
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6), WrapContents = true };
        top.Controls.AddRange([new Label { Text = "Category:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) }, _category, _status, _search]);
        void Button(string label, Action action) { var b = new Button { Text = label, AutoSize = true }; b.Click += (_, _) => Guard(action); top.Controls.Add(b); }
        Button("Add item", () => Edit(null)); Button("Edit / Assign", () => { if (Selected is { } item) Edit(item); });
        Button("Delete item", DeleteSelected);
        Button("Add category", AddCategory); Button("History", ShowHistory); Button("Export view", Export); Button("Refresh", Reload);
        foreach (var name in new[] { "Category", "Asset Tag", "Model", "Serial Number", "Status", "Assigned To", "Username", "Location", "Notes" }) _grid.Columns.Add(name, name);
        _category.Items.Add("All categories"); _category.SelectedIndex = 0;
        _status.Items.AddRange(["All statuses", "Available", "Assigned", "Retired"]); _status.SelectedIndex = 0;
        _category.SelectedIndexChanged += (_, _) => { if (!_loading) Render(); };
        _status.SelectedIndexChanged += (_, _) => Render(); _search.TextChanged += (_, _) => Render();
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && Selected is { } item) Guard(() => Edit(item)); };
        Controls.Add(_grid); Controls.Add(top); Controls.Add(_count);
        _refresh.Tick += (_, _) => { if (Visible) { try { Reload(); } catch (Exception ex) { _count.Text = "Could not refresh accessories: " + ex.Message; } } };
        _refresh.Start(); Disposed += (_, _) => _refresh.Dispose();
        VisibleChanged += (_, _) => { if (Visible) Guard(Reload); };
        Guard(Reload);
    }
    private AccessoryItem? Selected => _grid.SelectedRows.Count == 1 ? _grid.SelectedRows[0].Tag as AccessoryItem : null;
    private void Guard(Action action) { try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Accessories", MessageBoxButtons.OK, MessageBoxIcon.Warning); } }
    private void Reload()
    {
        _data = _store.Load(); var selected = _category.SelectedItem?.ToString(); _loading = true;
        try
        {
            _category.Items.Clear(); _category.Items.Add("All categories");
            _category.Items.AddRange(_data.Categories.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).Cast<object>().ToArray());
            _category.SelectedItem = selected; if (_category.SelectedIndex < 0) _category.SelectedIndex = 0;
        }
        finally { _loading = false; }
        Render();
    }
    private static string Status(AccessoryItem i) => i.Retired ? "Retired" : i.Username.Length > 0 ? "Assigned" : "Available";
    private void Render()
    {
        var selected = Selected?.Id;
        var sortedColumn = _grid.SortedColumn; var order = _grid.SortOrder;
        var categoryItems = _data.Items.Where(i => _category.SelectedIndex <= 0 || string.Equals(i.Category, _category.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        var term = _search.Text.Trim();
        _shown = categoryItems.Where(i => (_status.SelectedIndex <= 0 || Status(i) == _status.Text)
            && (term.Length == 0 || new[] { i.AssetTag, i.Model, i.SerialNumber, i.AssignedName, i.Username, i.Location, i.Notes }.Any(s => s.Contains(term, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(i => i.Category).ThenBy(i => i.AssetTag).ToList();
        _grid.Rows.Clear();
        foreach (var i in _shown) { var n = _grid.Rows.Add(i.Category, i.AssetTag, i.Model, i.SerialNumber, Status(i), i.AssignedName, i.Username, i.Location, i.Notes); _grid.Rows[n].Tag = i; }
        if (sortedColumn is not null) _grid.Sort(sortedColumn, order == SortOrder.Descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending);
        _grid.ClearSelection(); foreach (DataGridViewRow row in _grid.Rows) if (row.Tag is AccessoryItem item && item.Id == selected) row.Selected = true;
        _count.Text = $"Category totals: {categoryItems.Count} items · {categoryItems.Count(i => Status(i) == "Assigned")} assigned · {categoryItems.Count(i => Status(i) == "Available")} available · {categoryItems.Count(i => i.Retired)} retired. Showing {_shown.Count}.";
    }
    private void Edit(AccessoryItem? item)
    {
        using var dialog = new AccessoryEditor(_ad(), _data.Categories, item, _category.SelectedIndex > 0 ? _category.Text : "Tablets");
        dialog.SaveRequested = draft => { _store.Save(draft, _actor); _changed?.Invoke(draft.AssetTag,$"Accessory {draft.AssetTag} ({draft.Category}) saved. Assigned to: {draft.AssignedName} ({draft.Username}). Physical receipt/return was not separately confirmed.");return true; };
        if (dialog.ShowDialog(this) == DialogResult.OK) Reload();
    }
    private void DeleteSelected()
    {
        if (Selected is not { } item)
        {
            MessageBox.Show(this, "Select an accessory to delete.", "Accessories", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var assigned = item.Username.Length > 0 ? $"\r\nAssigned to: {item.AssignedName} ({item.Username})" : "";
        if (MessageBox.Show(this, $"Delete {item.AssetTag} from {item.Category}?{assigned}\r\n\r\nThis removes the inventory entry and its assignment. Its audit history is retained.",
            "Delete Accessory", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        _store.Delete(item, _actor);
        _changed?.Invoke(item.AssetTag,$"Accessory {item.AssetTag} ({item.Category}) was deleted from inventory. Its assignment was removed and audit history retained.");
        Reload();
    }
    private void AddCategory()
    {
        using var dialog = new Form { Text = "Add Accessory Category", Size = new Size(370, 150), StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false };
        var name = new TextBox { Dock = DockStyle.Top, PlaceholderText = "Category name" };
        var save = new Button { Text = "Add", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        dialog.Controls.Add(name); dialog.Controls.Add(save); dialog.AcceptButton = save;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _store.AddCategory(name.Text); Reload(); _category.SelectedItem = name.Text.Trim();
        _changed?.Invoke(name.Text.Trim(),$"Accessory category {name.Text.Trim()} was added.");
    }
    private void ShowHistory()
    {
        if (Selected is not { } item) return;
        var history = _store.Load().History.Where(h => h.After.Id == item.Id).OrderByDescending(h => h.AtUtc);
        var text = string.Join("\r\n\r\n", history.Select(h => $"{h.AtUtc.ToLocalTime():g} — {h.Actor}\r\n" +
            $"Assigned: {h.Before?.AssignedName ?? "(new item)"} [{h.Before?.Username}] → {h.After.AssignedName} [{h.After.Username}]\r\n" +
            $"Category: {h.Before?.Category} → {h.After.Category}; Tag: {h.Before?.AssetTag} → {h.After.AssetTag}\r\n" +
            $"Model: {h.After.Model}; Serial: {h.After.SerialNumber}; Status: {Status(h.After)}; Location: {h.After.Location}\r\nNotes: {h.After.Notes}"));
        using var dialog = new Form { Text = "Accessory History — " + item.AssetTag, Size = new Size(730, 500), StartPosition = FormStartPosition.CenterParent };
        dialog.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Text = text }); dialog.ShowDialog(this);
    }
    private void Export()
    {
        using var dialog = new SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = "Accessories.csv" };
        if (dialog.ShowDialog(this) == DialogResult.OK) File.WriteAllText(dialog.FileName, AccessoryStore.ExportCsv(_grid.Rows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<AccessoryItem>()), new UTF8Encoding(true));
    }
}

internal sealed class AccessoryEditor : Form
{
    public Func<AccessoryItem, bool>? SaveRequested { get; set; }
    public AccessoryEditor(IAdService ad, IReadOnlyList<string> categories, AccessoryItem? existing, string initialCategory)
    {
        Text = existing is null ? "Add Accessory" : "Edit / Assign Accessory"; Icon = AppIcon.Shared;
        Size = new Size(580, 610); StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        void Label(string text) => body.Controls.Add(new Label { Text = text, AutoSize = true });
        TextBox Field(string label, string value) { Label(label); var box = new TextBox { Width = 510, Text = value }; body.Controls.Add(box); return box; }
        Label("Category (select or type a new category)");
        var category = new ComboBox { Width = 510, DropDownStyle = ComboBoxStyle.DropDown }; category.Items.AddRange(categories.Cast<object>().ToArray()); category.Text = existing?.Category ?? initialCategory; body.Controls.Add(category);
        var tag = Field("Asset tag / item name (unique, required)", existing?.AssetTag ?? "");
        var model = Field("Model", existing?.Model ?? ""); var serial = Field("Serial number", existing?.SerialNumber ?? "");
        var location = Field("Location", existing?.Location ?? ""); var notes = Field("Notes", existing?.Notes ?? "");
        var username = existing?.Username ?? ""; var assignedName = existing?.AssignedName ?? ""; var sid = existing?.UserSid ?? "";
        var assigned = Field("Assigned to", username.Length == 0 ? "Unassigned / available" : $"{assignedName} ({username})"); assigned.ReadOnly = true;
        var row = new FlowLayoutPanel { Width = 510, Height = 38 };
        var choose = new Button { Text = "Select person...", AutoSize = true }; var clear = new Button { Text = "Unassign", AutoSize = true };
        row.Controls.AddRange([choose, clear]); body.Controls.Add(row);
        choose.Click += (_, _) =>
        {
            using var picker = new ManagerPickerDialog(ad, "Assign Accessory to Person");
            if (picker.ShowDialog(this) != DialogResult.OK || picker.Selected is not { } person) return;
            try { var foundSid = ad.GetUserSid(person.SamAccountName) ?? throw new InvalidOperationException("Could not resolve this AD account."); username = person.SamAccountName; assignedName = $"{person.Surname}, {person.GivenName}"; sid = foundSid; assigned.Text = $"{assignedName} ({username})"; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Assignment", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        clear.Click += (_, _) => { username = assignedName = sid = ""; assigned.Text = "Unassigned / available"; };
        var retired = new CheckBox { Text = "Retired (must be unassigned)", AutoSize = true, Checked = existing?.Retired ?? false }; body.Controls.Add(retired);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 44 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel }; var save = new Button { Text = "Save" };
        buttons.Controls.AddRange([cancel, save]); Controls.Add(body); Controls.Add(buttons); CancelButton = cancel;
        save.Click += (_, _) =>
        {
            try
            {
                var draft = new AccessoryItem(existing?.Id ?? Guid.NewGuid().ToString("N"), existing?.Revision ?? 0, category.Text, tag.Text, model.Text.Trim(), serial.Text, username, assignedName, sid, location.Text.Trim(), notes.Text.Trim(), retired.Checked);
                if (SaveRequested?.Invoke(draft) == true) { DialogResult = DialogResult.OK; Close(); }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could Not Save Accessory", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
    }
}


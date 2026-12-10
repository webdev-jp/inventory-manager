using InventoryManager.Core.Ad;
using InventoryManager.App.Onboarding;

namespace InventoryManager.App.Dialogs;

public sealed class PersonGroupsPanel : UserControl
{
    private readonly ListView _groups = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true };
    private readonly Button _refresh = new() { Text = "Refresh groups", AutoSize = true };
    private readonly Button _add = new() { Text = "Add to groups...", AutoSize = true };
    private readonly Button _remove = new() { Text = "Remove selected security groups", AutoSize = true, Enabled = false };
    private readonly TextBox _status = new() { Dock = DockStyle.Bottom, Height = 80, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control };
    private readonly AdGroupMembershipService _service;
    private readonly string _username;
    private readonly IAdService _ad;
    private bool _loaded, _busy;
    public bool IsChangingMemberships { get; private set; }
    public PersonGroupsPanel(AdGroupMembershipService service, string username, IAdService ad)
    {
        _service = service; _username = username; _ad = ad; Dock = DockStyle.Fill;
        _groups.Columns.Add("Group", 260); _groups.Columns.Add("Type", 110); _groups.Columns.Add("Scope", 110); _groups.Columns.Add("Distinguished name", 600);
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        top.Controls.AddRange([_refresh, _add, _remove]);
        _status.Text = "Direct AD memberships only. Primary and nested memberships cannot be removed here.";
        Controls.Add(_groups); Controls.Add(_status); Controls.Add(top);
        _groups.SelectedIndexChanged += (_, _) => UpdateButtons();
        _refresh.Click += async (_, _) => await LoadAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _add.Click += async (_, _) => await AddAsync();
    }
    private void UpdateButtons()
    {
        _refresh.Enabled = !_busy;
        _add.Enabled = !_busy && !string.IsNullOrWhiteSpace(_username);
        _remove.Enabled = !_busy && _groups.SelectedItems.Count > 0 && _groups.SelectedItems.Cast<ListViewItem>().All(i => i.Tag is DirectGroupMembership m && m.Group.IsSecurityGroup);
    }
    public async Task EnsureLoadedAsync() { if (!_loaded) await LoadAsync(); }
    private async Task AddAsync()
    {
        if (_busy) return;
        _busy = true; UpdateButtons(); _status.Text = "Loading available AD security groups...";
        var results = new List<string>();
        try
        {
            // Fetch and check AD on a worker; the reused picker filters this snapshot locally.
            var options = await Task.Run(() => _service.GetAdditionOptions(_username));
            if (IsDisposed) return;
            using var picker = new GroupPickerDialog(_ad, options.CanPickPrivileged, options.Groups, options.DomainSid);
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedGroups.Count == 0)
            {
                _service.CancelAddition(_username); _status.Text = "Group addition cancelled; no memberships changed."; return;
            }
            var selected = picker.SelectedGroups;
            if (MessageBox.Show(this, $"Add {_username} to these AD security groups?\r\n\r\n{string.Join("\r\n", selected.Select(g => g.Name))}",
                "Confirm group membership additions", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _service.CancelAddition(_username); _status.Text = "Group addition cancelled; no memberships changed."; return;
            }
            IsChangingMemberships = true; _status.Text = "Adding selected memberships in AD...";
            foreach (var group in selected)
            {
                try { results.Add(await Task.Run(() => _service.Add(_username, options.UserSid, group))); }
                catch (Exception ex) { results.Add($"Not confirmed: {group.Name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { if (!IsDisposed) _status.Text = ex.Message; }
        finally { _busy = IsChangingMemberships = false; if (!IsDisposed) UpdateButtons(); }
        if (IsDisposed || results.Count == 0) return;
        await LoadAsync();
        _status.Text = string.Join("\r\n", results) + "\r\nRefresh Access to update any already-loaded cloud/nested results.";
    }
    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true; UpdateButtons(); _status.Text = "Reading direct AD memberships...";
        try
        {
            var rows = await Task.Run(() => _service.List(_username));
            if (IsDisposed) return;
            _groups.Items.Clear();
            foreach (var row in rows) _groups.Items.Add(new ListViewItem([row.Group.Name, row.Group.IsSecurityGroup ? "Security" : "Distribution", row.Group.Scope, row.Group.DistinguishedName]) { Tag = row });
            _loaded = true; _status.Text = $"{rows.Count} direct membership(s). Use Add to groups, or select memberships to remove. Nested access is shown in Access; primary group is not listed.";
        }
        catch (Exception ex) { if (!IsDisposed) { _loaded = false; _groups.Items.Clear(); _status.Text = ex.Message; } }
        finally { _busy = false; if (!IsDisposed) UpdateButtons(); }
    }
    private async Task RemoveAsync()
    {
        if (_busy) return;
        var selected = _groups.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<DirectGroupMembership>().ToList();
        if (selected.Count == 0 || selected.Any(m => !m.Group.IsSecurityGroup)) return;
        if (MessageBox.Show(this, $"Remove {_username} from these AD security groups?\r\n\r\n{string.Join("\r\n", selected.Select(m => m.Group.Name))}\r\n\r\nThe group objects will not be deleted.", "Remove security group memberships", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        _busy = IsChangingMemberships = true; UpdateButtons(); _status.Text = "Removing selected direct memberships in AD...";
        var results = new List<string>();
        try
        {
            foreach (var member in selected)
            {
                try { await Task.Run(() => _service.Remove(_username, member)); results.Add($"Removed: {member.Group.Name}"); }
                catch (Exception ex) { results.Add($"Not confirmed: {member.Group.Name}: {ex.Message}"); }
            }
        }
        finally { _busy = IsChangingMemberships = false; }
        if (IsDisposed) return;
        await LoadAsync();
        _status.Text = string.Join("\r\n", results) + "\r\nRefresh Access to update any already-loaded cloud/nested results.";
    }
}

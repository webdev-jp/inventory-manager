using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// Port of the PowerShell build's Show-ActiveDirectorySyncDialog: runs the full
/// AdUserMatchCheckService pass across the whole inventory (the same engine "Check AD" runs
/// per-row) and shows the results as a 5-tab dashboard - User Disabled, User Not Found in AD,
/// Computer Disabled, Recent AD Changes (30 days), and Computers Not in Inventory (with an import
/// action). Running the check is a real write (it saves the inventory with refreshed AD flags/
/// auto-moved statuses), same as the PowerShell build.
/// </summary>
public sealed class ActiveDirectorySyncDialog : Form
{
    private const string ComputersOuDn = "OU=Domain Computers,DC=contoso,DC=local";
    private const string DisabledComputersOuDn = "OU=Disabled Computers,OU=Domain Computers,DC=contoso,DC=local";

    private readonly IAdService _adService;
    private readonly InventoryStore _store;
    private readonly Action _saveAndRefresh;
    private readonly Action<string, AppLogLevel> _log;
    private readonly Func<InventoryItem,Task> _prepareImport;
    private bool _importing;

    private readonly DataGridView _gridDisabled = NewReadOnlyGrid();
    private readonly DataGridView _gridNotFound = NewReadOnlyGrid();
    private readonly DataGridView _gridCompDisabled = NewReadOnlyGrid();
    private readonly DataGridView _gridChanges = NewReadOnlyGrid();
    private readonly DataGridView _gridMissing = NewReadOnlyGrid(multiSelect: true);
    private readonly ComboBox _cmbImportTarget = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(125, 7), Size = new Size(160, 20) };
    private readonly Label _lblResult = new() { Text = "Running Active Directory check...", Location = new Point(10, 8), Size = new Size(680, 34), AutoEllipsis = true };

    private static DataGridView NewReadOnlyGrid(bool multiSelect = false) => new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        MultiSelect = multiSelect,
        SelectionMode = multiSelect ? DataGridViewSelectionMode.FullRowSelect : DataGridViewSelectionMode.CellSelect,
    };

    public ActiveDirectorySyncDialog(IAdService adService, InventoryStore store, Action saveAndRefresh, Action<string, AppLogLevel> log, Func<InventoryItem,Task>? prepareImport=null)
    {
        _adService = adService;
        _store = store;
        _saveAndRefresh = saveAndRefresh;
        _log = log;
        _prepareImport=prepareImport??(item=>Task.Run(()=>DeviceImportPreparation.Prepare(_adService,item)));

        Icon = AppIcon.Shared;
        Text = "Active Directory Sync";
        Size = new Size(900, 600);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(700, 400);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        var tabDisabled = new TabPage("User Disabled");
        tabDisabled.Controls.Add(_gridDisabled);
        var tabNotFound = new TabPage("User Not Found in AD");
        tabNotFound.Controls.Add(_gridNotFound);
        var tabCompDisabled = new TabPage("Computer Disabled");
        tabCompDisabled.Controls.Add(_gridCompDisabled);
        var tabChanges = new TabPage("Recent AD Changes (30 days)");
        tabChanges.Controls.Add(_gridChanges);

        var tabMissing = new TabPage("Computers Not in Inventory");
        var importPanel = new Panel { Dock = DockStyle.Top, Height = 36 };
        importPanel.Controls.Add(new Label { Text = "Import selected as:", Location = new Point(10, 10), Size = new Size(110, 20) });
        foreach (var status in InventorySchema.VisibleStatuses)
        {
            _cmbImportTarget.Items.Add(status.Label);
        }
        // IT Stock (the old default here) is hidden; default to Disabled Devices - an imported computer isn't
        // assumed to be in active service.
        var defaultIndex = _cmbImportTarget.Items.IndexOf("Disabled Devices");
        _cmbImportTarget.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;
        importPanel.Controls.Add(_cmbImportTarget);
        var btnImportMissing = new Button { Text = "Import Selected", Location = new Point(295, 5), Size = new Size(120, 26) };
        btnImportMissing.Click += (_, _) => ImportSelectedMissing();
        importPanel.Controls.Add(btnImportMissing);
        tabMissing.Controls.Add(_gridMissing);
        tabMissing.Controls.Add(importPanel);

        tabs.TabPages.Add(tabDisabled);
        tabs.TabPages.Add(tabNotFound);
        tabs.TabPages.Add(tabCompDisabled);
        tabs.TabPages.Add(tabChanges);
        tabs.TabPages.Add(tabMissing);

        var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 45 };
        bottomPanel.Controls.Add(_lblResult);
        var btnRefresh = new Button { Text = "Refresh", Location = new Point(700, 8), Size = new Size(80, 28) };
        btnRefresh.Click += (_, _) => RunCheck();
        bottomPanel.Controls.Add(btnRefresh);
        var btnClose = new Button { Text = "Close", Location = new Point(790, 8), Size = new Size(80, 28) };
        btnClose.Click += (_, _) => Close();
        bottomPanel.Controls.Add(btnClose);

        Controls.Add(tabs);
        Controls.Add(bottomPanel);

        Shown += (_, _) => RunCheck();
        FormClosing+=(_,e)=>{if(_importing)e.Cancel=true;};
    }

    private void RunCheck()
    {
        if(_importing)return;
        _lblResult.Text = "Running Active Directory check... (this can take several seconds - the window may look unresponsive, it isn't)";
        Cursor = Cursors.WaitCursor;
        Application.DoEvents();

        try
        {
            AdMatchCheckResult? matchResult;
            try
            {
                var allUsers = _adService.ListAllUsers();
                var allComputers = _adService.ListComputersInOu(ComputersOuDn);
                using var reconciliation=InventoryManager.Core.Tickets.TicketRequirement.BeginAdReconciliation();
                matchResult = AdUserMatchCheckService.Run(_store.Items, allUsers, allComputers, DisabledComputersOuDn);
                _saveAndRefresh();

                // Maintainer, 2026-09-17: "log everything that was changed/moved with the AD sync" -
                // one Activity Log line per device this run actually changed something about
                // (never a line for every row checked - most runs touch nothing), plus one overall
                // summary line. The per-field tamper-evident ledger already separately records
                // Status/FirstName/LastName changes via the normal SaveAndRefresh path - this is
                // purely for at-a-glance visibility in the Activity Log.
                _log($"Active Directory Sync: checked {matchResult.TotalAdUsers} AD user(s) - {matchResult.Changes.Count} record(s) changed ({matchResult.AutoMovedCount} moved to Disabled Devices).", AppLogLevel.Info);
                foreach (var change in matchResult.Changes)
                {
                    _log($"AD Sync - '{change.DeviceName}': {change.Summary}", AppLogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not query Active Directory: {ex.Message}", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                matchResult = null;
            }

            if (matchResult is not null)
            {
                _gridDisabled.DataSource = _store.Items.Where(i => i.ADFlagReason == "AD account disabled")
                    .Select(i => new { i.DeviceName, i.LastName, i.FirstName, Status = i.Status }).ToList();
                _gridNotFound.DataSource = _store.Items.Where(i => i.ADFlagReason == "No matching AD user found")
                    .Select(i => new { i.DeviceName, i.LastName, i.FirstName, Status = i.Status }).ToList();
                _gridCompDisabled.DataSource = _store.Items.Where(i => !string.IsNullOrEmpty(i.ADComputerDisabled))
                    .Select(i => new { i.DeviceName, i.LastName, i.FirstName, Status = i.Status }).ToList();
            }

            IReadOnlyList<AdUserChangeInfo> changes = [];
            IReadOnlyList<string> missingComputers = [];
            try
            {
                changes = _adService.GetRecentlyChangedUsers(30);
                _gridChanges.DataSource = changes.Select(c => new
                {
                    Name = $"{c.GivenName} {c.Surname}",
                    c.Enabled,
                    c.WhenChanged,
                    c.WhenCreated,
                    MatchedCount = InventoryLookup.FindByName(_store.Items, c.Surname, c.GivenName).Count,
                    MatchText = FormatMatchText(c),
                }).ToList();

                var enabledComputerNames = _adService.ListComputersInOu(ComputersOuDn).Where(c => c.Enabled).Select(c => c.Name);
                missingComputers = InventoryLookup.FindComputersNotInInventory(_store.Items, enabledComputerNames);
                _gridMissing.DataSource = missingComputers.Select(name => new { ComputerName = name }).ToList();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not query Active Directory: {ex.Message}", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            _lblResult.Text = matchResult is not null
                ? $"Checked against {matchResult.TotalAdUsers} AD user(s): {matchResult.ComputerNotFoundCount} computer(s) not in AD (flagged purple), {matchResult.NotFoundDeviceCount} have no matching AD user (see the tab above), {matchResult.DisabledDeviceCount} belong to a disabled account, {matchResult.ComputerDisabledCount} have a disabled computer object ({matchResult.AutoMovedCount} auto-moved to Disabled Devices). {changes.Count} recent AD change(s). {missingComputers.Count} AD computer(s) not in inventory."
                : "Active Directory check could not complete - see error dialog.";
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private string FormatMatchText(AdUserChangeInfo change)
    {
        var matches = InventoryLookup.FindByName(_store.Items, change.Surname, change.GivenName);
        if (matches.Count == 0)
        {
            return "No matching device";
        }
        return string.Join("; ", matches.Select(m =>
        {
            var label = InventorySchema.Statuses.FirstOrDefault(s => s.Key == m.Status)?.Label ?? m.Status;
            return $"{m.DeviceName} ({label})";
        }));
    }

    private async void ImportSelectedMissing()
    {
        if(_importing)return;
        if (_gridMissing.SelectedRows.Count == 0)
        {
            MessageBox.Show(this, "Select one or more computers to import.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var targetLabel = (string)_cmbImportTarget.SelectedItem!;
        var targetStatus = InventorySchema.Statuses.First(s => s.Label == targetLabel).Key;
        var names = _gridMissing.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => (string)((dynamic)r.DataBoundItem!).ComputerName)
            .ToList();
        var disableNotice=targetStatus=="DisabledDevices"?"\r\n\r\nEach computer will be disabled in AD and verified before import. Computers that cannot be verified will be skipped.":"";
        var confirm = MessageBox.Show(this, $"Import {names.Count} computer(s) into '{targetLabel}'?"+disableNotice, "Confirm Import", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        using var importScope=InventoryManager.Core.Tickets.TicketRequirement.BeginDeviceImport();
        _importing=true;Enabled=false;Cursor=Cursors.WaitCursor;
        try
        {
            _store.Load();
            var existingBefore=_store.Items.Select(i=>i.DeviceName.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ready=new List<InventoryItem>();var failed=0;var alreadyPresent=0;
            foreach (var name in names.Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if(existingBefore.Contains(name.Trim())){alreadyPresent++;continue;}
                var item = new InventoryItem { Status = targetStatus };
                foreach (var field in InventorySchema.FieldDefs)item[field.Key] = InventorySchema.GetFieldDefault(field);
                item.DeviceName = name.Trim();item["Domain"] = "CONTOSO";
                _lblResult.Text="Preparing import: "+item.DeviceName;
                try{await _prepareImport(item);ready.Add(item);}
                catch(Exception ex){failed++;_log("AD device import skipped '"+item.DeviceName+"': "+ex.Message,AppLogLevel.Warning);}
            }
            _store.Load();
            var existing=_store.Items.Select(i=>i.DeviceName.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added=0;var duplicate=alreadyPresent;var nextId=InventorySchema.GetNextId(_store.Items);
            foreach(var item in ready)
            {
                if(!existing.Add(item.DeviceName)){duplicate++;continue;}
                item.Id=nextId++;_store.Items.Add(item);added++;
            }
            if(added>0)_saveAndRefresh();
            // Refresh the view without running another mutating AD sync after the import.
            var imported=ready.Select(i=>i.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remaining=_gridMissing.Rows.Cast<DataGridViewRow>()
                .Select(r=>(string)((dynamic)r.DataBoundItem!).ComputerName).Where(n=>!imported.Contains(n)).ToArray();
            _gridMissing.DataSource=remaining.Select(n=>new{ComputerName=n}).ToList();
            _gridCompDisabled.DataSource=_store.Items.Where(i=>!string.IsNullOrEmpty(i.ADComputerDisabled))
                .Select(i=>new{i.DeviceName,i.LastName,i.FirstName,Status=i.Status}).ToList();
            var message=$"Imported {added} computer(s) into '{targetLabel}'. {duplicate} already in inventory; {failed} failed/skipped. See the log for failure details.";
            _lblResult.Text=message;_log(message,AppLogLevel.Info);
            MessageBox.Show(this,message,"Import Complete",MessageBoxButtons.OK,failed>0?MessageBoxIcon.Warning:MessageBoxIcon.Information);
        }
        catch(Exception ex)
        {
            _store.Load();
            _log("AD device import failed: "+ex.Message,AppLogLevel.Error);
            MessageBox.Show(this,ex.Message+"\r\nSome AD disables may already have applied. Review the log before retrying.","Import failed",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally{_importing=false;Enabled=true;Cursor=Cursors.Default;}
    }
}


using InventoryManager.Core;
using InventoryManager.Core.CellPhones;
using InventoryManager.Core.Models;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// Reviews a carrier device-report CSV matched to PEOPLE (everyone in the inventory plus everyone in
/// AD once loaded - see <see cref="CellPhonePersonMatcher"/>) and applies exactly the rows the operator
/// ticks; nothing is written just from loading the CSV. Maintainer, 2026-09-23 first built this against
/// device rows; 2026-10-19: "when I import the cellphone numbers they're matched to the users, and I can
/// update as many people as I want to select".
/// <para><b>Matched</b>: one row per person with a checkbox - tick any number of them. Each row shows
/// WHERE the number will be written (their device, their No Device record, or a new No Device record
/// when they have none), the current vs. new number/model, and a note when it overwrites a different
/// number or changes nothing. <b>Ambiguous</b>: the name fits several people - pick the right one per
/// row (or leave "(skip)"). <b>Unmatched</b>: nobody matched the name - you can still assign the line
/// to any person from the list, or leave it. <b>Already up to date</b>: people who already have this exact
/// number (and model) are left out of the import automatically - they can't be checked or applied
/// (Maintainer, 2026-10-19: "anyone who already has the same number they're automatically excluded").</para>
/// </summary>
public sealed class CellPhoneImportDialog : Form
{
    private readonly CellPhonePersonMatchResult _result;
    private readonly IReadOnlyList<PersonSummary> _people;
    private readonly List<InventoryItem> _items;
    private readonly Action _saveAndRefresh;
    private readonly Action<string> _log;
    private readonly string _adNote;

    private const string SkipOption = "(skip)";
    private readonly Dictionary<string, PersonSummary> _personByLabel = new(StringComparer.Ordinal);
    private List<string> _allPeopleLabels = [];

    private readonly DataGridView _gridMatched = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false,
    };
    private readonly DataGridView _gridAmbiguous = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false,
    };
    private readonly DataGridView _gridUnmatched = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false,
    };
    private readonly DataGridView _gridUpToDate = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false,
    };
    private readonly List<CellPhonePersonMatch> _toImport;
    private readonly List<CellPhonePersonMatch> _upToDate;
    private readonly Label _lblInfo = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(10, 0, 0, 0) };

    public CellPhoneImportDialog(CellPhonePersonMatchResult result, IReadOnlyList<PersonSummary> people, List<InventoryItem> items, bool adLoaded, Action saveAndRefresh, Action<string> log)
    {
        _result = result;
        _people = people;
        _items = items;
        _saveAndRefresh = saveAndRefresh;
        _log = log;
        _toImport = result.Matched.Where(m => !m.IsNoChange).ToList();
        _upToDate = result.Matched.Where(m => m.IsNoChange).ToList();
        // Only people on the Device Inventory / Off Domain Laptops tabs are matched, so the AD list being loaded no longer matters here.
        _adNote = " Only people in Device Inventory and Off Domain Laptops are matched.";

        Icon = AppIcon.Shared;
        Text = "Import Cell Phone Numbers";
        Size = new Size(1100, 640);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(850, 420);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var tabMatched = new TabPage($"Matched ({_toImport.Count})");
        tabMatched.Controls.Add(_gridMatched);
        var tabAmbiguous = new TabPage($"Ambiguous ({result.Ambiguous.Count})");
        tabAmbiguous.Controls.Add(_gridAmbiguous);
        var tabUnmatched = new TabPage($"Unmatched ({result.Unmatched.Count})");
        tabUnmatched.Controls.Add(_gridUnmatched);
        tabs.TabPages.Add(tabMatched);
        tabs.TabPages.Add(tabAmbiguous);
        tabs.TabPages.Add(tabUnmatched);
        var tabUpToDate = new TabPage($"Already up to date ({_upToDate.Count})");
        tabUpToDate.Controls.Add(_gridUpToDate);
        tabs.TabPages.Add(tabUpToDate);

        // A FlowLayoutPanel recomputes each button's position from the panel's CURRENT size on every
        // layout pass, so the buttons can't drift off-screen the way fixed locations / Anchor did here
        // before (found live 2026-09-23). Added in reverse of the reading order (RightToLeft flow).
        var buttonFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 8, 8, 0),
        };
        var btnClose = new Button { Text = "Close", Size = new Size(90, 28), Margin = new Padding(6, 0, 0, 0) };
        btnClose.Click += (_, _) => Close();
        buttonFlow.Controls.Add(btnClose);
        var btnApply = new Button { Text = "Apply Checked", Size = new Size(120, 28), Margin = new Padding(6, 0, 0, 0) };
        btnApply.Click += (_, _) => ApplyChecked();
        buttonFlow.Controls.Add(btnApply);
        var btnUncheck = new Button { Text = "Uncheck All", Size = new Size(95, 28), Margin = new Padding(6, 0, 0, 0) };
        btnUncheck.Click += (_, _) => SetAllChecked(_ => false);
        buttonFlow.Controls.Add(btnUncheck);
        var btnBlanks = new Button { Text = "Check Only Blanks", Size = new Size(130, 28), Margin = new Padding(6, 0, 0, 0) };
        btnBlanks.Click += (_, _) => SetAllChecked(m => !m.OverwritesDifferentNumber);
        buttonFlow.Controls.Add(btnBlanks);
        var btnCheckAll = new Button { Text = "Check All Changes", Size = new Size(130, 28), Margin = new Padding(6, 0, 0, 0) };
        btnCheckAll.Click += (_, _) => SetAllChecked(_ => true);
        buttonFlow.Controls.Add(btnCheckAll);

        var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 45 };
        bottomPanel.Controls.Add(_lblInfo);
        bottomPanel.Controls.Add(buttonFlow);

        Controls.Add(tabs);
        Controls.Add(bottomPanel);

        // Space/click toggles the checkbox; commit immediately so the count in the label stays right.
        _gridMatched.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_gridMatched.IsCurrentCellDirty) { _gridMatched.CommitEdit(DataGridViewDataErrorContexts.Commit); }
        };
        _gridMatched.CellValueChanged += (_, _) => UpdateInfoLabel();

        Shown += (_, _) => Populate();
    }

    private static string PersonLabel(PersonSummary p)
    {
        var name = p.LastName.Length > 0 && p.FirstName.Length > 0 ? $"{p.LastName}, {p.FirstName}" : $"{p.LastName}{p.FirstName}".Trim();
        if (name.Length == 0) { name = p.Username; }
        var extra = new List<string>();
        if (p.Username.Length > 0 && !string.Equals(p.Username, name, StringComparison.OrdinalIgnoreCase)) { extra.Add(p.Username); }
        if (p.Ad is { Title.Length: > 0 } ad) { extra.Add(ad.Title); }
        var label = extra.Count > 0 ? $"{name} ({string.Join(", ", extra)})" : name;
        return label;
    }

    private string UniqueLabel(PersonSummary person)
    {
        var label = PersonLabel(person);
        var n = 2;
        while (_personByLabel.ContainsKey(label))
        {
            label = $"{PersonLabel(person)} #{n++}";
        }
        _personByLabel[label] = person;
        return label;
    }

    private void Populate()
    {
        // Every person, as a pick-list for Unmatched (and, narrowed, for Ambiguous).
        _allPeopleLabels = _people
            .OrderBy(p => p.LastName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.FirstName, StringComparer.OrdinalIgnoreCase)
            .Select(UniqueLabel)
            .ToList();

        // ---- Matched ----
        _gridMatched.Columns.Clear();
        _gridMatched.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Apply", HeaderText = "Apply", FillWeight = 30 });
        AddReadOnlyColumn(_gridMatched, "CsvName", "CSV name", 70);
        AddReadOnlyColumn(_gridMatched, "Person", "Person", 90);
        AddReadOnlyColumn(_gridMatched, "Updates", "Writes to", 70);
        AddReadOnlyColumn(_gridMatched, "CurrentCell", "Current cell #", 60);
        AddReadOnlyColumn(_gridMatched, "NewCell", "New cell #", 60);
        AddReadOnlyColumn(_gridMatched, "CurrentModel", "Current model", 60);
        AddReadOnlyColumn(_gridMatched, "NewModel", "New model", 60);
        AddReadOnlyColumn(_gridMatched, "Note", "Note", 80);
        _gridMatched.Rows.Clear();
        foreach (var match in _toImport)
        {
            var note = match.OverwritesDifferentNumber ? "Overwrites a different number"
                : match.TargetKind == CellPhoneTargetKind.NewNoDeviceRecord ? "Creates a No Device record"
                : "";
            var index = _gridMatched.Rows.Add(true, match.CsvRow.RawUserName, PersonLabel(match.Person), match.TargetDescription,
                match.CurrentNumber, match.CsvRow.WirelessNumber, match.CurrentModel, match.CsvRow.DeviceModel, note);
            _gridMatched.Rows[index].Tag = match;
            if (match.OverwritesDifferentNumber) { _gridMatched.Rows[index].DefaultCellStyle.BackColor = Color.FromArgb(255, 235, 200); }
        }

        // ---- Already up to date (excluded automatically) ----
        _gridUpToDate.Columns.Clear();
        _gridUpToDate.Rows.Clear();
        AddReadOnlyColumn(_gridUpToDate, "CsvName", "CSV name", 70);
        AddReadOnlyColumn(_gridUpToDate, "Person", "Person", 90);
        AddReadOnlyColumn(_gridUpToDate, "Where", "Where", 70);
        AddReadOnlyColumn(_gridUpToDate, "Cell", "Cell #", 60);
        AddReadOnlyColumn(_gridUpToDate, "Model", "Model", 60);
        foreach (var match in _upToDate)
        {
            _gridUpToDate.Rows.Add(match.CsvRow.RawUserName, PersonLabel(match.Person), match.TargetDescription, match.CurrentNumber, match.CurrentModel);
        }

        // ---- Ambiguous ----
        _gridAmbiguous.Columns.Clear();
        _gridAmbiguous.Rows.Clear();
        AddReadOnlyColumn(_gridAmbiguous, "CsvName", "CSV name", 60);
        AddReadOnlyColumn(_gridAmbiguous, "Wireless", "Wireless #", 40);
        _gridAmbiguous.Columns.Add(new DataGridViewComboBoxColumn { Name = "Candidate", HeaderText = "Which person is this?", FillWeight = 120 });
        foreach (var ambiguity in _result.Ambiguous)
        {
            var options = new List<string> { SkipOption };
            options.AddRange(ambiguity.Candidates.Select(c => _personByLabel.First(kv => ReferenceEquals(kv.Value, c)).Key));
            var rowIndex = _gridAmbiguous.Rows.Add(ambiguity.CsvRow.RawUserName, ambiguity.CsvRow.WirelessNumber, SkipOption);
            var row = _gridAmbiguous.Rows[rowIndex];
            row.Tag = ambiguity;
            ((DataGridViewComboBoxCell)row.Cells["Candidate"]).Items.AddRange(options.Cast<object>().ToArray());
            row.Cells["Candidate"].Value = SkipOption;
        }

        // ---- Unmatched ----
        _gridUnmatched.Columns.Clear();
        _gridUnmatched.Rows.Clear();
        AddReadOnlyColumn(_gridUnmatched, "CsvName", "CSV name", 60);
        AddReadOnlyColumn(_gridUnmatched, "Wireless", "Wireless #", 40);
        AddReadOnlyColumn(_gridUnmatched, "Model", "Device model", 50);
        var assignColumn = new DataGridViewComboBoxColumn { Name = "Assign", HeaderText = "Assign to person (optional)", FillWeight = 120 };
        assignColumn.Items.Add(SkipOption);
        assignColumn.Items.AddRange(_allPeopleLabels.Cast<object>().ToArray());
        _gridUnmatched.Columns.Add(assignColumn);
        foreach (var csv in _result.Unmatched)
        {
            var rowIndex = _gridUnmatched.Rows.Add(csv.RawUserName, csv.WirelessNumber, csv.DeviceModel, SkipOption);
            _gridUnmatched.Rows[rowIndex].Tag = csv;
        }

        UpdateInfoLabel();
    }

    private static void AddReadOnlyColumn(DataGridView grid, string name, string header, float weight) =>
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = header, ReadOnly = true, FillWeight = weight });

    private void SetAllChecked(Func<CellPhonePersonMatch, bool> shouldCheck)
    {
        foreach (DataGridViewRow row in _gridMatched.Rows)
        {
            if (row.Tag is CellPhonePersonMatch match)
            {
                row.Cells["Apply"].Value = shouldCheck(match);
            }
        }
        UpdateInfoLabel();
    }

    private int CheckedCount() =>
        _gridMatched.Rows.Cast<DataGridViewRow>().Count(r => r.Cells["Apply"].Value is true);

    private void UpdateInfoLabel()
    {
        _lblInfo.Text = $"{_toImport.Count} to import ({CheckedCount()} checked), {_upToDate.Count} already up to date (skipped), {_result.Ambiguous.Count} ambiguous, {_result.Unmatched.Count} unmatched.{_adNote}";
    }

    /// <summary>Collects every checked match plus every ambiguous/unmatched line the operator assigned.</summary>
    private List<CellPhonePersonMatch> CollectSelected() => CollectSelected(out _);

    private List<CellPhonePersonMatch> CollectSelected(out int skippedUpToDate)
    {
        skippedUpToDate = 0;
        var selected = new List<CellPhonePersonMatch>();
        foreach (DataGridViewRow row in _gridMatched.Rows)
        {
            if (row.Tag is CellPhonePersonMatch match && row.Cells["Apply"].Value is true)
            {
                selected.Add(match);
            }
        }
        foreach (DataGridViewRow row in _gridAmbiguous.Rows)
        {
            if (row.Tag is CellPhonePersonAmbiguity ambiguity && row.Cells["Candidate"].Value is string chosen && chosen != SkipOption
                && _personByLabel.TryGetValue(chosen, out var person))
            {
                var resolved = CellPhonePersonMatcher.Resolve(ambiguity.CsvRow, person);
                if (resolved.IsNoChange) { skippedUpToDate++; } else { selected.Add(resolved); }
            }
        }
        foreach (DataGridViewRow row in _gridUnmatched.Rows)
        {
            if (row.Tag is CellPhoneCsvRow csv && row.Cells["Assign"].Value is string chosen && chosen != SkipOption
                && _personByLabel.TryGetValue(chosen, out var person))
            {
                var resolved = CellPhonePersonMatcher.Resolve(csv, person);
                if (resolved.IsNoChange) { skippedUpToDate++; } else { selected.Add(resolved); }
            }
        }
        return selected;
    }

    private void ApplyChecked()
    {
        var selected = CollectSelected(out var skippedUpToDate);
        if (selected.Count == 0)
        {
            MessageBox.Show(this, skippedUpToDate > 0 ? "Everything you picked already has that number - nothing to apply." : "Nothing is checked or assigned - nothing was applied.", "Import Cell Phone Numbers", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var overwrites = selected.Count(m => m.OverwritesDifferentNumber);
        var created = selected.Count(m => m.TargetKind == CellPhoneTargetKind.NewNoDeviceRecord);
        var prompt = $"Write phone numbers for {selected.Count} {(selected.Count == 1 ? "person" : "people")}?";
        if (overwrites > 0) { prompt += $"\r\n\r\n{overwrites} of them already have a different number, which will be replaced."; }
        if (created > 0) { prompt += $"\r\n{created} have no inventory record, so a 'No Device' record will be created for each."; }
        if (skippedUpToDate > 0) { prompt += $"\r\n{skippedUpToDate} you assigned already have that number and are skipped."; }
        if (MessageBox.Show(this, prompt, "Import Cell Phone Numbers", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        var names = new List<string>();
        foreach (var match in selected)
        {
            CellPhonePersonMatcher.Apply(match, _items);
            names.Add(PersonLabel(match.Person));
        }

        _saveAndRefresh();
        _log($"Cell phone import: updated {selected.Count} person/people from CSV ({overwrites} overwrote a different number, {created} new No Device record(s)): {string.Join(", ", names)}.");
        MessageBox.Show(this, $"Updated {selected.Count} {(selected.Count == 1 ? "person" : "people")}.", "Import Cell Phone Numbers", MessageBoxButtons.OK, MessageBoxIcon.Information);
        Close();
    }
}

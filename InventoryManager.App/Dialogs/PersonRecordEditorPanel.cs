using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.App.Dialogs;

public sealed class PersonRecordEditorPanel : UserControl
{
    private readonly ComboBox _choice = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(10, 5, 10, 0) };
    private ItemEditDialog? _editor;
    private int _selected = -1;
    private bool _switching;
    private Action<int>? _selectRecord;
    public void SelectRecord(int id) => _selectRecord?.Invoke(id);
    public bool HasUnsavedChanges => _editor?.HasUnsavedChanges == true;
    public event Action<InventoryItem>? RecordSaved;

    public PersonRecordEditorPanel(PersonSummary person, IReadOnlyList<InventoryItem> existingItems, IAdService ad,
        Func<InventoryItem, IReadOnlyDictionary<string, string>, Dictionary<string, string>, InventoryItem> save,
        Func<string,Task<LapsPasswordResult>>? readLaps=null)
    {
        Dock = DockStyle.Fill;
        var records = person.Records.Select(r => r.Clone()).ToList();
        if (records.Count == 0)
        {
            var personOnly = new InventoryItem { Status = InventorySchema.PeopleOnlyStatus, DeviceName = InventorySchema.NoDevicePlaceholder,
                FirstName = person.FirstName, LastName = person.LastName, Username = person.Username, Description = person.Ad?.Description ?? "" };
            personOnly["CellPhone"] = person.CellPhone; personOnly["DeviceModel"] = person.CellPhoneModel;
            records.Add(personOnly);
        }
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        top.Controls.Add(new Label { Text = "Linked record:", AutoSize = true, Padding = new Padding(0, 5, 0, 0) });
        top.Controls.Add(_choice);
        foreach (var record in records) _choice.Items.Add($"{record.DeviceName} — {record.Status}");
        _choice.SelectedIndexChanged += (_, _) =>
        {
            if (_switching) return;
            if (HasUnsavedChanges && MessageBox.Show(this, "Discard unsaved changes to this record?", "Unsaved changes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                _switching = true; _choice.SelectedIndex = _selected; _switching = false; return;
            }
            _selected = _choice.SelectedIndex;
            _editor?.Dispose(); _content.Controls.Clear();
            var record = records[_selected];
            var baseline = InventorySchema.FieldDefs.ToDictionary(f => f.Key, f => record[f.Key]);
            var editor = new ItemEditDialog("Edit person record", baseline, existingItems, ad, embedded: true, readLaps:readLaps)
            {
                TopLevel = false, FormBorderStyle = FormBorderStyle.None, Location = Point.Empty,
            };
            _editor = editor;
            editor.SaveRequested += values =>
            {
                try
                {
                    var saved = save(record, baseline, values);
                    records[_selected] = saved.Clone(); record = records[_selected];
                    baseline = InventorySchema.FieldDefs.ToDictionary(f => f.Key, f => record[f.Key]);
                    editor.MarkSaved();
                    _status.ForeColor = Color.DarkGreen;
                    _status.Text = "Changes saved.";
                    RecordSaved?.Invoke(saved);
                }
                catch (Exception ex) { _status.ForeColor = Color.DarkRed; _status.Text = ex.Message; }
            };
            _content.Controls.Add(editor); editor.Show(); _status.Text = "Edit the selected inventory record, then choose Save changes.";
        };
        Controls.Add(_content); Controls.Add(_status); Controls.Add(top);
        _selectRecord = id => { var index = records.FindIndex(r => r.Id == id); if (index >= 0) _choice.SelectedIndex = index; };
        _choice.SelectedIndex = 0;
    }
}

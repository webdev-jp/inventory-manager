using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// Direct port of the PowerShell build's Show-ItemDialog: builds its fields from
/// InventorySchema.VisibleFieldDefs (two-column layout, same row height/spacing) instead of
/// hardcoding a form per field, so adding a field to the schema is the only change needed.
/// <para>When given an <see cref="IAdService"/>, the Username fills itself in from Active Directory
/// as soon as the name is typed (see <see cref="AutoMatch"/>), with a Change... button to pick a
/// different person - so the right-click Match User is no longer needed for a record being
/// entered or edited here.</para>
/// </summary>
public sealed class ItemEditDialog : Form
{
    private readonly Dictionary<string, Control> _controls = new();
    private readonly IReadOnlyList<InventoryItem> _existingItems;
    private readonly IAdService? _adService;
    private readonly Label _lblMatch = new() { AutoSize = false, Size = new Size(375, 34) };
    private readonly string _initialNameKey;
    private string _lastLookupKey = "";
    private Button? _btnChange;
    private readonly CheckBox _sharedGeneric = new() { Text = "Shared use", AutoSize = true };
    private bool IsSharedGeneric => _sharedGeneric.Checked;
    private readonly bool _embedded;
    private readonly bool _assignmentReadOnly;
    private Dictionary<string, string> _savedValues = new();
    public event Action<Dictionary<string, string>>? SaveRequested;
    public bool HasUnsavedChanges => ReadValues().Any(p => !_savedValues.TryGetValue(p.Key, out var old) || old != p.Value);
    public void MarkSaved() => _savedValues = ReadValues();

    public Dictionary<string, string>? Result { get; private set; }

    public ItemEditDialog(string title, IReadOnlyDictionary<string, string>? values, IReadOnlyList<InventoryItem> existingItems, IAdService? adService = null, bool embedded = false, Func<string,Task<LapsPasswordResult>>? readLaps = null)
    {
        _embedded = embedded;
        _assignmentReadOnly = values is not null;
        _existingItems = existingItems;
        _adService = adService;
        string Initial(string key) => values is not null && values.TryGetValue(key, out var v) ? v : "";
        _initialNameKey = NameKey(Initial("LastName"), Initial("FirstName"));

        Icon = AppIcon.Shared;
        Text = title;
        Size = new Size(760, 440);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        var fields = InventorySchema.VisibleFieldDefs;
        var half = (int)Math.Ceiling(fields.Count / 2.0);
        const int rowHeight = 35;
        const int startY = 15;

        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            int labelX, ctrlX, ctrlW, row;
            if (i < half)
            {
                labelX = 15; ctrlX = 135; ctrlW = field.Key == "LastName" ? 125 : 160; row = i;
            }
            else
            {
                labelX = 370; ctrlX = 490; ctrlW = 160; row = i - half;
            }
            var y = startY + (row * rowHeight);

            var label = new Label
            {
                Text = $"{field.Label}:",
                Location = new Point(labelX, y),
                Size = new Size(115, 20),
            };
            Controls.Add(label);

            var currentValue = values is not null && values.TryGetValue(field.Key, out var existing)
                ? existing
                : InventorySchema.GetFieldDefault(field);

            Control control = field.Type switch
            {
                FieldType.Dropdown => BuildDropdown(field, currentValue, ctrlX, y, ctrlW),
                FieldType.DynamicDropdown => BuildDynamicDropdown(field, currentValue, ctrlX, y, ctrlW),
                _ => BuildTextBox(field, currentValue, ctrlX, y, ctrlW),
            };
            Controls.Add(control);
            _controls[field.Key] = control;
            if (_assignmentReadOnly && field.Key is "FirstName" or "LastName")
            {
                var nameBox = (TextBox)control;
                nameBox.ReadOnly = true; nameBox.TabStop = false;
                nameBox.BackColor = SystemColors.Control;
            }
        }

        var btnY = startY + (half * rowHeight) + (adService is null ? 15 : 55);
        if(readLaps is not null)
        {
            AddLapsPanel(btnY,readLaps,values is not null);
            btnY+=70;
        }
        ClientSize = new Size(760, btnY + 55);
        var btnOk = new Button { Text = "OK", Location = new Point(545, btnY), Size = new Size(90, 28), DialogResult = DialogResult.OK };
        var btnCancel = new Button { Text = "Cancel", Location = new Point(645, btnY), Size = new Size(90, 28), DialogResult = DialogResult.Cancel };
        if (embedded)
        {
            btnOk.Text = "Save changes"; btnOk.Size = new Size(120, 28);
            btnOk.DialogResult = DialogResult.None; btnCancel.Visible = false;
        }
        btnOk.Click += (_, _) => OnOk();
        Controls.Add(btnOk);
        Controls.Add(btnCancel);
        AcceptButton = btnOk;
        CancelButton = btnCancel;

        _sharedGeneric.Location = new Point(Box("LastName").Right + 8, Box("LastName").Top);
        _sharedGeneric.Checked = Initial("DeviceUse") == "Shared / generic";
        Controls.Add(_sharedGeneric);
        if (adService is not null)
        {
            SetUpAutoMatch();
        }
        _sharedGeneric.CheckedChanged += (_, _) =>
        {
            _lastLookupKey = "";
            UpdateDeviceUse();
            if (!IsSharedGeneric) AutoMatch();
        };
        UpdateDeviceUse();
        MarkSaved();
    }

    private void AddLapsPanel(int y,Func<string,Task<LapsPasswordResult>> readLaps,bool loadOnOpen)
    {
        var password=new TextBox{Location=new Point(135,y),Width=260,ReadOnly=true,UseSystemPasswordChar=true,ShortcutsEnabled=false,Font=new Font("Consolas",10F)};
        var load=new Button{Text="Load LAPS",Location=new Point(410,y-2),Size=new Size(95,26)};
        var show=new CheckBox{Text="Show password",Location=new Point(515,y+2),AutoSize=true};
        var status=new Label{Location=new Point(135,y+29),Size=new Size(600,32),Text="Read-only from AD; not saved with the record."};
        Controls.Add(new Label{Text="LAPS password:",Location=new Point(15,y+3),AutoSize=true});
        Controls.Add(password);Controls.Add(load);Controls.Add(show);Controls.Add(status);
        var request=0;
        void Clear(){request++;password.Clear();show.Checked=false;status.Text="Read-only from AD; not saved with the record.";}
        Box("DeviceName").TextChanged+=(_,_)=>Clear();
        if(_controls["Domain"] is ComboBox domain)domain.TextChanged+=(_,_)=>Clear();
        show.CheckedChanged+=(_,_)=>password.UseSystemPasswordChar=!show.Checked;
        async Task Load()
        {
            var device=Box("DeviceName").Text.Trim();
            if(InventorySchema.IsNoDevice(device)||string.IsNullOrWhiteSpace(device)){status.Text="Select a device with an AD computer account.";return;}
            if(_controls["Domain"].Text=="Off-Domain"){status.Text="LAPS lookup requires an AD computer account.";return;}
            Clear();var current=++request;load.Enabled=false;status.Text="Loading LAPS from AD…";
            try
            {
                var result=await Task.Run(()=>readLaps(device));
                if(IsDisposed||current!=request)return;
                password.Text=result.Password;
                status.Text=(result.Account.Length>0?"Local account: "+result.Account+". ":"")+"Read-only; not stored in inventory or tickets.";
            }
            catch(Exception ex){if(!IsDisposed&&current==request)status.Text=ex.Message;}
            finally{if(!IsDisposed)load.Enabled=true;}
        }
        load.Click+=async(_,_)=>await Load();
        if(loadOnOpen)Shown+=async(_,_)=>await Load();
        FormClosed+=(_,_)=>Clear();
        Disposed+=(_,_)=>{request++;password.Clear();};
    }

    private void UpdateDeviceUse()
    {
        if (_btnChange is not null) _btnChange.Enabled = !IsSharedGeneric && !_assignmentReadOnly;
        if (IsSharedGeneric)
        {
            Box("Username").Clear();
            SetStatus("Shared use: no linked username or automatic user matching.", warn: false);
        }
    }

    private static string NameKey(string lastName, string firstName) =>
        $"{lastName.Trim()}|{firstName.Trim()}".ToLowerInvariant();

    private TextBox Box(string key) => (TextBox)_controls[key];

    private void SetUpAutoMatch()
    {
        var username = Box("Username");
        _lblMatch.Location = new Point(370, username.Bottom + 4);
        Controls.Add(_lblMatch);

        var btnChange = new Button
        {
            Text = "Change...",
            Location = new Point(username.Right + 5, username.Top - 2),
            Size = new Size(90, 24),
        };
        _btnChange = btnChange;
        btnChange.Click += (_, _) => OnChangeClicked();
        Controls.Add(btnChange);

        // Leave (not TextChanged): look up once the person has finished typing a name, not on
        // every keystroke.
        Box("LastName").Leave += (_, _) => AutoMatch();
        Box("FirstName").Leave += (_, _) => AutoMatch();
        Shown += (_, _) => AutoMatch();
    }

    private void SetStatus(string text, bool warn)
    {
        _lblMatch.Text = text;
        _lblMatch.ForeColor = warn ? Color.FromArgb(160, 80, 0) : Color.FromArgb(27, 94, 32);
    }

    /// <summary>Looks the typed name up in AD and, when exactly one person clearly fits, fills in the
    /// Username (and tidies the name to AD's spelling). An unsure match is only described, never
    /// applied, and an existing link is left alone unless the name was actually changed. Cheap to
    /// call repeatedly: it does nothing unless the name differs from the last lookup.</summary>
    private void AutoMatch()
    {
        if (_assignmentReadOnly)
        {
            SetStatus("Use Transfer device or Transfer user to change the assigned person.", warn: false);
            return;
        }
        if (IsSharedGeneric)
        {
            UpdateDeviceUse();
            return;
        }
        if (_adService is null)
        {
            return;
        }
        var lastName = Box("LastName").Text.Trim();
        var firstName = Box("FirstName").Text.Trim();
        var key = NameKey(lastName, firstName);
        if (key == _lastLookupKey)
        {
            return;
        }
        _lastLookupKey = key;

        var current = Box("Username").Text.Trim();
        var keep = current.Length > 0 ? $" Still linked to {current}." : "";
        if (lastName.Length == 0)
        {
            SetStatus(current.Length > 0 ? $"Linked to AD user {current}." : "Enter a last name to match this record to an AD user.", warn: current.Length == 0);
            return;
        }
        if (current.Length > 0 && key == _initialNameKey)
        {
            SetStatus($"Linked to AD user {current}.", warn: false);
            return;
        }

        IReadOnlyList<AdUserSummary> candidates;
        Cursor = Cursors.WaitCursor;
        try
        {
            candidates = _adService.SearchUsersByExactSurname(lastName);
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't check Active Directory: {ex.Message}{keep}", warn: true);
            return;
        }
        finally
        {
            Cursor = Cursors.Default;
        }

        var result = AdUserAutoMatcher.Match(candidates, firstName);
        switch (result.Outcome)
        {
            case AutoMatchOutcome.Matched:
                ApplyUser(result.User!, "Matched to");
                break;
            case AutoMatchOutcome.PossibleOnly:
                SetStatus($"Only {result.User!.GivenName} {result.User.Surname} ({result.User.SamAccountName}) has that last name, but the first name differs.{keep} Click Change... to use them or pick someone else.", warn: true);
                break;
            case AutoMatchOutcome.Several:
                SetStatus($"{result.CandidateCount} AD users could match.{keep} Click Change... to choose.", warn: true);
                break;
            default:
                SetStatus($"No AD user has the last name '{lastName}'.{keep} Click Change... to search.", warn: true);
                break;
        }
    }

    private void ApplyUser(AdUserSummary user, string how)
    {
        Box("Username").Text = user.SamAccountName;
        Box("FirstName").Text = user.GivenName;
        Box("LastName").Text = user.Surname;
        // The names now equal AD's - don't look the same person up again on the next Leave.
        _lastLookupKey = NameKey(user.Surname, user.GivenName);
        SetStatus($"{how} {user.GivenName} {user.Surname} ({user.SamAccountName}).", warn: false);
    }

    private void OnChangeClicked()
    {
        if (_adService is null || IsSharedGeneric)
        {
            return;
        }
        var lastName = Box("LastName").Text.Trim();
        var firstName = Box("FirstName").Text.Trim();
        var term = lastName.Length > 0 ? lastName : firstName;
        using var dialog = new AdUserSelectDialog(_adService, term, $"{firstName} {lastName}".Trim());
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Result is { } picked)
        {
            ApplyUser(picked, "Matched to");
        }
    }

    private ComboBox BuildDropdown(FieldDefinition field, string currentValue, int x, int y, int width)
    {
        var combo = new ComboBox
        {
            Location = new Point(x, y - 3),
            Size = new Size(width, 20),
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        combo.Items.AddRange(field.Options);
        combo.SelectedItem = combo.Items.Contains(currentValue) ? currentValue : field.Default;
        return combo;
    }

    private ComboBox BuildDynamicDropdown(FieldDefinition field, string currentValue, int x, int y, int width)
    {
        // Editable combo (DropDown, not DropDownList) - pick a value already used elsewhere in
        // the inventory, or just type a new one if this is genuinely a new value. Read back via
        // .Text, same as a plain textbox.
        var combo = new ComboBox
        {
            Location = new Point(x, y - 3),
            Size = new Size(width, 20),
            DropDownStyle = ComboBoxStyle.DropDown,
        };
        combo.Items.AddRange(InventorySchema.GetDistinctFieldValues(_existingItems, field.Key).ToArray());
        combo.Text = currentValue;
        return combo;
    }

    private static TextBox BuildTextBox(FieldDefinition field, string currentValue, int x, int y, int width)
    {
        var textBox = new TextBox
        {
            Location = new Point(x, y - 3),
            Size = new Size(width, 20),
            Text = currentValue,
        };
        if (field.ReadOnly)
        {
            textBox.ReadOnly = true;
            textBox.TabStop = false;
            textBox.BackColor = SystemColors.Control;
        }
        return textBox;
    }

    private void OnOk()
    {
        if (IsSharedGeneric && InventorySchema.IsNoDevice(Box("DeviceName").Text))
        {
            MessageBox.Show(this, "Enter a device name before marking it shared / generic.", "Device required", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.None;
            return;
        }
        // Pressing Enter in a name box (or clicking OK straight away) doesn't always fire Leave
        // first - make sure the name that's about to be saved has been matched.
        AutoMatch();
        var result = ReadValues();
        Result = result;
        if (_embedded) SaveRequested?.Invoke(result);
    }

    private Dictionary<string, string> ReadValues()
    {
        var result = new Dictionary<string, string>();
        foreach (var field in InventorySchema.VisibleFieldDefs)
        {
            var control = _controls[field.Key];
            result[field.Key] = control switch
            {
                ComboBox { DropDownStyle: ComboBoxStyle.DropDownList } combo => $"{combo.SelectedItem}",
                ComboBox combo => combo.Text.Trim(),
                TextBox textBox => textBox.Text.Trim(),
                _ => "",
            };
        }
        result["DeviceUse"] = IsSharedGeneric ? "Shared / generic" : "Assigned user";
        return result;
    }
}



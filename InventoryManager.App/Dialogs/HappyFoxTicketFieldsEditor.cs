using System.Globalization;
using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class HappyFoxTicketFieldsEditor : FlowLayoutPanel
{
    private readonly Dictionary<int, (Panel Row, Control Input)> _editors = [];
    private IReadOnlyList<HappyFoxTicketField> _fields = [];
    private IReadOnlyList<HappyFoxTicketField> _active = [];
    private readonly ToolTip _toolTips = new();
    private bool _requireClosure;

    public HappyFoxTicketFieldsEditor()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        FlowDirection = FlowDirection.LeftToRight;
        WrapContents = true;
        Padding = new Padding(1, 2, 1, 0);
        ClientSizeChanged += (_, _) => ResizeFields();
    }

    public void AddSelector(string label, ComboBox input)
    {
        input.DropDownWidth = 350;
        Controls.Add(MakeRow(label, input));
        ResizeFields();
    }

    public void SetFields(IReadOnlyList<HappyFoxTicketField> fields, string previousValues = "")
    {
        var saved = previousValues.Length == 0 ? new Dictionary<int, JsonElement>()
            : JsonSerializer.Deserialize<Dictionary<int, JsonElement>>(previousValues) ?? [];
        SuspendLayout();
        try
        {
            foreach (var (row, _) in _editors.Values) row.Dispose();
            _editors.Clear();
            _fields = fields;
            foreach (var field in fields)
            {
                var label = Caption(field);
                var input = CreateInput(field, saved.GetValueOrDefault(field.Id));
                if (input is ComboBox choice)
                {
                    choice.DropDownWidth = 420;
                    choice.SelectedIndexChanged += (_, _) => RefreshFields();
                }
                if (input is ListBox multi) multi.SelectedIndexChanged += (_, _) => RefreshFields();
                var row = MakeRow(label, input);
                _editors.Add(field.Id, (row, input));
                Controls.Add(row);
            }
            ResizeFields();
            RefreshFields();
        }
        finally { ResumeLayout(); }
    }

    public void RequireClosureFields(bool required)
    {
        _requireClosure = required;
        foreach (var field in _fields)
        {
            var (row, input) = _editors[field.Id];
            var caption = Caption(field);
            var label = row.Controls.OfType<Label>().Single();
            label.Text = input.AccessibleName = caption;
            _toolTips.SetToolTip(label, caption);
        }
    }

    private string Caption(HappyFoxTicketField field) => field.Name + (IsRequired(field) ? " *" : "");

    private bool IsRequired(HappyFoxTicketField field) => field.Required || _requireClosure && field.RequiredOnClose;

    public bool TryReadValues(out string valuesJson, out string error)
    {
        var values = new Dictionary<int, object>();
        foreach (var field in _active)
        {
            var input = _editors[field.Id].Input;
            try
            {
                var value = ReadValue(field, input);
                if (value is not null) values.Add(field.Id, value);
                else if (IsRequired(field)) throw new InvalidOperationException($"Enter a value for {field.Name}.");
            }
            catch (InvalidOperationException ex)
            {
                ScrollControlIntoView(input);
                input.Focus();
                valuesJson = "";
                error = ex.Message;
                return false;
            }
        }
        valuesJson = JsonSerializer.Serialize(values);
        error = "";
        return true;
    }

    private Panel MakeRow(string caption, Control input)
    {
        var label = new Label { Text = caption, Dock = DockStyle.Top, Height = 19, AutoEllipsis = true };
        input.AccessibleName = caption;
        if (input is ListBox multi) multi.Height = 70;
        input.Dock = DockStyle.Bottom;
        var row = new Panel { Height = input.Height + label.Height + 2, Margin = new Padding(0, 0, 10, 5) };
        row.Controls.Add(input);
        row.Controls.Add(label);
        _toolTips.SetToolTip(label, caption);
        return row;
    }

    private void ResizeFields()
    {
        var width = Math.Max(80, (ClientSize.Width - Padding.Horizontal - SystemInformation.VerticalScrollBarWidth) / 2);
        SuspendLayout();
        try
        {
            foreach (Control row in Controls) row.Width = width - row.Margin.Horizontal;
        }
        finally { ResumeLayout(); }
    }

    private void RefreshFields()
    {
        _active = HappyFoxFieldVisibility.Active(_fields, id => SelectedChoices(_editors[id].Input));
        var visible = _active.Select(field => field.Id).ToHashSet();
        SuspendLayout();
        try
        {
            foreach (var (id, editor) in _editors) editor.Row.Visible = visible.Contains(id);
        }
        finally { ResumeLayout(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _toolTips.Dispose();
        base.Dispose(disposing);
    }

    private static Control CreateInput(HappyFoxTicketField field, JsonElement saved)
    {
        if (field.Type == "choice")
        {
            var list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(HappyFoxFieldChoice.Name) };
            list.Items.Add(new HappyFoxFieldChoice(0, ""));
            list.Items.AddRange(field.Choices.Cast<object>().ToArray());
            var id = saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var prior) ? prior : 0;
            list.SelectedItem = field.Choices.FirstOrDefault(choice => choice.Id == id) ?? list.Items[0];
            return list;
        }
        if (field.Type == "multiple_choice")
        {
            var list = new ListBox { SelectionMode = SelectionMode.MultiSimple, Height = 96, IntegralHeight = false,
                DisplayMember = nameof(HappyFoxFieldChoice.Name) };
            list.Items.AddRange(field.Choices.Cast<object>().ToArray());
            var ids = saved.ValueKind == JsonValueKind.Array
                ? saved.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Number).Select(value => value.GetInt32()).ToHashSet()
                : new HashSet<int>();
            for (var i = 0; i < field.Choices.Count; i++)
                if (ids.Contains(field.Choices[i].Id)) list.SetSelected(i, true);
            return list;
        }
        return new TextBox { Text = saved.ValueKind == JsonValueKind.String ? saved.GetString() ?? ""
            : saved.ValueKind == JsonValueKind.Number ? saved.GetRawText() : "", MaxLength = 4000 };
    }

    private static IEnumerable<int> SelectedChoices(Control input) => input switch
    {
        ComboBox { SelectedItem: HappyFoxFieldChoice { Id: > 0 } choice } => [choice.Id],
        ListBox list => list.SelectedItems.OfType<HappyFoxFieldChoice>().Select(choice => choice.Id),
        _ => []
    };

    private static object? ReadValue(HappyFoxTicketField field, Control input)
    {
        var ids = SelectedChoices(input).ToArray();
        if (field.Type == "choice") return ids.Length > 0 ? ids[0] : null;
        if (field.Type == "multiple_choice") return ids.Length > 0 ? ids : null;
        var value = input.Text.Trim();
        if (value.Length == 0) return null;
        if (field.Type == "number")
            return decimal.TryParse(value, NumberStyles.Number, CultureInfo.CurrentCulture, out var number) ? number
                : throw new InvalidOperationException($"Enter a number for {field.Name}.");
        if (field.Type == "date")
            return DateOnly.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date)
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : throw new InvalidOperationException($"Enter a date for {field.Name}.");
        return value;
    }
}

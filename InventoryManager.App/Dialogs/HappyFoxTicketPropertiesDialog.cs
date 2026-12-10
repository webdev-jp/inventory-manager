using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class HappyFoxTicketPropertiesDialog : Form
{
    private sealed record Choice(int? Id, string Name);

    private readonly ComboBox _assignee = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, DisplayMember = nameof(Choice.Name) };
    private readonly ComboBox _status = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, DisplayMember = nameof(Choice.Name) };

    public int? AssigneeId => ((Choice)_assignee.SelectedItem!).Id;
    public int StatusId => ((Choice)_status.SelectedItem!).Id!.Value;

    public HappyFoxTicketPropertiesDialog(HappyFoxTicketProperties properties)
    {
        Text = $"Edit assignee and status — {properties.Ticket.Number}";
        Icon = AppIcon.Shared;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(460, 170);

        _assignee.Items.Add(new Choice(null, "Unassigned"));
        _assignee.Items.AddRange(properties.Assignees.Select(agent => new Choice(agent.Id, agent.Name)).ToArray());
        _status.Items.AddRange(properties.Statuses.Select(status => new Choice(status.Id, status.Name)).ToArray());
        SelectCurrent(_assignee, properties.AssigneeId, properties.Ticket.Assignee);
        SelectCurrent(_status, properties.StatusId, properties.Ticket.Status);

        var save = new Button { Text = "Save", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        void UpdateSave() => save.Enabled = AssigneeId != properties.AssigneeId || StatusId != properties.StatusId;
        _assignee.SelectedIndexChanged += (_, _) => UpdateSave();
        _status.SelectedIndexChanged += (_, _) => UpdateSave();

        var layout = new TableLayoutPanel { ColumnCount = 2, RowCount = 4, Padding = new Padding(12), Dock = DockStyle.Fill };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var row = 0; row < 3; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var category = new Label { Text = properties.Ticket.Category, AutoSize = true, Margin = new Padding(3, 3, 3, 9) };
        layout.Controls.Add(category, 0, 0);
        layout.SetColumnSpan(category, 2);
        layout.Controls.Add(new Label { Text = "Assignee", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        layout.Controls.Add(_assignee, 1, 1);
        layout.Controls.Add(new Label { Text = "Status", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        layout.Controls.Add(_status, 1, 2);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Padding = new Padding(0, 5, 0, 0) };
        buttons.Controls.AddRange([cancel, save]);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
    }

    private static void SelectCurrent(ComboBox field, int? id, string name)
    {
        var current = field.Items.Cast<Choice>().FirstOrDefault(choice => choice.Id == id);
        if (current is null)
        {
            current = new(id, string.IsNullOrWhiteSpace(name) ? "Current value" : name);
            field.Items.Insert(0, current);
        }
        field.SelectedItem = current;
    }
}

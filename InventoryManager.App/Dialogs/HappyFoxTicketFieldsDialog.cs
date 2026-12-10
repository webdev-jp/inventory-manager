using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class HappyFoxTicketFieldsDialog : Form
{
    public string ValuesJson { get; private set; } = "";

    public HappyFoxTicketFieldsDialog(IReadOnlyList<HappyFoxTicketField> fields, string previousValues = "")
    {
        Text = "HappyFox ticket fields";
        Icon = AppIcon.Shared;
        ClientSize = new Size(630, 380);
        MinimumSize = new Size(525, 295);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        Padding = new Padding(12);

        var editor = new HappyFoxTicketFieldsEditor();
        editor.SetFields(fields, previousValues);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var done = new Button { Text = "Continue", AutoSize = true };
        buttons.Controls.AddRange([cancel, done]);
        Controls.Add(editor);
        Controls.Add(buttons);
        CancelButton = cancel;

        done.Click += (_, _) =>
        {
            if (!editor.TryReadValues(out var values, out var error))
            {
                MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ValuesJson = values;
            DialogResult = DialogResult.OK;
            Close();
        };
    }
}

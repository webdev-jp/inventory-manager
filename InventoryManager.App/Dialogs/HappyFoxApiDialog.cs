using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public sealed class HappyFoxApiDialog : Form
{
    public HappyFoxApiDialog(HappyFoxApiCredentialStore store)
    {
        Text = "HappyFox API";
        Icon = AppIcon.Shared;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(515, 265);

        var key = new TextBox { Width = 470, UseSystemPasswordChar = true };
        var auth = new TextBox { Width = 470, UseSystemPasswordChar = true };
        HappyFoxApiCredentials? saved = null;
        var unreadable = false;
        try { saved = store.Load(); }
        catch { unreadable = true; }
        var enabled = saved is not null || unreadable;
        var status = new Label { Width = 475, Height = 40, Text = saved is not null
            ? "HappyFox API is connected. Leave both credential fields blank to keep the saved key."
            : "Connect HappyFox to create tickets, send replies, and close tickets." };
        var save = new Button { Text = "Test and enable", AutoSize = true };
        var disable = new Button { Text = "Disconnect API", AutoSize = true, Enabled = enabled };
        var close = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Width = 475, Height = 42, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([close, disable, save]);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), FlowDirection = FlowDirection.TopDown, WrapContents = false };
        panel.Controls.AddRange([status, new Label { Text = "API key", AutoSize = true }, key,
            new Label { Text = "Auth code", AutoSize = true }, auth, buttons]);
        Controls.Add(panel);
        AcceptButton = save;
        CancelButton = close;

        var testing = false;
        FormClosing += (_, e) => { if (testing && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        save.Click += async (_, _) =>
        {
            var credentials = saved is not null && string.IsNullOrWhiteSpace(key.Text) && string.IsNullOrWhiteSpace(auth.Text)
                ? saved
                : new HappyFoxApiCredentials(key.Text.Trim(), auth.Text.Trim());
            testing = true;
            save.Enabled = disable.Enabled = close.Enabled = key.Enabled = auth.Enabled = false;
            status.Text = "Testing read access to HappyFox…";
            try
            {
                await HappyFoxTicketApi.ValidateAsync(credentials);
                if (IsDisposed) return;
                store.Enable(credentials);
                testing = false;
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    status.Text = "Connection test failed.";
                    MessageBox.Show(this, ex.Message, "HappyFox API", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                testing = false;
                if (!IsDisposed)
                {
                    save.Enabled = close.Enabled = key.Enabled = auth.Enabled = true;
                    disable.Enabled = enabled;
                }
            }
        };
        disable.Click += (_, _) =>
        {
            try { store.Disable(); DialogResult = DialogResult.OK; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "HappyFox API", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
    }
}

using InventoryManager.Core.Ad;

namespace InventoryManager.App.Dialogs;

public sealed class UnlockAdAccountDialog : Form
{
    private readonly AccountUnlockService _service;
    private readonly string _domain, _logFolder;
    private readonly TextBox _ticket = new();
    private readonly TextBox _command = new() { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Label _account = new() { AutoSize = false };
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control, ScrollBars = ScrollBars.Vertical };
    private readonly Button _unlock = new() { Text = "Unlock account", Enabled = false };
    private readonly Button _copy = new() { Text = "Copy PowerShell command", Enabled = false };
    private readonly Button _close = new() { Text = "Close", DialogResult = DialogResult.Cancel };
    private PasswordResetTarget? _target;
    private bool _busy;
    public string? Outcome { get; private set; }

    public UnlockAdAccountDialog(AccountUnlockService service, string username, string domain, string logFolder)
    {
        _service = service; _domain = domain; _logFolder = logFolder;
        Text = "Unlock AD account"; Icon = AppIcon.Shared; ClientSize = new Size(620, 410);
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
        _account.SetBounds(15, 15, 590, 70); _account.Text = "Checking AD account...";
        var label = new Label { Text = "Ticket #:", AutoSize = true, Location = new Point(15, 100) };
        _ticket.SetBounds(130, 97, 475, 25);
        _status.SetBounds(15, 140, 590, 105);
        _status.Text = "Always sends the unlock, even if AD reports the account is already unlocked.\r\nPowerShell: copy and run in Windows PowerShell with the AD tools installed. It prompts for SU credentials and saves a shared log.";
        _command.SetBounds(15, 250, 590, 95); _command.Text = "Your PowerShell command will appear here. You can select it and press Ctrl+C.";
        _copy.SetBounds(15, 365, 225, 32); _unlock.SetBounds(345, 365, 150, 32); _close.SetBounds(505, 365, 100, 32);
        Controls.AddRange([_account, label, _ticket, _status, _command, _copy, _unlock, _close]); RequiredTicketField.Attach(_ticket); CancelButton = _close;
        Shown += async (_, _) =>
        {
            _busy = true;
            try
            {
                _target = await Task.Run(() => _service.Resolve(username));
                _account.Text = $"{_target.Name} ({_target.Username})\r\n{_target.DistinguishedName}";
                _unlock.Enabled = _copy.Enabled = true; _ticket.Focus();
            }
            catch (Exception ex) { _status.Text = ex.Message; }
            finally { _busy = false; }
        };
        _unlock.Click += async (_, _) => await PerformAsync(false);
        _copy.Click += async (_, _) => await PerformAsync(true);
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
    }

    private async Task PerformAsync(bool copy)
    {
        if (_busy || _target is null) return;
        if (!InventoryManager.App.Dialogs.RequiredTicketField.HasChoice(_ticket)) { _status.Text = "Enter a ticket number or select Create ticket."; return; }
        if (!copy && MessageBox.Show(this, $"Send an unlock for {_target.Name} ({_target.Username})?",
            "Confirm unlock", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var target = _target; var ticket = InventoryManager.App.Dialogs.RequiredTicketField.Read(_ticket);
        _busy = true; _copy.Enabled = _unlock.Enabled = _close.Enabled = _ticket.Enabled = false;
        _status.Text = copy ? "Preparing the PowerShell command..." : "Sending unlock and checking AD...";
        try
        {
            if (copy)
            {
                var command = await Task.Run(() => _service.PowerShellCommand(target, ticket, _domain, _logFolder));
                _command.Text = command;
                try
                {
                    Clipboard.SetDataObject(command, true, 5, 100);
                    _status.Text = "Command copied. Paste into PowerShell and press Enter. It opens a clean Windows PowerShell session, prompts for SU credentials and logs the result. Copying does not send an unlock.";
                    _status.ForeColor = SystemColors.ControlText;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    _command.Focus(); _command.SelectAll();
                    _status.Text = "Windows clipboard is busy. The command is selected below; press Ctrl+C, then paste it into PowerShell and press Enter.";
                    _status.ForeColor = Color.DarkOrange;
                }
            }
            else
            {
                var dc = await Task.Run(() => _service.Unlock(target, ticket));
                Outcome = $"Account unlock confirmed for '{target.Username}' on {dc}; ticket/reason: {ticket.Trim().Replace('\r', ' ').Replace('\n', ' ')}.";
                _status.Text = Outcome; _status.ForeColor = Color.DarkGreen;
            }
        }
        catch (Exception ex) { _status.Text = ex.Message; _status.ForeColor = Color.DarkRed; }
        finally { _busy = false; _copy.Enabled = _unlock.Enabled = _close.Enabled = _ticket.Enabled = true; }
    }
}

using InventoryManager.Core.Ad;

namespace InventoryManager.App.Dialogs;

public sealed class ResetAdPasswordDialog : Form
{
    private readonly PasswordResetService _service;
    private readonly string _username;
    private readonly Label _account = new() { AutoSize = false };
    private readonly TextBox _status = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None, BackColor = SystemColors.Control, TabStop = true,
    };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };
    private readonly TextBox _confirmation = new() { UseSystemPasswordChar = true };
    private readonly TextBox _ticket = new();
    private readonly CheckBox _mustChange = new() { Text = "User must change password at next logon", Checked = true, AutoSize = true };
    private readonly Button _reset = new() { Text = "Reset and unlock", Enabled = false };
    private readonly Button _close = new() { Text = "Close", DialogResult = DialogResult.Cancel };
    private PasswordResetTarget? _target;
    private bool _busy;
    public string? Outcome { get; private set; }

    public ResetAdPasswordDialog(PasswordResetService service, string username)
    {
        _service = service; _username = username;
        Text = "Reset AD password and unlock"; Icon = AppIcon.Shared;
        ClientSize = new Size(620, 440); FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
        _account.SetBounds(15, 15, 590, 75); _account.Text = "Checking linked AD account...";
        var passwordLabel = new Label { Text = "New password:", AutoSize = true, Location = new Point(15, 103) };
        var confirmLabel = new Label { Text = "Confirm password:", AutoSize = true, Location = new Point(15, 138) };
        var ticketLabel = new Label { Text = "Ticket #:", AutoSize = true, Location = new Point(15, 173) };
        _password.SetBounds(155, 100, 440, 25); _confirmation.SetBounds(155, 135, 440, 25); _ticket.SetBounds(155, 170, 440, 25);
        _mustChange.SetBounds(155, 205, 440, 25);
        var unlock = new Label { Text = "An unlock is always sent, even if AD reports the account is already unlocked.", AutoSize = true, Location = new Point(15, 240) };
        _status.SetBounds(15, 267, 590, 115); _status.Text = "AD enforces password history, length and complexity rules.";
        _reset.SetBounds(335, 395, 160, 30); _close.SetBounds(505, 395, 90, 30);
        Controls.AddRange([_account, passwordLabel, confirmLabel, ticketLabel, _password, _confirmation, _ticket, _mustChange, unlock, _status, _reset, _close]);
        RequiredTicketField.Attach(_ticket);
        _reset.Click += async (_, _) => await ResetAsync();
        Shown += async (_, _) =>
        {
            try
            {
                _target = await Task.Run(() => _service.Resolve(_username));
                if (IsDisposed) return;
                _account.Text = $"{_target.Name} ({_target.Username})\r\n{_target.DistinguishedName}";
                _mustChange.Checked = true;
                if (_target.PasswordNeverExpires) _status.Text = "Requiring a password change will also clear Password never expires in AD. AD password policy still applies.";
                _reset.Enabled = true; _password.Focus();
            }
            catch (Exception ex) { if (!IsDisposed) _status.Text = ex.Message; }
        };
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
        FormClosed += (_, _) => { _password.Clear(); _confirmation.Clear(); };
    }

    private async Task ResetAsync()
    {
        if (_busy || _target is null) return;
        if (string.IsNullOrWhiteSpace(_password.Text)) { _status.Text = "Enter a new password."; return; }
        if (_password.Text != _confirmation.Text) { _status.Text = "The passwords do not match."; return; }
        if (!InventoryManager.App.Dialogs.RequiredTicketField.HasChoice(_ticket)) { _status.Text = "Enter a ticket number or select Create ticket."; return; }
        var expirationNotice = _mustChange.Checked && _target.PasswordNeverExpires
            ? "\r\nPassword never expires will be cleared in AD." : "";
        if (MessageBox.Show(this, $"Reset the AD password and unlock {_target.Name} ({_target.Username})?\r\n\r\nUser must change password at next logon: {_mustChange.Checked}{expirationNotice}",
            "Confirm password reset", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var password = _password.Text; var confirmation = _confirmation.Text;
        var target = _target; var ticket = InventoryManager.App.Dialogs.RequiredTicketField.Read(_ticket); var mustChange = _mustChange.Checked;
        _busy = true; _reset.Enabled = _close.Enabled = false;
        _password.Enabled = _confirmation.Enabled = _ticket.Enabled = _mustChange.Enabled = false;
        _status.Text = "Resetting password and unlocking in AD. Please wait for the result...";
        try
        {
            var result = await Task.Run(() => _service.Reset(target, password, confirmation, mustChange, ticket));
            _password.Clear(); _confirmation.Clear();
            Outcome = $"AD password reset for '{target.Username}'. Unlock confirmed: {result.Unlocked}. Change at next sign-in applied: {result.MustChangeApplied}. {result.Warning}";
            _status.Text = result.Warning ?? "Password reset and account unlock confirmed in AD.";
            _status.ForeColor = result.Warning is null ? Color.DarkGreen : Color.DarkOrange;
            _target = null; // A partial success must not invite an accidental second password reset.
        }
        catch (Exception ex)
        {
            _password.Clear(); _confirmation.Clear();
            _status.Text = ex.Message; _status.ForeColor = Color.DarkRed;
            _password.Enabled = _confirmation.Enabled = _ticket.Enabled = true;
            _mustChange.Enabled = true;
            _reset.Enabled = true;
        }
        finally { password = confirmation = ""; _busy = false; _close.Enabled = true; }
    }
}

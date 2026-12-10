using System.Diagnostics;
using InventoryManager.Core.RemoteSupport;
using InventoryManager.Core.Security;

namespace InventoryManager.App.Dialogs;

public sealed class SplashtopAccountDialog : Form
{
    private readonly SplashtopAccountStore _store;
    private readonly ISecurityAudit _audit;
    private readonly string _actor;
    private readonly ComboBox _region = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _token = new() { UseSystemPasswordChar = true };
    private readonly Label _status = new() { AutoSize = false };
    private readonly Button _connect = new() { Text = "Connect / refresh" };
    private readonly Button _forget = new() { Text = "Forget connection" };
    private readonly Button _close = new() { Text = "Close", DialogResult = DialogResult.Cancel };
    private (string Region, string Token)? _saved;
    private bool _busy;
    public SplashtopCatalog? Catalog { get; private set; }

    public SplashtopAccountDialog(SplashtopAccountStore store, ISecurityAudit audit, string actor)
    {
        _store = store; _audit = audit; _actor = actor;
        Text = "Splashtop account"; Icon = AppIcon.Shared;
        ClientSize = new Size(620, 420); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
        var info = new Label { Text = "Connect once to find computers automatically. Create an API token in Splashtop: Account Settings > Web API Tokens, or Team Settings > Integration & API. Enable Basic User Info (users) and Computer Info (team_computers). API access requires a supported subscription.", Location = new Point(15, 15), Size = new Size(590, 85) };
        var regionLabel = new Label { Text = "Region:", Location = new Point(15, 115), AutoSize = true };
        _region.SetBounds(150, 112, 150, 25); _region.Items.AddRange(["US", "EU", "OC"]); _region.SelectedIndex = 0;
        var tokenLabel = new Label { Text = "API token:", Location = new Point(15, 155), AutoSize = true };
        _token.SetBounds(150, 152, 455, 25);
        var hint = new Label { Text = "Saved tokens are encrypted for this Windows account and Inventory Manager operator on this PC. Leave the token blank to reuse a saved connection. Your existing Splashtop app sign-in is used for remote sessions.", Location = new Point(15, 195), Size = new Size(590, 55) };
        _status.SetBounds(15, 260, 590, 90);
        var portal = new Button { Text = "Open Splashtop portal", Location = new Point(15, 370), Size = new Size(165, 32) };
        _forget.SetBounds(190, 370, 135, 32); _connect.SetBounds(335, 370, 150, 32); _close.SetBounds(495, 370, 110, 32);
        portal.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(_region.Text switch { "EU" => "https://my.splashtop.eu", "OC" => "https://my.splashtop.nr", _ => "https://my.splashtop.com" }) { UseShellExecute = true }); }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        _connect.Click += async (_, _) => await ConnectAsync();
        _forget.Click += async (_, _) =>
        {
            SetBusy(true);
            try
            {
                await Task.Run(_store.Clear); _saved = null; Catalog = null; _token.Clear();
                _status.Text = "Saved API connection removed from this PC. Splashtop's own sign-in is unchanged.";
                _audit.Record(SecurityEventType.SplashtopSettingsChanged, SecuritySeverity.Info, _actor, "API connection", "Removed saved API connection from this PC.");
            }
            catch (Exception ex) { _status.Text = ex.Message; }
            finally { SetBusy(false); }
        };
        Controls.AddRange([info, regionLabel, _region, tokenLabel, _token, hint, _status, portal, _forget, _connect, _close]); CancelButton = _close;
        Shown += async (_, _) =>
        {
            SetBusy(true);
            try { _saved = await Task.Run(_store.Load); _region.SelectedItem = _saved?.Region ?? "US"; _status.Text = _saved is null ? "Enter an API token to connect." : "A token is saved. Click Connect / refresh to reload computers."; }
            catch (Exception ex) { _status.Text = ex.Message; }
            finally { SetBusy(false); }
        };
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
        FormClosed += (_, _) => { _token.Clear(); _saved = null; };
    }

    private void SetBusy(bool busy)
    {
        _busy = busy; _region.Enabled = _token.Enabled = _connect.Enabled = _close.Enabled = !busy;
        _forget.Enabled = !busy; // Also permits clearing an unreadable saved token.
    }

    private async Task ConnectAsync()
    {
        if (_busy) return;
        var region = _region.Text; var secret = _token.Text.Trim();
        if (secret.Length == 0) secret = _saved?.Token ?? "";
        if (secret.Length == 0) { _status.Text = "Enter your Splashtop API token."; return; }
        SetBusy(true); _status.Text = "Connecting and loading computers...";
        try
        {
            var catalog = await MainForm.FetchSplashtopAsync(region, secret);
            await Task.Run(() => _store.Save(region, secret));
            _saved = (region, secret); _token.Clear(); Catalog = catalog;
            _status.ForeColor = Color.DarkGreen;
            _status.Text = $"Connected as {catalog.Account}. Loaded {catalog.Computers.Count} computers. Close this window and use Connect via Splashtop.";
            _audit.Record(SecurityEventType.SplashtopSettingsChanged, SecuritySeverity.Info, _actor, "API connection", $"Verified and saved encrypted {region} API connection for team {catalog.TeamId}; loaded {catalog.Computers.Count} computers. Token omitted.");
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.DarkRed; _status.Text = ex.Message;
            _audit.Record(SecurityEventType.SplashtopLaunchFailed, SecuritySeverity.Warning, _actor, "API connection", "Account connection failed: " + ex.Message);
        }
        finally { secret = ""; SetBusy(false); }
    }
}

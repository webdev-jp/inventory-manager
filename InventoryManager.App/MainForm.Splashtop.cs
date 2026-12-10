using System.Diagnostics;
using InventoryManager.Core;
using InventoryManager.Core.Models;
using InventoryManager.Core.Logging;
using InventoryManager.Core.RemoteSupport;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _splashtopBusy;

    private void SplashtopForPerson(bool configure)
    {
        if (configure) { ConfigureSplashtopAccount(); return; }
        if (SelectedPeoplePerson() is not { } person) return;
        // Remote support must never create a person record or change an assignment.
        var devices = _store.Items.Where(i => person.Records.Any(r => r.Id == i.Id)
            && !InventorySchema.IsNoDevice(i.DeviceName)).Select(i => i.Clone()).ToList();
        if (devices.Count == 0) { MessageBox.Show(this, "This person has no linked computer.", "Splashtop"); return; }
        if (devices.Count == 1) { _ = OpenSplashtopAsync(devices[0], configure); return; }
        using var picker = new Form { Text = "Choose computer for Splashtop", ClientSize = new Size(470, 250), StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var list = new ListBox { Dock = DockStyle.Fill, DisplayMember = nameof(InventoryItem.DeviceName) };
        list.Items.AddRange(devices.Cast<object>().ToArray());
        var choose = new Button { Text = "Choose computer", Dock = DockStyle.Bottom, Height = 35, DialogResult = DialogResult.OK };
        picker.Controls.Add(list); picker.Controls.Add(choose); picker.AcceptButton = choose;
        if (picker.ShowDialog(this) == DialogResult.OK && list.SelectedItem is InventoryItem selected)
            _ = OpenSplashtopAsync(selected, configure);
    }

    private SplashtopCatalog? _splashtopCatalog;
    private string _splashtopCatalogActor = "";
    private DateTime _splashtopCatalogUntil;

    private SplashtopAccountStore SplashtopAccountSettings() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManager", "Splashtop", "Api"), _suUsername);

    internal static async Task<SplashtopCatalog> FetchSplashtopAsync(string region, string token)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { return await new SplashtopApi(http).Load(region, token, timeout.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException("Splashtop lookup timed out. Check connectivity and try again."); }
        catch (HttpRequestException) { throw new InvalidOperationException("Could not reach Splashtop. Check your network and selected region."); }
    }

    private void ConfigureSplashtopAccount()
    {
        if (!OwnerToolsVisible) return;
        using var dialog = new InventoryManager.App.Dialogs.SplashtopAccountDialog(SplashtopAccountSettings(), _audit, _suUsername);
        dialog.ShowDialog(this);
        _splashtopCatalog = dialog.Catalog;
        _splashtopCatalogActor = _suUsername;
        _splashtopCatalogUntil = DateTime.UtcNow.AddMinutes(5);
        if (dialog.Catalog is { } catalog) Log($"Splashtop connected; loaded {catalog.Computers.Count} computers.");
    }

    private async Task OpenSplashtopAsync(InventoryItem selected, bool configure = false)
    {
        if (!OwnerToolsVisible) return;
        if (configure) { ConfigureSplashtopAccount(); return; }
        if (_splashtopBusy) return;
        _splashtopBusy = true;
        var device = selected.Clone(); var actor = _suUsername;
        try
        {
            if (InventorySchema.IsNoDevice(device.DeviceName)) throw new InvalidOperationException("Select a real computer.");
            var store = SplashtopAccountSettings(); var settings = await Task.Run(store.Load);
            if (settings is null)
            {
                ConfigureSplashtopAccount();
                settings = await Task.Run(store.Load);
            }
            if (settings is null) return;
            if (_splashtopCatalog is null || _splashtopCatalogActor != actor || DateTime.UtcNow >= _splashtopCatalogUntil)
            {
                Log($"Looking up '{device.DeviceName}' in Splashtop...");
                _splashtopCatalog = await FetchSplashtopAsync(settings.Value.Region, settings.Value.Token);
                _splashtopCatalogActor = actor; _splashtopCatalogUntil = DateTime.UtcNow.AddMinutes(5);
            }
            var matches = SplashtopApi.Matches(device.DeviceName, _splashtopCatalog.Computers);
            if (matches.Count == 0) throw new InvalidOperationException($"No Splashtop computer matches '{device.DeviceName}'. Check its hostname or Splashtop display name. Use File > Splashtop account > Connect / refresh after changes.");
            var target = matches.Count == 1 ? matches[0] : PickSplashtopMatch(device.DeviceName, matches);
            if (target is null) return;
            VerifySplashtopDevice(device);
            if (target.Online == false && MessageBox.Show(this, $"'{target.Name}' was offline when Splashtop last refreshed. Open the connection anyway?", "Splashtop", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;
            VerifySplashtopDevice(device);
            if (_suUsername != actor) throw new InvalidOperationException("The signed-in operator changed. Select the device again.");
            _audit.Record(SecurityEventType.SplashtopLaunchRequested, SecuritySeverity.Info, actor, device.DeviceName,
                $"Launching UUID {target.Uuid} from team {_splashtopCatalog.TeamId}; hostname {target.HostName}; using Splashtop Business's remembered sign-in. Session success is tracked by Splashtop.");
            Process.Start(new ProcessStartInfo(SplashtopApi.ConnectionUri(target.Uuid).AbsoluteUri) { UseShellExecute = true });
            Log($"Opened Splashtop for '{device.DeviceName}'. Connection status is shown in Splashtop.");
        }
        catch (Exception ex)
        {
            _audit.Record(SecurityEventType.SplashtopLaunchFailed, SecuritySeverity.Warning, actor, device.DeviceName, ex.Message);
            Log($"Splashtop for '{device.DeviceName}' failed: {ex.Message}", AppLogLevel.Warning);
            MessageBox.Show(this, ex.Message + "\r\n\r\nUse File > Splashtop account to reconnect. Direct connections require the installed Splashtop Business desktop app.", "Splashtop", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _splashtopBusy = false; }
    }

    private SplashtopComputer? PickSplashtopMatch(string name, IReadOnlyList<SplashtopComputer> matches)
    {
        using var picker = new Form { Text = $"Multiple Splashtop matches — {name}", ClientSize = new Size(650, 280), StartPosition = FormStartPosition.CenterParent };
        var list = new ListBox { Dock = DockStyle.Fill };
        foreach (var computer in matches) list.Items.Add($"{computer.Name} | Host: {computer.HostName} | {(computer.Online == true ? "Online" : computer.Online == false ? "Offline" : "Status unknown")} | ID: {computer.Id}");
        var choose = new Button { Text = "Connect to selected computer", Dock = DockStyle.Bottom, Height = 35, DialogResult = DialogResult.OK };
        picker.Controls.Add(list); picker.Controls.Add(choose); picker.AcceptButton = choose;
        return picker.ShowDialog(this) == DialogResult.OK && list.SelectedIndex >= 0 ? matches[list.SelectedIndex] : null;
    }
    private void VerifySplashtopDevice(InventoryItem device)
    {
        var current = _store.Items.SingleOrDefault(i => i.Id == device.Id);
        if (current is null || !current.DeviceName.Equals(device.DeviceName, StringComparison.OrdinalIgnoreCase)
            || !current["SerialNumber"].Equals(device["SerialNumber"], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The computer record changed. Refresh and choose the computer again.");
    }
}

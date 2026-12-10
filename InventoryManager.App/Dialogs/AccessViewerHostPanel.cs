using System.Diagnostics;

namespace InventoryManager.App.Dialogs;

/// <summary>Keeps the existing signed, isolated cloud viewer inside the person window.</summary>
public sealed class AccessViewerHostPanel : UserControl
{
    private readonly Panel _host = new() { Dock = DockStyle.Fill };
    private readonly Panel _viewport = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8), Text = "Cloud and mailbox access loads here when this tab is opened. Microsoft sign-in may open your browser." };
    private readonly Button _reload = new() { Dock = DockStyle.Bottom, Height = 30, Text = "Reload access viewer" };
    private readonly Action<Panel, Action<Process>> _launch;
    private Process? _process;
    private bool _started;
    private readonly DistributionMembershipBridge? _membership;
    public bool IsChangingMemberships => _membership?.IsChangingMemberships == true;
    public AccessViewerHostPanel(Action<Panel, Action<Process>> launch, DistributionMembershipBridge? membership = null)
    {
        _launch = launch; _membership = membership; _host.Tag = membership; Dock = DockStyle.Fill;
        _viewport.Controls.Add(_host);
        Controls.Add(_viewport); Controls.Add(_reload); Controls.Add(_status);
        _reload.Click += (_, _) =>
        {
            if (IsChangingMemberships) { _status.Text = "An update is running. Wait for its result before reloading."; return; }
            StopViewer(); _started = false; EnsureStarted();
        };
    }
    public void EnsureStarted()
    {
        if (_started || IsDisposed) return;
        _started = true;
        _membership?.Start();
        _launch(_host, process =>
        {
            _process = process;
            _membership?.BindProcess(process.Id);
            _status.Text = "Use the list's own scrollbars to see all rows and columns. Refresh / Look Up after changing AD groups.";
            process.Exited += (_, _) =>
            {
                _membership?.ProcessExited(process.Id);
                if (!IsDisposed && IsHandleCreated)
                    try { BeginInvoke((Action)(() => { if (!IsDisposed) _status.Text = "Access viewer closed. Choose Reload access viewer to open it again."; })); } catch (InvalidOperationException) { }
            };
        });
    }
    private void StopViewer()
    {
        // Stop only the owned PowerShell process, never the browser. Normal closes are blocked
        // during membership writes; a forced exit leaves the audit request marked uncertain.
        try { if (_process is { HasExited: false }) _process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        _process = null;
    }
    protected override void Dispose(bool disposing) { if (disposing) { StopViewer(); _membership?.Dispose(); } base.Dispose(disposing); }
}

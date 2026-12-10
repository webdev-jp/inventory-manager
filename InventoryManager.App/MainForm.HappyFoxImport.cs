using InventoryManager.Core.Logging;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _importingHappyFoxTickets;
    private System.Windows.Forms.Timer? _happyFoxImportTimer;
    private DateTimeOffset _nextHappyFoxApiScan;
    private string _happyFoxImportStatus = "Waiting to check Outlook";
    private string? _lastHappyFoxImportError;

    private HappyFoxApiCredentialStore HappyFoxCredentials()
    {
        if (!OwnerToolsVisible) throw new InvalidOperationException("HappyFox ticket tools are available to suexampleowner in full view.");
        return new(Path.ChangeExtension(LoanerEmailFolderPath(_suUsername), "happyfox-api.dpapi"));
    }

    private void InitializeHappyFoxImport(Button import, Button api)
    {
        if (!OwnerToolsVisible) return;
        var timer = _happyFoxImportTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        timer.Tick += async (_, _) => await ImportHappyFoxTicketsAsync(import, manualOutlook: false);
        Shown += async (_, _) =>
        {
            UpdateHappyFoxImportPolling();
            await ImportHappyFoxTicketsAsync(import, manualOutlook: false);
        };
        FormClosed += (_, _) => timer.Dispose();
        import.Click += async (_, _) => await ImportHappyFoxTicketsAsync(import, manualOutlook: true);
        api.Click += async (_, _) =>
        {
            if (!OwnerToolsVisible || _importingHappyFoxTickets) return;
            using var dialog = new Dialogs.HappyFoxApiDialog(HappyFoxCredentials());
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            _nextHappyFoxApiScan = DateTimeOffset.MinValue;
            await ImportHappyFoxTicketsAsync(import, manualOutlook: false);
        };
    }

    private void UpdateHappyFoxImportPolling()
    {
        if (_happyFoxImportTimer is not { } timer) return;
        timer.Enabled = OwnerToolsVisible;
    }

    private async Task ImportHappyFoxTicketsAsync(Button import, bool manualOutlook)
    {
        if (_importingHappyFoxTickets || !OwnerToolsVisible || IsDisposed) return;
        _importingHappyFoxTickets = true;
        import.Enabled = false;
        try
        {
            var credentials = manualOutlook ? null : await Task.Run(() => HappyFoxCredentials().Load());
            if (IsDisposed || !OwnerToolsVisible) return;
            var scannedAt = DateTimeOffset.UtcNow;
            if (credentials is not null && scannedAt < _nextHappyFoxApiScan) return;

            var edits = await Task.Run(() => TicketEdits().Load());
            var folder = credentials is null ? LoadLoanerEmailFolder(_suUsername) : null;
            var source = credentials is null ? "Outlook" : "HappyFox API";
            var sourceKey = credentials is not null ? "HappyFox API" : $"Outlook:{folder?.StoreId}:{folder?.EntryId}";
            var checkpoint = edits.ImportCheckpoints?.GetValueOrDefault(sourceKey) ?? default;
            var since = checkpoint == default ? scannedAt.AddDays(-30) : (checkpoint > scannedAt ? scannedAt : checkpoint).AddDays(-1);
            _happyFoxImportStatus = $"Checking {source} for tickets…";
            if (_tabs.SelectedTab == _ticketsTab) UpdateTicketsStatus();

            IReadOnlyList<ImportedHappyFoxTicket> tickets;
            if (credentials is null)
            {
                tickets = await HappyFoxTicketImport.ReadOutlookAsync(folder, edits.ImportedTickets, manualOutlook ? null : since);
            }
            else
            {
                _nextHappyFoxApiScan = scannedAt.AddMinutes(5);
                tickets = await Task.Run(() => HappyFoxTicketApi.ReadAsync(credentials, since));
            }

            if (IsDisposed || !OwnerToolsVisible) return;
            var count = await Task.Run(() => TicketEdits().ImportTickets(tickets, sourceKey, scannedAt));
            if (IsDisposed || !OwnerToolsVisible) return;
            _happyFoxImportStatus = $"{source} checked at {scannedAt.ToLocalTime():h:mm tt}";
            if (manualOutlook || count > 0) _happyFoxImportStatus += $"  •  {count} new ticket(s) imported";
            _lastHappyFoxImportError = null;
            if (_tabs.SelectedTab == _ticketsTab)
            {
                UpdateTicketsStatus();
                await RefreshTicketsTabAsync();
            }
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _happyFoxImportStatus = "Ticket import needs attention. " + ex.Message;
            if (_tabs.SelectedTab == _ticketsTab) UpdateTicketsStatus();
            if (_lastHappyFoxImportError != ex.Message) Log(_happyFoxImportStatus, AppLogLevel.Warning);
            _lastHappyFoxImportError = ex.Message;
            if (manualOutlook) MessageBox.Show(this, ex.Message, "Import from Outlook", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _importingHappyFoxTickets = false;
            if (!import.IsDisposed) import.Enabled = true;
        }
    }
}

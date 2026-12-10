using InventoryManager.Core.Models;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private void OpenRepairOrder(InventoryItem selected)
    {
        try
        {
            _store.Load();
            var current = _store.Items.Single(i => i.Id == selected.Id);
            if (current.Status != "Limbo"&&DeviceRepairs.History(current).Count==0) throw new InvalidOperationException("This device has no repair history. Refresh the inventory.");
            using var dialog = new Dialogs.RepairOrderDialog(current, async (expected, orderId, ticket, problem, repairs, note, entryId) => {
                using var requiredTicket = TicketRequirement.Begin(ticket);
                var saved = await Task.Run(() => {
                    var inventory = new InventoryManager.Core.Persistence.InventoryStore(_store.DataFilePath);
                    inventory.UpdateRepairOrder(expected, orderId, ticket, problem, repairs, note, _suUsername, entryId);
                    inventory.Load();
                    return inventory.Items.Single(i => i.Id == expected.Id).Clone();
                });
                _audit.Record(SecurityEventType.InventoryFieldChanged, SecuritySeverity.Info, _suUsername, saved.DeviceName,
                    "Repair order saved; note " + entryId + "; ticket " + ticket + ".");
                _store.Load();
                RefreshAllTabs();
                _ = ProcessTicketUpdatesAsync();
                return saved;
            }, async expected => {
                if(DeviceRepairs.Current(expected)?.Standalone==true)return await LinkStandaloneRepairTicketAsync(expected);
                await LinkRecordTicketAsync(expected);
                _store.Load();
                return _store.Items.Single(i => i.Id == expected.Id).Clone();
            }, OpenRepairTicketAsync, allowTicketLink: OwnerToolsVisible||DeviceRepairs.Current(current)?.Standalone==true);
            dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            Log("Could not open repair order: " + ex.Message, AppLogLevel.Warning);
            MessageBox.Show(this, ex.Message, "Repair order");
        }
    }

    private async Task OpenRepairTicketAsync(IWin32Window owner, string reference)
    {
        var url = AssetTicketEditsStore.StaffTicketUrl(reference) ?? throw new InvalidOperationException("Link the HappyFox ticket first.");
        if (OwnerToolsVisible)
        {
            var cases = await Task.Run(LoadTicketCases);
            if (owner is Control { IsDisposed: true }) return;
            var ticket = cases.FirstOrDefault(item => LoanerTicketMessage.SameTicket(item.HappyFoxTicket, reference));
            if (ticket is not null)
            {
                OpenTicketDetails(ticket, owner);
                return;
            }
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }
}

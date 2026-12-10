using InventoryManager.App.Dialogs;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Models;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _restoringDisabledDevices;

    private async void RestoreDisabledDevices()
    {
        const string title = "Enable & Move to Device Inventory";
        if (_restoringDisabledDevices) return;
        var selected = GetSelectedItems("DisabledDevices").Select(item => item.Clone()).ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select one or more disabled devices.", title);
            return;
        }

        _restoringDisabledDevices = true;
        try
        {
            using var dialog = new Form
            {
                Text = title, Icon = AppIcon.Shared, ClientSize = new Size(580, 216),
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false
            };
            var selection = selected.Length == 1 ? selected[0].DeviceName : $"{selected.Length} selected devices";
            var explanation = new Label
            {
                Text = $"Enable {selection} in AD and move the inventory record to Device Inventory. Existing assignments and shared-use settings are kept.",
                Location = new Point(12, 12), Size = new Size(550, 52)
            };
            var ou = new ComboBox
            {
                Location = new Point(162, 69), Width = 155, DropDownStyle = ComboBoxStyle.DropDownList
            };
            ou.Items.AddRange(["Laptop", "Desktop"]);
            ou.SelectedIndex = 0;
            var ticketField = new TextBox { Width = 230 };
            var ticketRow = new FlowLayoutPanel { Location = new Point(12, 126), Size = new Size(550, 33) };
            ticketRow.Controls.AddRange([new Label { Text = "Ticket #", AutoSize = true, Margin = new Padding(0, 7, 12, 0) }, ticketField]);
            var apply = new Button { Text = "Enable && Move", AutoSize = true, Location = new Point(372, 173) };
            var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel, Location = new Point(488, 173) };
            dialog.Controls.AddRange([explanation, new Label { Text = "AD destination OU", AutoSize = true, Location = new Point(12, 73) },
                ou, new Label { Text = "Applies to computers currently in the Disabled Computers OU.", AutoSize = true, Location = new Point(12, 103) },
                ticketRow, apply, cancel]);
            RequiredTicketField.Attach(ticketField);
            dialog.AcceptButton = apply;
            dialog.CancelButton = cancel;
            string reference = "";
            apply.Click += (_, _) =>
            {
                try
                {
                    reference = RequiredTicketField.Read(ticketField);
                    dialog.DialogResult = DialogResult.OK;
                }
                catch (TicketRequiredException ex) { MessageBox.Show(dialog, ex.Message, title); }
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            using var ticket = TicketRequirement.Begin(reference);
            var activeOu = ou.SelectedIndex == 0 ? LaptopOuDn : "OU=Desktop," + ComputersOuDn;
            var actor = _suUsername;
            var ad = _adService;
            var inventory = new InventoryStore(_store.DataFilePath);
            var changes = new List<InventoryFieldChange>();
            var failures = new List<string>();

            foreach (var device in selected)
            {
                if (IsDisposed) break;
                try
                {
                    await Task.Run(() =>
                    {
                        var claim = inventory.ReserveDisabledDeviceRestore(device, actor);
                        try
                        {
                            LoanerActivation.EnableAndVerify(ad, device, DisabledComputersOuDn, activeOu, moveBeforeEnable: true);
                            inventory.CommitDisabledDeviceRestore(device, actor, claim);
                        }
                        catch (Exception error)
                        {
                            try { inventory.ReleaseLoanerReservation(claim); }
                            catch (Exception releaseError)
                            {
                                throw new InvalidOperationException(error.Message + " Could not release the inventory lock: " + releaseError.Message, error);
                            }
                            throw;
                        }
                    });
                    changes.Add(new InventoryFieldChange(device.Id, device.DeviceName, device.Username, "Status", "Status", "DisabledDevices", "Current"));
                    Log($"'{device.DeviceName}' enabled and verified in AD, then moved to Device Inventory.");
                }
                catch (Exception ex)
                {
                    var detail = $"{device.DeviceName}: {ex.Message}";
                    failures.Add(detail);
                    Log("Could not return device to service: " + detail, AppLogLevel.Warning);
                }
            }

            RecordFieldChangeAudits(changes, reportTicket: false);
            if (changes.Count > 0)
            {
                var names = string.Join(", ", changes.Select(change => change.DeviceName));
                ReportTicketAction("Disabled devices returned to service", names,
                    $"Enabled and verified in AD, then moved to Device Inventory: {names}. Existing assignments and shared-use settings were kept.", reference);
            }
            if (IsDisposed) return;
            _store.Load();
            LoanerRefresh();
            var result = $"{changes.Count} of {selected.Length} device(s) moved to Device Inventory.";
            if (failures.Count > 0)
                result += "\r\n\r\nReview these devices in AD before retrying. Some AD changes may have applied.\r\n"
                    + string.Join("\r\n", failures.Take(5)) + (failures.Count > 5 ? "\r\nSee the activity log for the remaining errors." : "");
            MessageBox.Show(this, result, title, MessageBoxButtons.OK, failures.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            Log("Return disabled devices: " + ex.Message, AppLogLevel.Warning);
            if (!IsDisposed) MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _restoringDisabledDevices = false; }
    }
}

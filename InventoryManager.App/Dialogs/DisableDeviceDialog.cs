namespace InventoryManager.App.Dialogs;

public enum DisableDeviceChoice
{
    Cancel,
    /// <summary>Disable the computer, then open Transfer User so the person gets a new device.</summary>
    Transfer,
    /// <summary>Disable the computer and leave the person with No Device (a user with no device).</summary>
    LeaveAlone,
}

/// <summary>
/// Asked when Disable Device is used on a device that has a person attached. Disabling a computer is
/// about the computer - it never touches the person's AD account - so the only real question is what
/// happens to the person: get a new device now (Transfer User), or be left as a user with no device
/// (No Device). Fixed-size on purpose. Closing the window or pressing Esc is Cancel, which disables nothing.
/// </summary>
public sealed class DisableDeviceDialog : Form
{
    public DisableDeviceChoice Choice { get; private set; } = DisableDeviceChoice.Cancel;

    public DisableDeviceDialog(string deviceName, string personDisplay, bool allowTransfer)
    {
        Icon = AppIcon.Shared;
        Text = "Disable Device";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(500, 318);

        Controls.Add(new Label
        {
            Text = $"Disable {deviceName}?",
            Location = new Point(16, 14),
            Size = new Size(468, 24),
            Font = new Font(Font.FontFamily, 11f, FontStyle.Bold),
        });
        Controls.Add(new Label
        {
            Text = $"{personDisplay} is assigned to this device. Disabling the computer doesn't touch their Active Directory account. What should happen to them?",
            Location = new Point(16, 44),
            Size = new Size(468, 44),
        });

        var btnTransfer = new Button { Text = "Transfer them to a new device...", Location = new Point(16, 98), Size = new Size(468, 32), Enabled = allowTransfer };
        Controls.Add(btnTransfer);
        Controls.Add(new Label
        {
            Text = allowTransfer
                ? "Disables the computer, then opens Transfer User so you can give them their new device."
                : "Select one device at a time to transfer a user.",
            Location = new Point(16, 133),
            Size = new Size(468, 34),
            ForeColor = SystemColors.GrayText,
        });

        var btnLeave = new Button { Text = "Leave the user alone (No Device)", Location = new Point(16, 176), Size = new Size(468, 32) };
        Controls.Add(btnLeave);
        Controls.Add(new Label
        {
            Text = "Disables the computer, moves it to the Disabled Computers OU and the Disabled Devices tab, and keeps them as a \"no device\" record in Device Inventory until you give them a device.",
            Location = new Point(16, 211),
            Size = new Size(468, 52),
            ForeColor = SystemColors.GrayText,
        });

        var btnCancel = new Button { Text = "Cancel", Location = new Point(394, 274), Size = new Size(90, 30), DialogResult = DialogResult.Cancel };
        Controls.Add(btnCancel);

        btnTransfer.Click += (_, _) => Choose(DisableDeviceChoice.Transfer);
        btnLeave.Click += (_, _) => Choose(DisableDeviceChoice.LeaveAlone);
        CancelButton = btnCancel;
        // Enter must never pick a destructive-ish option by accident.
        AcceptButton = btnCancel;
        Shown += (_, _) => btnCancel.Focus();
    }

    private void Choose(DisableDeviceChoice choice)
    {
        Choice = choice;
        DialogResult = DialogResult.OK;
        Close();
    }
}

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private void ShowOutlookFolders()
    {
        using var dialog = new Form
        {
            Text = "Outlook folders", ClientSize = new Size(650, 190),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false,
        };
        var intro = new Label { Text = "Onboarding and offboarding find PAFs and TERM tickets through HappyFox.", Location = new Point(15, 15), Size = new Size(620, 26) };
        var loanerLabel = new Label { Text = "Ticket emails", Location = new Point(15, 48), AutoSize = true };
        var loanerPath = new TextBox { ReadOnly = true, Location = new Point(15, 74), Width = 480 };
        var loanerChoose = new Button { Text = "Choose folder...", Location = new Point(505, 71), Size = new Size(130, 30) };
        var loanerHint = new Label { Text = "Outlook-based ticket updates search this folder and its subfolders.", Location = new Point(15, 110), Size = new Size(620, 26) };
        var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel, Location = new Point(535, 145), Size = new Size(100, 30) };
        void RefreshPaths()
        {
            try { loanerPath.Text = LoadLoanerEmailFolder(_suUsername)?.FolderPath ?? "Default Outlook Inbox and subfolders"; }
            catch { loanerPath.Text = "Could not read settings. Choose a folder to configure it again."; }
        }
        loanerChoose.Click += (_, _) => { ChooseLoanerEmailFolder(); RefreshPaths(); };
        dialog.Controls.AddRange([intro, loanerLabel, loanerPath, loanerChoose, loanerHint, close]);
        dialog.CancelButton = close; RefreshPaths(); dialog.ShowDialog(this);
    }
}

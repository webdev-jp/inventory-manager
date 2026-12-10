using InventoryManager.App.Dialogs;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
namespace InventoryManager.App;
public sealed partial class MainForm
{
    private void RepairPersonProfile(string username)
    {
        try
        {
            ProfileRepairPolicy.CheckOwner(_suUsername);
            if(_audit is not IRequiredSecurityAudit ledger)throw new InvalidOperationException("Shared security logging is required before profile repair.");
            CheckReactivationOffboarding(username);
            using var dialog=new ProfileRepairDialog(new AdService(_adDomainFqdn,_suAdCredentials),ledger,_suUsername,username,_store.DataFilePath,()=>CheckReactivationOffboarding(username),owner=>ShowSuccessfulProfileRepairs(owner, username));
            dialog.ShowDialog(this);_ = ProcessTicketUpdatesAsync();
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Repair Microsoft 365 profile",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }

    private void ShowSuccessfulProfileRepairs(IWin32Window owner, string? username = null)
    {
        try
        {
            ProfileRepairPolicy.CheckOwner(_suUsername);
            OperatorProcessIdentity.AssertAdCredentials(_suAdCredentials);
            var credential = (_suAdCredentials?.Username ?? "").Split('\\').Last().Split('@')[0];
            ProfileRepairPolicy.CheckOwner(credential);
            using var dialog = new ProfileRepairHistoryDialog(_store.DataFilePath, _suUsername, username);
            dialog.ShowDialog(owner);
            _ = ProcessTicketUpdatesAsync();
        }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Successful profile repairs", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}

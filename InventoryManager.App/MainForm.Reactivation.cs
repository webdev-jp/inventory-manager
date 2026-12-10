using InventoryManager.App.Dialogs;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Offboarding;
using System.Text.Json;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private void CheckReactivationOffboarding(string username)
    {
        if(_scheduledTerminations.FindPendingForUser(username) is not null ||
            OffboardingQueue.Load().Any(e=>e.Username.Equals(username,StringComparison.OrdinalIgnoreCase) &&
                e.State is OffboardingQueueStates.Queued or OffboardingQueueStates.Running) ||
            _queuedOffboarding?.Username.Equals(username,StringComparison.OrdinalIgnoreCase)==true)
            throw new InvalidOperationException("This person still has a pending or running offboarding. Cancel the pending offboarding, or finish/review the running attempt, before re-enabling the account.");
    }

    private void ReenablePerson(string username)
    {
        if(!OwnerToolsVisible)return;
        try
        {
            CheckReactivationOffboarding(username);
            var ad=new AdService(_adDomainFqdn,_suAdCredentials);
            var store=new ReturnToWorkStore(_store.DataFilePath);
            var existing=store.All().FirstOrDefault(j=>j.Status!="Completed"&&j.Before.Identity.Username.Equals(username,StringComparison.OrdinalIgnoreCase));
            using var dialog=new ReturnToWorkDialog(ad,_audit,_suUsername,username,store,()=>CheckReactivationOffboarding(username),j=>VerifyReturnDevice(ad,j),existing);
            dialog.ShowDialog(this);
            if(dialog.Attempted){LoadAdPeople();_ = ProcessTicketUpdatesAsync();}
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Re-enable user",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }

    private bool VerifyReturnDevice(IAdService ad,ReturnToWorkJob job)
    {
        using var json=JsonDocument.Parse(File.ReadAllText(_store.DataFilePath));
        foreach(var row in json.RootElement.EnumerateArray())
        {
            string V(string name)=>row.TryGetProperty(name,out var v)?v.ToString():"";
            if(!V("Username").Equals(job.Before.Identity.Username,StringComparison.OrdinalIgnoreCase)||V("Status")!="Current"||InventoryManager.Core.InventorySchema.IsNoDevice(V("DeviceName")))continue;
            if(ad.GetComputer(V("DeviceName"))?.Enabled==true)return true;
        }
        return false;
    }

    private void ShowReturnToWorkQueue()
    {
        if(!OwnerToolsVisible)return;
        try
        {
            var store=new ReturnToWorkStore(_store.DataFilePath);var jobs=store.All();
            using var dialog=new Form{Text="Return to work queue",Size=new Size(980,560),StartPosition=FormStartPosition.CenterParent};
            var grid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
            grid.DataSource=jobs.Select(j=>new{j.Id,Person=j.Before.Identity.Names.DisplayName,Username=j.Before.Identity.Username,j.Status,Ticket=InventoryManager.Core.Tickets.TicketRequirement.Display(j.Ticket),j.Error}).ToList();
            grid.Columns[nameof(ReturnToWorkJob.Id)]!.Visible=false;
            var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=50,FlowDirection=FlowDirection.RightToLeft};
            var close=new Button{Text="Close",AutoSize=true,DialogResult=DialogResult.Cancel};var open=new Button{Text="Review / retry selected",AutoSize=true};
            ReturnToWorkJob? selected=null;
            open.Click+=(_,_)=>{if(grid.SelectedRows.Count==1){var id=grid.SelectedRows[0].Cells["Id"].Value?.ToString();selected=jobs.FirstOrDefault(j=>j.Id==id);if(selected is not null){dialog.DialogResult=DialogResult.OK;dialog.Close();}}};
            bar.Controls.AddRange([close,open]);dialog.Controls.Add(grid);dialog.Controls.Add(bar);
            if(dialog.ShowDialog(this)!=DialogResult.OK||selected is null)return;
            var ad=new AdService(_adDomainFqdn,_suAdCredentials);
            using var workflow=new ReturnToWorkDialog(ad,_audit,_suUsername,selected.Before.Identity.Username,store,()=>CheckReactivationOffboarding(selected.Before.Identity.Username),j=>VerifyReturnDevice(ad,j),selected);
            workflow.ShowDialog(this);if(workflow.Attempted){LoadAdPeople();_ = ProcessTicketUpdatesAsync();}
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Return to work queue",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
}

using InventoryManager.Core.Onboarding;
namespace InventoryManager.App.Onboarding;

public sealed class OnboardingQueueDialog : Form
{
    private readonly OnboardingJobStore _jobs;
    private readonly string _inventoryPath;
    private readonly string _actor;
    private readonly Action<OnboardingJob>? _removed;
    private readonly DataGridView _grid=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=true,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
    private readonly CheckBox _showCompleted=new(){Text="Show completed",AutoSize=true,Checked=false};
    public string? SelectedJobId {get;private set;}
    public bool RetrySelected {get;private set;}
    public OnboardingQueueDialog(string inventoryPath,string actor,Action<OnboardingJob>? removed=null)
    {
        _inventoryPath=inventoryPath;_actor=actor;_removed=removed;_jobs=new(inventoryPath);
        Text="Onboarding status";Size=new(1100,640);MinimumSize=new(700,400);StartPosition=FormStartPosition.CenterParent;
        foreach(var name in new[]{"Person","Username","Status","Incomplete steps / last error","Updated"})_grid.Columns.Add(name,name);
        _grid.Columns[3].FillWeight=300;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=80,Padding=new(6)};
        var retry=new Button{Text="Open / continue",AutoSize=true};var details=new Button{Text="View details",AutoSize=true};
        var refresh=new Button{Text="Refresh",AutoSize=true};var recover=new Button{Text="Recover earlier incomplete runs",AutoSize=true};
        var delete=new Button{Text="Delete selected...",AutoSize=true};delete.Click+=(_,_)=>DeleteSelected();
        bar.Controls.AddRange([retry,details,delete,refresh,recover,_showCompleted]);Controls.Add(_grid);Controls.Add(bar);
        retry.Click+=(_,_)=>Select(true);details.Click+=(_,_)=>Select(false);refresh.Click+=(_,_)=>Reload();_showCompleted.CheckedChanged+=(_,_)=>Reload();
        recover.Click+=(_,_)=>{
            try{var found=OnboardingLegacyRecovery.Recover(_inventoryPath,actor);Reload();MessageBox.Show(this,$"Recovered {found} earlier incomplete onboarding(s). Existing AD identity must be reviewed and confirmed before retrying.","Recovery finished");}
            catch(Exception ex){MessageBox.Show(this,ex.Message,"Could not recover earlier runs");}
        };
        Reload();
        var timer=new System.Windows.Forms.Timer{Interval=5000};
        timer.Tick+=(_,_)=>{try{Reload();}catch(IOException){ }};
        timer.Start();FormClosed+=(_,_)=>timer.Dispose();
        _grid.CellDoubleClick+=(_,e)=>{if(e.RowIndex>=0)Select(_grid.Rows[e.RowIndex].Tag is OnboardingJob job&&!job.Complete);};
    }
    private void Reload()
    {
        var selected=_grid.SelectedRows.Cast<DataGridViewRow>().Select(r=>(r.Tag as OnboardingJob)?.Id).OfType<string>().ToHashSet();
        _grid.Rows.Clear();
        foreach(var job in _jobs.All().Where(j=>_showCompleted.Checked||j.Status!="Completed"))
        {
            var pending=string.Join("; ",job.Steps.Where(s=>!OnboardingJob.IsSettled(s)).Select(s=>s.Key+": "+s.Value.State));
            var state=job.Complete?"Completed":job.Status;
            var detail=pending+(job.LastError.Length>0?" | "+job.LastError:"");
            var updated=job.UpdatedUtc;
            var statusPath=Path.Combine(_jobs.Root,job.Id+".automation.status.json");
            if(!job.Complete&&File.Exists(statusPath))
            {
                using var status=System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusPath));
                var value=status.RootElement;
                if(value.GetProperty("ExpectedSid").GetString()==job.AccountSid)
                {
                    state=value.GetProperty("State").GetString()=="Completed"?"Finishing completion":value.GetProperty("Stage").GetString()??state;
                    detail=value.GetProperty("Detail").GetString()??detail;
                    if(value.GetProperty("State").GetString()=="Awaiting Exchange")
                    {
                        state="Needs Exchange sign-in";
                        detail="Synchronization and licensing are verified. Choose Open / continue to sign in to Exchange and finish All Staff membership. No background Exchange work is running.";
                    }
                    if(DateTimeOffset.TryParse(value.GetProperty("AtUtc").GetString(),out var at))updated=at;
                }
            }
            if(!job.Complete&&OnboardingAutomation.IsExcluded(job.Plan.OrganizationalUnitDn,OnboardingAutomation.ExcludedOus(_inventoryPath)))
            {
                state="OU excluded from cloud sync";
                detail="The selected OU is excluded in Entra Connect. An administrator must choose a synced OU. Repeated sync requests will not change this.";
            }
            var index=_grid.Rows.Add($"{job.Plan.LastName}, {job.Plan.FirstName}",job.Plan.SamAccountName,state,detail,updated.ToLocalTime().ToString("g"));
            _grid.Rows[index].Tag=job;
        }
        _grid.ClearSelection();
        foreach(DataGridViewRow row in _grid.Rows)if(row.Tag is OnboardingJob job&&selected.Contains(job.Id))row.Selected=true;
    }
    private void DeleteSelected()
    {
        var selected=_grid.SelectedRows.Cast<DataGridViewRow>().Select(r=>r.Tag).OfType<OnboardingJob>().ToArray();
        if(selected.Length==0){MessageBox.Show(this,"Select one or more onboarding entries to delete.");return;}
        if(MessageBox.Show(this,"Delete these onboarding entries?\r\n\r\n"+string.Join("\r\n",selected.Select(j=>j.Plan.FirstName+" "+j.Plan.LastName+" ("+j.Plan.SamAccountName+")"))+
            "\r\n\r\nTheir AD/Microsoft 365 accounts, licenses, groups and inventory assignments will stay as they are. Queued onboarding work and unsent onboarding emails will be removed. Associated pending new-hire forms will be dismissed. Audit history is retained.\r\n\r\nEntries currently running in an onboarding window or on the server must finish/pause before they can be deleted.",
            "Delete onboarding entries",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        var errors=new List<string>();var count=0;
        foreach(var job in selected)
        {
            var counted=false;
            try{var removed=_jobs.Remove(job.Id,_actor);count++;counted=true;_removed?.Invoke(removed);}
            catch(Exception ex){var deleted=_jobs.IsRemoved(job.Id);if(deleted&&!counted)count++;errors.Add(job.Plan.SamAccountName+": "+(deleted?"Entry deleted; related email/request cleanup needs review. "+ex.Message:"Could not delete. If it is currently running, wait for it to stop. "+ex.Message));}
        }
        Reload();MessageBox.Show(this,$"Deleted {count} onboarding entry/entries."+(errors.Count>0?"\r\n\r\n"+string.Join("\r\n",errors):""),"Onboarding cleanup");
    }
    private void Select(bool retry)
    {
        if(_grid.SelectedRows.Count!=1){MessageBox.Show(this,"Select one entry to open, or select multiple entries to delete.");return;}
        if(_grid.SelectedRows[0].Tag is not OnboardingJob job)return;
        if(retry&&job.Complete){MessageBox.Show(this,"This onboarding is already verified complete.");return;}
        SelectedJobId=job.Id;RetrySelected=retry;DialogResult=DialogResult.OK;
    }
}

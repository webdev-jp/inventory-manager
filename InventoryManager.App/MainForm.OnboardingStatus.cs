using System.Text.Json;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private ToolStripMenuItem? _onboardingStatusMenu;
    private NotifyIcon? _onboardingNotification;

    private async Task CheckBackgroundOnboardingAsync()
    {
        var finished=await Task.Run(()=>
        {
            var completed=new List<string>();
            var jobs=new OnboardingJobStore(_store.DataFilePath);
            foreach(var snapshot in jobs.All())
            {
                if(snapshot.CompletionRecorded)continue;
                var requestPath=Path.Combine(jobs.Root,snapshot.Id+".automation.request.json");
                var statusPath=Path.Combine(jobs.Root,snapshot.Id+".automation.status.json");
                if(!File.Exists(requestPath)||!File.Exists(statusPath))continue;
                var request=JsonSerializer.Deserialize<OnboardingAutomationRequest>(File.ReadAllText(requestPath));
                if(request is null || !request.Actor.Equals(_suUsername,StringComparison.OrdinalIgnoreCase) ||
                    !request.Machine.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase))continue;
                using var status=JsonDocument.Parse(File.ReadAllText(statusPath));
                if(status.RootElement.GetProperty("RequestId").GetString()!=request.RequestId ||
                    status.RootElement.GetProperty("State").GetString() is not ("Completed" or "Awaiting Exchange"))continue;
                IDisposable lease;
                try{lease=jobs.Acquire(snapshot.Id);}catch(IOException){continue;}
                using(lease)
                {
                    var job=jobs.Get(snapshot.Id);
                    if(job.CompletionRecorded)continue;
                    using var ticket=TicketRequirement.Begin(job.Plan.TicketNumber);
                    if(OnboardingAutomation.ApplyStatus(jobs,job,request,status.RootElement) &&
                        OnboardingCompletion.TryComplete(jobs,job,_store.DataFilePath,_suUsername,_audit))
                        completed.Add(job.Plan.FirstName+" "+job.Plan.LastName+" ("+job.Plan.SamAccountName+")");
                    else if(status.RootElement.GetProperty("State").GetString()=="Awaiting Exchange" && job.Steps["All Staff membership"].State!="Verified" &&
                        job.Steps["All Staff membership"].Detail!="Open this onboarding and continue to sign in to Exchange and verify All Staff membership.")
                        jobs.Step(job,"All Staff membership","Pending","Open this onboarding and continue to sign in to Exchange and verify All Staff membership.");
                }
            }
            return completed;
        });
        var all=await Task.Run(()=>new OnboardingJobStore(_store.DataFilePath).All());
        if(_onboardingStatusMenu is not null)
        {
            var active=all.Count(j=>!j.Complete);
            _onboardingStatusMenu.Text=active>0?$"Onboarding status ({active} pending)":"Onboarding status";
            _onboardingStatusMenu.ToolTipText=finished.Count>0?"Completed: "+string.Join(", ",finished):"View live progress and completed onboardings";
        }
        if(finished.Count==0||IsDisposed)return;
        foreach(var person in finished)Log("Background onboarding completed: "+person+". Success update queued for the ticket.");
        UpdatePendingNewHireMenuText();
        _onboardingNotification??=new NotifyIcon{Icon=AppIcon.Shared,Visible=true,Text="Inventory Manager"};
        _onboardingNotification.BalloonTipClicked-=OpenOnboardingStatusNotification;
        _onboardingNotification.BalloonTipClicked+=OpenOnboardingStatusNotification;
        _onboardingNotification.ShowBalloonTip(8000,"Onboarding completed",string.Join("\r\n",finished)+"\r\nOpen Onboarding status to review.",ToolTipIcon.Info);
    }

    private void OpenOnboardingStatusNotification(object? sender,EventArgs e)=>ShowOnboardingQueue();
}

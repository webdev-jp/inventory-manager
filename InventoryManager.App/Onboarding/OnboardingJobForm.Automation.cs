using System.Text.Json;
using InventoryManager.Core.Onboarding;

namespace InventoryManager.App.Onboarding;

public sealed partial class OnboardingJobForm
{
    private bool _waitingForAutomation;
    private string _lastPassiveStatus="";
    private async Task RefreshSavedStatusAsync()
    {
        _job=_jobs.Get(_job.Id);Render();
        if(_job.Complete)return;
        var path=Path.Combine(_jobs.Root,_job.Id+".automation.status.json");
        if(!File.Exists(path)){Append("Waiting for the server to pick up the onboarding request.");return;}
        using var document=JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var status=document.RootElement;
        if(status.GetProperty("ExpectedSid").GetString()!=_job.AccountSid)return;
        var detail=status.GetProperty("Stage").GetString()+" — "+status.GetProperty("Detail").GetString();
        _summary.Text=detail+"\r\n"+_summary.Text;
        if(detail!=_lastPassiveStatus){Append(detail);_lastPassiveStatus=detail;}
    }
    private void StartStatusMonitor(bool autoContinue)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 30_000 };
        timer.Tick += async (_,_) => {
            if (_running || _job.Complete || IsDisposed) return;
            try
            {
                var path = Path.Combine(_jobs.Root, _job.Id + ".automation.status.json");
                if (!File.Exists(path)) return;
                using var status = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                if(!autoContinue){await RefreshSavedStatusAsync();return;}
                if (status.RootElement.GetProperty("State").GetString() is "Running" or "Waiting" or "Completed")
                    await RunAsync();
            }
            catch(IOException) { }
            catch(JsonException) { }
        };
        timer.Start();
        FormClosed += (_,_) => timer.Dispose();
    }

    private async Task RunAutomatedCloudAsync(OnboardingRunLog log, CancellationToken stop)
    {
        OnboardingAutomation.RequireService(_inventoryPath);
        var request = OnboardingAutomation.Submit(_jobs, _job, _actor);
        var path = Path.Combine(_jobs.Root, _job.Id + ".automation.status.json");
        var last = "";
        _waitingForAutomation = true;
        try
        {
            Append("SYNC-SERVER will handle synchronization and licensing. Exchange sign-in, mailbox waiting and All Staff membership will be completed in this window.");
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, stop));
                    var status = document.RootElement;
                    if (status.GetProperty("RequestId").GetString() == request.RequestId)
                    {
                        OnboardingAutomation.ValidateStatus(status, request, _job);
                        var detail = status.GetProperty("Stage").GetString() + " — " + status.GetProperty("Detail").GetString();
                        if (detail != last) { Append(detail); log.Write("Background setup", "Progress", detail); last = detail; }
                        if (OnboardingAutomation.ApplyStatus(_jobs, _job, request, status)) return;
                        if(status.GetProperty("State").GetString()=="Awaiting Exchange")
                        {
                            _waitingForAutomation=false;Render();
                            if(_job.Steps["All Staff membership"].State!="Verified")
                            {
                                try{await RunInteractiveExchangeAsync(status.GetProperty("Cloud").GetProperty("UserId").GetString()!,log,stop);}
                                catch(IOException ex){throw new InvalidOperationException("Exchange verification could not be saved. This attempt stopped; review the log before retrying.",ex);}
                            }
                            return;
                        }
                        if (status.GetProperty("State").GetString() == "Needs administrator")
                            throw new InvalidOperationException("Administrator attention required: " + status.GetProperty("Detail").GetString());
                    }
                }
                Render();
                }
                catch(IOException)
                {
                    Append("Waiting for the shared connection to recover. The server work remains queued.");
                }
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
            }
        }
        finally { _waitingForAutomation = false; log.FlushShared(); }
    }
}

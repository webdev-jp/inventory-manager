using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Onboarding;

public sealed record RemovedOnboarding(string Id,string Username,string AccountSid,string SourceLog,DateTimeOffset RemovedAtUtc,string RemovedBy);

public sealed partial class OnboardingJobStore
{
    public bool IsRemoved(string id){_ = PathFor(id);return File.Exists(Path.Combine(Root,id+".removed.json"));}
    public IReadOnlyList<RemovedOnboarding> Removed()=>Directory.EnumerateFiles(Root,"*.removed.json")
        .Select(p=>JsonSerializer.Deserialize<RemovedOnboarding>(File.ReadAllText(p))??throw new IOException("An onboarding removal record is unreadable.")).ToArray();

    public OnboardingJob Remove(string id,string actor)
    {
        if(string.IsNullOrWhiteSpace(actor))throw new InvalidOperationException("Sign in before deleting an onboarding entry.");
        using var jobLease=Acquire(id);
        var job=Get(id);
        // The worker holds this for the complete cloud helper. Never delete a running cloud operation underneath it.
        using var workerLease=new FileStream(Path.Combine(Root,id+".automation.request.json.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var archive=Path.Combine(Root,"Removed",id);Directory.CreateDirectory(archive);
        var jobPath=PathFor(id);var archivedJob=Path.Combine(archive,Path.GetFileName(jobPath));
        var request=Path.Combine(Root,id+".automation.request.json");
        var archivedRequest=Path.Combine(archive,Path.GetFileName(request));
        var marker=Path.Combine(Root,id+".removed.json");var temp=marker+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.Move(jobPath,archivedJob,true);
        try
        {
            if(File.Exists(request))File.Move(request,archivedRequest,true);
            File.WriteAllText(temp,JsonSerializer.Serialize(new RemovedOnboarding(id,job.Plan.SamAccountName,job.AccountSid,job.SourceLog,DateTimeOffset.UtcNow,actor),Options));
            File.Move(temp,marker,true);
        }
        catch
        {
            if(!File.Exists(marker))
            {
                File.Move(archivedJob,jobPath,true);
                if(File.Exists(archivedRequest))File.Move(archivedRequest,request,true);
            }
            throw;
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        foreach(var path in Directory.EnumerateFiles(Root,id+".*").Where(p=>p!=marker&&!p.EndsWith(".lock",StringComparison.OrdinalIgnoreCase)&&!p.EndsWith(".runlock",StringComparison.OrdinalIgnoreCase)))
        {
            try{File.Move(path,Path.Combine(archive,Path.GetFileName(path)),true);}catch(IOException){/* Removal marker prevents any restart; a busy diagnostic file can remain. */}
        }
        var dataFolder=Path.GetDirectoryName(Root)!;
        foreach(var queue in new[]{"ticket-updates.json","onboarding-failure-notifications.json","onboarding-happyfox-updates.json"})
        {
            var path=Path.Combine(dataFolder,queue);
            if(File.Exists(path))new TicketUpdateStore(path).CancelOnboardingEntry(id);
        }
        if(job.EmailRequestId.Length>0)
        {
            var requests=new NewHireRequestQueueStore(Path.Combine(dataFolder,"new-hire-requests.json"));
            if(requests.GetAll().Any(r=>r.Id==job.EmailRequestId&&r.Status=="Pending"))requests.SetStatus(job.EmailRequestId,"Dismissed",actor);
        }
        return job;
    }
}

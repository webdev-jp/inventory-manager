using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Onboarding;

public static class OnboardingCompletion
{
    // Caller holds the shared job lease. The same finalization is used by the progress window and main app.
    public static bool TryComplete(OnboardingJobStore jobs, OnboardingJob job, string inventoryPath, string actor, ISecurityAudit audit)
    {
        if(!job.Steps.Where(s=>s.Key!="Email request").All(OnboardingJob.IsSettled))return false;
        var requests = new NewHireRequestQueueStore(Path.Combine(Path.GetDirectoryName(inventoryPath)!, "new-hire-requests.json"));
        var source = job.EmailRequestId.Length == 0 ? null : requests.GetAll().FirstOrDefault(row => row.Id == job.EmailRequestId);
        if(job.EmailRequestId.Length>0 && job.Steps["Email request"].State!="Verified")
        {
            if(source is null)
                throw new IOException("The linked new-hire email request could not be found. Its completion requires review.");
            requests.SetStatus(job.EmailRequestId,"Completed",actor);
            audit.Record(SecurityEventType.NewHireRequestStatusChanged,SecuritySeverity.Info,actor,job.EmailRequestId,"Marked processed after required onboarding steps were verified.");
            jobs.Step(job,"Email request","Verified","Marked complete after onboarding setup was verified.");
        }
        if(!job.Complete)return false;
        if(job.CompletionRecorded)return true;
        job.Status="Completed";job.LastError="";jobs.Save(job);
        if(!TicketRequirement.IsBypass(job.Plan.TicketNumber))
        {
            var reference = TicketReference.Normalize(job.Plan.TicketNumber).ToUpperInvariant();
            var useHappyFox = source?.MessageKey.Equals("happyfox-onboarding-" + reference, StringComparison.OrdinalIgnoreCase) == true
                || new HappyFoxHrTicketStore(inventoryPath).Load()?.IsPaf(reference) == true;
            var apiQueue = HappyFoxOnboardingReplies.Queue(inventoryPath);
            var outlookQueue = new TicketUpdateStore(Path.Combine(Path.GetDirectoryName(inventoryPath)!, "ticket-updates.json"));
            var queue = useHappyFox ? apiQueue : outlookQueue;
            var episode = "onboarding:" + job.Id;
            if (!apiQueue.Load().Concat(outlookQueue.Load()).Any(t => t.EpisodeKey == episode &&
                t.State is "Pending" or "Submitted" or "Sending" or "Unknown" or "WaitingForTicket"))
            {
                var create=TicketRequirement.IsCreate(job.Plan.TicketNumber);
                queue.Add(new("onboarding-completed-"+job.Id,actor,job.Plan.SamAccountName,"Onboarding Completed",
                    useHappyFox ? HappyFoxOnboardingReplies.Body(job) : "Onboarding completed for "+job.Plan.SamAccountName+". All required onboarding steps were verified.",
                    create?"":job.Plan.TicketNumber,DateTimeOffset.UtcNow,"Pending",create,Machine:Environment.MachineName,
                    EpisodeKey:episode,EpisodeStartedUtc:job.CreatedUtc.ToString("o"), AllowMissingTicketCreation: !useHappyFox));
            }
        }
        audit.Record(SecurityEventType.OnboardingCompleted,SecuritySeverity.Info,actor,job.Plan.SamAccountName,
            "All required steps verified for queued job "+job.Id+"; ticket "+job.Plan.TicketNumber+"; [Completion outbox:"+job.Id+"]");
        job.CompletionRecorded=true;jobs.Save(job);
        return true;
    }
}

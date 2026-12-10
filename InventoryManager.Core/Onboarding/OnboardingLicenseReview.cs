using System.Text.Json;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Onboarding;

public static class OnboardingLicenseReview
{
    // Caller holds the shared job lease. No tenant mutation occurs until cloud setup is reviewed.
    public static void RequireSelection(OnboardingJobStore store,OnboardingJob job,IRequiredSecurityAudit audit,string actor)
    {
        if(job.Complete)throw new InvalidOperationException("This onboarding is already complete. Use the person's license window.");
        var path=Path.Combine(store.Root,job.Id+".cloudstate");
        var archive=false;
        if(File.Exists(path))
        {
            using var document=JsonDocument.Parse(File.ReadAllText(path));var state=document.RootElement;
            if(state.GetProperty("ExpectedSid").GetString()!=job.AccountSid ||
                !string.Equals(state.GetProperty("UserPrincipalName").GetString(),$"{job.Plan.SamAccountName}@{job.Plan.UpnSuffix}",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Saved cloud identity differs from this onboarding. Review before changing licensing.");
            archive=state.GetProperty("NoLicenseRequired").GetBoolean();
            if(archive && (!string.IsNullOrEmpty(state.GetProperty("SkuId").GetString()) || !string.IsNullOrEmpty(state.GetProperty("Product").GetString())))
                throw new InvalidOperationException("Saved no-license choice has conflicting SKU information. Review before continuing.");
        }
        audit.RecordRequired(SecurityEventType.OnboardingStarted,SecuritySeverity.Info,actor,job.Plan.SamAccountName,
            $"[Onboarding job: {job.Id}] Operator requested license selection; E1 is the default. No tenant license assigned by this plan change.");
        if(archive)File.Move(path,path+".before-license-review-"+Guid.NewGuid().ToString("N"));
        job.Plan=job.Plan with {NoCloudLicenseRequired=false};
        job.Steps["Microsoft 365 license"]=new("Pending","Choose and verify a license during cloud setup (Office 365 E1 default).",DateTimeOffset.UtcNow);
        job.Status="Incomplete";job.LastError="";store.Save(job);
    }
}

using InventoryManager.Core.Security;
namespace InventoryManager.Core.Onboarding;
public sealed class OnboardingStepAudit(ISecurityAudit inner,string jobId):IRequiredSecurityAudit
{
    public SecurityEvent Record(SecurityEventType type,SecuritySeverity severity,string actor,string target,string detail)
    {
        detail=$"[Onboarding job: {jobId}] "+detail;
        return inner is SecurityEventLog ledger?ledger.RecordRequired(type,severity,actor,target,detail):inner.Record(type,severity,actor,target,detail);
    }
    public SecurityEvent RecordRequired(SecurityEventType type,SecuritySeverity severity,string actor,string target,string detail)
    {
        if(inner is not IRequiredSecurityAudit ledger)throw new InvalidOperationException("Shared security auditing is required before requesting sync.");
        return ledger.RecordRequired(type,severity,actor,target,$"[Onboarding job: {jobId}] "+detail);
    }
}

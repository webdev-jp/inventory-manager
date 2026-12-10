using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tickets;

public static class OnboardingMailPolicy
{
    public static TicketUpdate? BackgroundFailure(System.Text.Json.JsonElement status,
        OnboardingAutomationRequest request, OnboardingJob job)
    {
        if(job.Complete || status.GetProperty("State").GetString() != "Needs administrator") return null;
        OnboardingAutomation.ValidateStatus(status,request,job);
        var detail=OnboardingRunLog.Sanitize(status.GetProperty("Detail").GetString()??"Administrator review is required.");
        var error=new SecurityEvent(status.GetProperty("AtUtc").GetString()!,request.Actor,request.Machine,
            SecurityEventType.OnboardingFailed,SecuritySeverity.Warning,job.Plan.SamAccountName,
            $"Queued onboarding incomplete: {detail}; queued job {job.Id}; ticket {job.Plan.TicketNumber}.");
        var notice=TicketUpdateEvidence.From(error,[error])!;
        return notice with {Id="onboarding-background-failure-"+job.Id};
    }
    public const string FailureAction="Onboarding failure notification";
    public const string FailureRecipient="exampleowner@contoso.example";
    public static bool IsFailureNotice(TicketUpdate job)=>job.Action==FailureAction;
    public static bool IsLegacyFailure(TicketUpdate job)=>job.Action.Equals("Onboarding Failed",StringComparison.OrdinalIgnoreCase);
    public static void VerifyRoute(TicketUpdate job)
    {if(IsLegacyFailure(job))throw new InvalidOperationException("Failed onboarding must not update the helpdesk ticket. Only completed onboarding may send a ticket update.");}
    public static string FailureSubject(TicketUpdate job)=>"Asset Management: Onboarding failed — "+job.Target.Replace('\r',' ').Replace('\n',' ');
    public static string FailureBody(TicketUpdate job)=>$"Onboarding is incomplete for {job.Target}.\r\n\r\n{OnboardingRunLog.Sanitize(job.Summary)}\r\n\r\nOperator: {job.Actor}\r\nDate and time: {job.At.ToLocalTime():yyyy-MM-dd h:mm:ss tt zzz}\r\n\r\nSuccessful steps remain saved. Review the shared Onboarding Queue before retrying. This notification was sent separately; the helpdesk ticket thread was not updated.";
}

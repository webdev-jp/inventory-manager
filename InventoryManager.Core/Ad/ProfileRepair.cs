using System.Text.Json;
namespace InventoryManager.Core.Ad;

public sealed record ProfileRepairPlan(string RunId,string Actor,string Username,string ExpectedSid,string UserPrincipalName,string CloudAdmin,string Ticket,DateTimeOffset RequestedUtc);
public sealed record ProfileRepairStep(string Action,string State,string Detail);
public sealed record ProfileRepairResult(string RunId,string ExpectedSid,string UserPrincipalName,string CloudUserId,string MailboxGuid,string Status,ProfileRepairStep[] Steps,string Error,DateTimeOffset VerifiedAtUtc);
public static class ProfileRepairPolicy
{
    public static readonly string[] Actions=["ShowInAddressLists","EnableOWA","EnableActiveSync","EnableMAPI","ClearForwarding","DisableAutoReply","ConvertRegular"];
    public static bool CanRun(string actor)=>actor.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase);
    public static void CheckOwner(string actor){if(!CanRun(actor))throw new UnauthorizedAccessException("Repair Microsoft 365 profile is currently available only to suexampleowner.");}
    public static string Label(string action)=>action switch {
        "ShowInAddressLists"=>"Show in address lists","EnableOWA"=>"Enable Outlook on the web","EnableActiveSync"=>"Enable mobile ActiveSync",
        "EnableMAPI"=>"Enable Outlook desktop access","ClearForwarding"=>"Remove mailbox forwarding","DisableAutoReply"=>"Disable automatic replies","ConvertRegular"=>"Restore regular user mailbox",_=>action};
    public static ProfileRepairResult ReadResult(string json,ProfileRepairPlan plan,DateTimeOffset now)
    {
        CheckOwner(plan.Actor);
        ProfileRepairResult? r;
        try{r=JsonSerializer.Deserialize<ProfileRepairResult>(json,new JsonSerializerOptions{PropertyNameCaseInsensitive=true});}
        catch(JsonException){throw new InvalidOperationException("No valid profile repair verification was returned. Review the shared log before retrying.");}
        if(r is null || r.RunId!=plan.RunId || r.ExpectedSid!=plan.ExpectedSid || !string.Equals(r.UserPrincipalName,plan.UserPrincipalName,StringComparison.OrdinalIgnoreCase) ||
            r.VerifiedAtUtc<plan.RequestedUtc.AddSeconds(-5) || r.VerifiedAtUtc>now.AddSeconds(5) ||
            r.Status is not ("Verified" or "Incomplete" or "Reviewed") || r.Steps is null ||
            (r.Status=="Reviewed" && r.Steps.Length!=0) ||
            r.Steps.Any(s=>s is null||!Actions.Contains(s.Action)||s.State is not ("Verified" or "Failed")) || r.Steps.Select(s=>s.Action).Distinct().Count()!=r.Steps.Length ||
            (r.Status=="Verified" && (r.Steps.Length==0 || r.Steps.Any(s=>s.State!="Verified") || !Guid.TryParse(r.CloudUserId,out var id)||id==Guid.Empty ||!Guid.TryParse(r.MailboxGuid,out var mailbox)||mailbox==Guid.Empty)))
            throw new InvalidOperationException("Profile repair returned an incomplete, stale or mismatched verification result. Review the shared log before retrying.");
        return r;
    }
}

using System.Text.RegularExpressions;

namespace InventoryManager.Core.Tickets;

public static class HappyFoxTicketRouting
{
    public static bool IsClosePromptPilot(string actor)
    {
        var username=actor.Trim();
        username=username[(username.LastIndexOf('\\')+1)..];
        var at=username.IndexOf('@');if(at>=0)username=username[..at];
        return username.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanOfferClosure(TicketUpdate job)=>
        job.Action is not ("User name changed" or "Repair order opened" or "Repair order updated" or AssetTicketComment.Action) &&
        !job.Action.Contains("Failed",StringComparison.OrdinalIgnoreCase) &&
        !job.Summary.Contains("incomplete",StringComparison.OrdinalIgnoreCase) &&
        !job.Summary.Contains("not yet complete",StringComparison.OrdinalIgnoreCase) &&
        !job.Summary.Contains("not fully confirmed",StringComparison.OrdinalIgnoreCase) &&
        (job.Action is not ("Password Reset Completed" or "Account Unlock Completed") || job.VerifiedForClosure);

    public static string Assignee(string actor)
    {
        var username=actor.Trim();
        var slash=username.LastIndexOf('\\');
        if(slash>=0)username=username[(slash+1)..];
        var at=username.IndexOf('@');
        if(at>=0)username=username[..at];
        if(username.StartsWith("su",StringComparison.OrdinalIgnoreCase))username=username[2..];
        // Never let an identity inject another email command or subject marker.
        return Regex.IsMatch(username,@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")?username.ToLowerInvariant():"";
    }

    public static bool ShouldClose(TicketUpdate job)=>job.VerifiedForClosure &&
        job.Action is "Password Reset Completed" or "Account Unlock Completed" or "Repair completed";

    public static TicketUpdate LoanerUpdate(Transfer.LoanerTicketEmail loan)=>
        new("loaner-"+loan.Id,loan.Actor,loan.Person,"Loaner "+loan.EventKind,
            Transfer.LoanerTicketMessage.Text(loan),loan.Ticket,loan.AssignedAt);

    public static string NewTicketSubject(TicketUpdate job)
    {
        if(OnBehalfTicket.IsRequest(job))return OnBehalfTicket.Subject(job);
        TicketRequirement.RefuseBypassEmail(job.Ticket);
        static string Clean(string value,int max){var clean=value.Replace('\r',' ').Replace('\n',' ').Replace('[','(').Replace(']',')').Trim();return clean.Length>max?clean[..max]:clean;}
        var assignee=Assignee(job.Actor);
        if(assignee.Length==0)throw new InvalidOperationException("The operator's HappyFox username could not be determined. Review the ticket update before sending.");
        // Email commands are documented for replies. On creation these markers
        // are consumed by scoped HappyFox Ticket Created workflows instead.
        return $"Asset Management: {Clean(job.Action,60)} — {Clean(job.Target,100)} [assignee:{assignee}]"+
            (ShouldClose(job)?" [status:Closed]":"");
    }

    internal static bool RequestsCommentClosure(TicketUpdate job)
    {
        if (job.Action != AssetTicketComment.Action || !job.CloseRequested) return false;
        if (!TicketRequirement.IsBypassOwner(job.Actor) || job.CreateNew || job.AllowMissingTicketCreation
            || AssetTicketEditsStore.StaffTicketUrl(job.Ticket) is null)
            throw new InvalidOperationException("Closing a HappyFox ticket requires the owner account and an existing linked ticket.");
        return true;
    }

    public static string ReplyCommand(TicketUpdate job,bool? closeTicket=null)
    {
        if (job.Action == AssetTicketComment.Action)
            return RequestsCommentClosure(job) && closeTicket == true ? "@@set status:Closed@@" : "";
        var close=job.Action=="Repair completed"&&ShouldClose(job) || (IsClosePromptPilot(job.Actor)?closeTicket==true&&CanOfferClosure(job):ShouldClose(job));
        if(!close)return "";
        var assignee=Assignee(job.Actor);
        if(assignee.Length==0)throw new InvalidOperationException("The operator's HappyFox username could not be determined. No closure command was sent.");
        return $"@@set status:Closed, assignee:{assignee}@@";
    }
}

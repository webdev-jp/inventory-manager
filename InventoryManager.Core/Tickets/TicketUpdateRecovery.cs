using System.Text.RegularExpressions;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Tickets;

public static class TicketUpdateRecovery
{
    public static IReadOnlyList<TicketUpdate> MissingPasswordEmails(IReadOnlyList<SecurityEvent> events,IReadOnlyList<TicketUpdate> existing)
    {
        var known=existing.Select(j=>j.Id).ToHashSet(StringComparer.Ordinal);
        var output=new List<TicketUpdate>();
        static string UpdateId(SecurityEvent e)=>Regex.Match(e.Detail,@"\bUpdate\s+([A-Fa-f0-9]{64})\b").Groups[1].Value.ToUpperInvariant();
        var failures=events.Where(e=>e.Type==SecurityEventType.TicketUpdateFailed).Select(e=>(Event:e,Id:UpdateId(e)))
            .Where(e=>e.Id.Length>0&&!known.Contains(e.Id)).GroupBy(e=>e.Id).ToDictionary(g=>g.Key,g=>g.OrderBy(e=>e.Event.TimestampUtc,StringComparer.Ordinal).Last().Event);
        foreach(var source in events.Where(e=>e.Type is SecurityEventType.PasswordResetCompleted or SecurityEventType.PasswordResetFailed or SecurityEventType.AccountUnlockCompleted or SecurityEventType.AccountUnlockFailed))
        {
            var id=TicketUpdateEvidence.Id(source);
            if(!failures.TryGetValue(id,out var failure)||!known.Add(id))continue;
            if(!source.Actor.Equals(failure.Actor,StringComparison.OrdinalIgnoreCase)||!source.Target.Equals(failure.Target,StringComparison.OrdinalIgnoreCase)||!source.Machine.Equals(failure.Machine,StringComparison.OrdinalIgnoreCase))continue;
            var job=TicketUpdateEvidence.From(source,events);if(job is null)continue;
            var related=events.Where(e=>UpdateId(e)==id&&e.Actor.Equals(source.Actor,StringComparison.OrdinalIgnoreCase)).ToArray();
            var submitted=related.Any(e=>e.Type==SecurityEventType.TicketUpdateSubmitted);
            var cancelled=related.Any(e=>e.Type==SecurityEventType.TicketUpdateCancelled);
            // This account-selection error happens before Outlook draft submission. Other missing outcomes require manual verification.
            var preSend=failure.Detail.Contains("ticket folder has no matching Outlook sending account",StringComparison.OrdinalIgnoreCase);
            var state=submitted?"Submitted":cancelled?"Cancelled":preSend?"NeedsAttention":"Unknown";
            output.Add(job with{State=state,Detail="Recovered from audit history. "+failure.Detail});
        }
        return output;
    }
}
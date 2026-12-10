using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

public sealed record AssetTicketCase(string Id,string HappyFoxTicket,string Subject,string Targets,string Operators,DateTimeOffset UpdatedAt,string EmailStatus,IReadOnlyList<TicketUpdate> Updates,
    ImportedHappyFoxTicket? Imported = null);

/// <summary>Combines shared ticket activity with the links and comments saved in Asset Management.</summary>
public static class AssetTicketHistory
{
    public static IReadOnlyList<AssetTicketCase> Build(IEnumerable<TicketUpdate> updates,IEnumerable<LoanerTicketEmail> loans,
        AssetTicketEdits? edits = null)
    {
        var savedUpdates = updates.Where(j => j.MergedIntoId.Length == 0).ToArray();
        var confirmed = MatchCreatedTickets(savedUpdates, edits);
        var all=savedUpdates.Concat(loans.Select(l=>new TicketUpdate("loaner-"+l.Id,l.Actor,l.Person,"Loaner "+l.EventKind,
            LoanerTicketMessage.Text(l),TicketRequirement.IsCreate(l.Ticket)?"":TicketReference.Normalize(l.Ticket),l.AssignedAt,
            State:l.State,Detail:l.Detail,Machine:"Loaner email queue",RequestReference:TicketRequirement.IsCreate(l.Ticket)?l.Ticket:"")));
        var groups = new Dictionary<string, List<TicketUpdate>>();
        var importedTickets = new Dictionary<string, ImportedHappyFoxTicket>();
        var keyByLocalId = new Dictionary<string, string>();
        var commentEmails = new Dictionary<string, TicketUpdate>();
        foreach (var job in all.DistinctBy(j => j.Id))
        {
            if (job.Action == AssetTicketComment.Action)
            {
                commentEmails[job.Id] = job;
                continue;
            }

            var requestKey = job.RequestReference.Length > 0 ? "REQUEST:" + job.RequestReference : "UPDATE:" + job.Id;
            var key = requestKey;
            if (job.Ticket.Length > 0)
                key = HappyFoxKey(job.Ticket);
            else if (edits is not null && edits.Links.TryGetValue(LocalId(requestKey), out var linkedTicket))
                key = HappyFoxKey(linkedTicket);
            else if (confirmed.TryGetValue(job.RequestReference, out var createdTicket))
                key = HappyFoxKey(createdTicket);

            keyByLocalId[LocalId(requestKey)] = key;
            keyByLocalId[LocalId(key)] = key;
            Add(key, job);
        }

        if (edits?.ImportedTickets is { } savedImports)
        {
            foreach (var ticket in savedImports.Values)
            {
                var key = HappyFoxKey(ticket.Number);
                importedTickets[key] = ticket;
                Add(key, ticket.OpeningEntry());
            }
        }

        foreach (var comment in edits?.Comments ?? [])
        {
            string key;
            if (comment.HappyFoxTicket.Length > 0) key = HappyFoxKey(comment.HappyFoxTicket);
            else if (edits!.Links.TryGetValue(comment.LocalTicketId, out var linkedTicket)) key = HappyFoxKey(linkedTicket);
            else key = keyByLocalId.GetValueOrDefault(comment.LocalTicketId, "LOCAL:" + comment.LocalTicketId);

            Add(key, commentEmails.GetValueOrDefault(comment.Id) ?? comment.ToUpdate());
        }
        foreach (var reply in edits?.Replies ?? [])
        {
            var key = HappyFoxKey(reply.Ticket);
            if (groups.TryGetValue(key, out var entries))
                Add(key, new TicketUpdate(reply.Id, "HappyFox", entries[0].Target, "HappyFox reply", reply.Text,
                    reply.Ticket, reply.Received, State: "Received", Machine: reply.Source));
        }

        return groups.Select(group =>
        {
            var entries = group.Value.OrderBy(j => j.At).ToArray();
            var first = entries.FirstOrDefault(j => j.Action != AssetTicketComment.Action) ?? entries[0];
            var imported = importedTickets.GetValueOrDefault(group.Key);
            var updated = entries[^1].At;
            if (imported?.Updated is { } remoteUpdated && remoteUpdated > updated) updated = remoteUpdated;
            return new AssetTicketCase(LocalId(group.Key),
                group.Key.StartsWith("HF:", StringComparison.Ordinal) ? group.Key[3..] : "Awaiting HappyFox number",
                imported?.Subject ?? (first.RequestSubject.Length > 0 ? first.RequestSubject : first.Action),
                string.Join(", ", entries.Select(j => j.Target).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)),
                string.Join(", ", entries.Where(j => j.State != "Received").Select(j => j.Actor).Distinct(StringComparer.OrdinalIgnoreCase)),
                updated, EmailStatus(entries), entries, imported);
        }).OrderByDescending(c => c.UpdatedAt).ToArray();

        void Add(string key, TicketUpdate job)
        {
            if (!groups.TryGetValue(key, out var entries)) groups.Add(key, entries = []);
            entries.Add(job);
        }
    }

    private static Dictionary<string, string> MatchCreatedTickets(IReadOnlyList<TicketUpdate> updates, AssetTicketEdits? edits)
    {
        if (edits?.ImportedTickets is not { Count: > 0 } imported) return [];
        var explicitLinks = edits.Links.Values.Select(HappyFoxKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bySubject = imported.Values.Where(ticket => ticket.Description.Length > 0 && !explicitLinks.Contains(HappyFoxKey(ticket.Number)))
            .ToLookup(ticket => ticket.Subject, StringComparer.OrdinalIgnoreCase);
        var matches = new List<(string Request, string Number)>();
        foreach (var job in updates.Where(j => j.State == "Submitted" && j.CreateNew && j.Ticket.Length == 0
            && TicketRequirement.IsCreate(j.RequestReference) && !OnBehalfTicket.IsRequest(j)
            && !edits.Links.ContainsKey(LocalId("REQUEST:" + j.RequestReference))))
        {
            var candidates = bySubject[HappyFoxTicketRouting.NewTicketSubject(job)].ToArray();
            if (candidates.Length == 0) continue;
            string body;
            try { body = NormalizeWhitespace(TicketUpdateEvidence.Body(job)); }
            catch (InvalidOperationException) { continue; }
            if (body.Length == 0) continue;
            foreach (var candidate in candidates)
            {
                var delay = candidate.Created - job.At;
                if (delay < TimeSpan.FromMinutes(-2) || delay > TimeSpan.FromDays(1)) continue;
                var description = NormalizeWhitespace(candidate.Description);
                if (description.Equals(body, StringComparison.Ordinal) || description.StartsWith(body + " ", StringComparison.Ordinal))
                    matches.Add((job.RequestReference, candidate.Number));
            }
        }
        var remoteCounts = matches.ToLookup(match => match.Number, StringComparer.OrdinalIgnoreCase);
        return matches.GroupBy(match => match.Request, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Single()).Where(match => remoteCounts[match.Number].Count() == 1)
            .ToDictionary(match => match.Request, match => match.Number, StringComparer.Ordinal);
    }

    private static string NormalizeWhitespace(string value) => Regex.Replace(value.Trim(), @"\s+", " ");

    private static string EmailStatus(IEnumerable<TicketUpdate> entries)
    {
        var emails = entries.Where(j => j.State is not ("Local only" or "Received")).ToArray();
        if (emails.Length == 0) return entries.Any(j => j.State == "Received") ? "Imported" : "Local only";
        if (emails.Any(j => j.State is "NeedsAttention" or "Unknown")) return "Needs attention";
        if (emails.Any(j => j.State is "Pending" or "Sending")) return emails.Any(j => (j.State is "Pending" or "Sending") && j.Action == AssetTicketComment.Action) ? "Pending reply" : "Pending email";
        if (emails.Any(j => j.State == "WaitingForTicket")) return "Waiting for ticket link";
        if (emails.All(j => j.State == "Cancelled")) return "Cancelled";
        return emails.LastOrDefault(j => j.State == "Submitted")?.DraftId == HappyFoxTicketApi.ReplyTransport ? "Posted in HappyFox" : "Submitted to Outlook";
    }

    private static string HappyFoxKey(string reference) => "HF:" + TicketReference.Normalize(reference.TrimStart('#')).ToUpperInvariant();
    private static string LocalId(string key) => key.StartsWith("LOCAL:", StringComparison.Ordinal) ? key[6..]
        : "AM-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
}

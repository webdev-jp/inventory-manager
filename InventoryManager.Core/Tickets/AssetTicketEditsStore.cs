using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.Tickets;

public sealed record AssetTicketComment(string Id, string LocalTicketId, string HappyFoxTicket,
    string Target, string Actor, string Machine, DateTimeOffset At, string Text, bool SendToHappyFox, bool CloseRequested = false, string ScreenshotIds = "", bool PrivateNote = false, string ClosureFieldsJson = "")
{
    public const string Action = "Ticket comment";

    public TicketUpdate ToUpdate() => new(Id, Actor, Target, Action, Text, HappyFoxTicket, At,
        State: SendToHappyFox ? "Pending" : "Local only", Machine: Machine, AllowMissingTicketCreation: false, CloseRequested: CloseRequested,
        ScreenshotIds: ScreenshotIds, HappyFoxPrivateNote: PrivateNote, HappyFoxClosureFieldsJson: ClosureFieldsJson);
}

public sealed record AssetTicketEdits(Dictionary<string, string> Links, List<AssetTicketComment> Comments,
    List<HappyFoxReply>? Replies = null, Dictionary<string, ImportedHappyFoxTicket>? ImportedTickets = null,
    Dictionary<string, DateTimeOffset>? ImportCheckpoints = null);

public sealed class AssetTicketEditsStore(string path)
{
    public AssetTicketEdits Load() => File.Exists(path)
        ? JsonSerializer.Deserialize<AssetTicketEdits>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Ticket comments and links could not be read.")
        : new AssetTicketEdits(new Dictionary<string, string>(), []);

    public void Link(string localTicketId, string input)
    {
        var ticket = TicketReference.Normalize(input.Trim().TrimStart('#')).ToUpperInvariant();
        if (StaffTicketUrl(ticket) is null)
            throw new ArgumentException("Enter a valid HappyFox ticket number, such as IT00012928 or 12928.");

        Save(edits =>
        {
            if (edits.Links.TryGetValue(localTicketId, out var existing))
            {
                if (existing.Equals(ticket, StringComparison.OrdinalIgnoreCase)) return;
                throw new InvalidOperationException($"This ticket was already linked to {existing}. Refresh the Tickets tab.");
            }
            edits.Links.Add(localTicketId, ticket);
        });
    }

    public AssetTicketComment QueueHappyFoxReply(AssetTicketCase ticket, string actor, string text, bool closeRequested, string screenshotIds = "", bool privateNote = false, string closureFieldsJson = "")
    {
        if (!TicketRequirement.IsBypassOwner(actor))
            throw new InvalidOperationException("Direct HappyFox replies require the owner account.");
        if (privateNote && closeRequested) throw new ArgumentException("A private note cannot close a ticket.");
        return AddComment(ticket, actor, text, sendToHappyFox: true, closeRequested, screenshotIds, privateNote, closureFieldsJson);
    }

    public AssetTicketComment AddComment(AssetTicketCase ticket, string actor, string text, bool sendToHappyFox, bool closeRequested = false, string screenshotIds = "", bool privateNote = false, string closureFieldsJson = "")
    {
        text = text.Trim();
        if (text.Length > 12000 || (text.Length == 0 && !closeRequested))
            throw new ArgumentException("Enter a comment of up to 12,000 characters.");
        var reference = StaffTicketUrl(ticket.HappyFoxTicket) is null ? "" : ticket.HappyFoxTicket;
        if (closeRequested && (!sendToHappyFox || !TicketRequirement.IsBypassOwner(actor)))
            throw new InvalidOperationException("Closing a linked HappyFox ticket requires the owner account.");
        if (sendToHappyFox && reference.Length == 0)
            throw new InvalidOperationException("Link the existing HappyFox ticket before sending a comment.");

        var comment = new AssetTicketComment("ticket-comment-" + Guid.NewGuid().ToString("N"), ticket.Id,
            reference, ticket.Targets, actor, Environment.MachineName, DateTimeOffset.UtcNow, text, sendToHappyFox, closeRequested, screenshotIds, privateNote, closureFieldsJson);
        if (sendToHappyFox) TicketUpdateEvidence.Body(comment.ToUpdate());
        Save(edits => edits.Comments.Add(comment));
        return comment;
    }

    public int ImportReplies(IReadOnlyList<HappyFoxReply> replies)
    {
        if (replies.Count == 0) return 0;
        var imported = 0;
        Save(edits =>
        {
            var savedReplies = edits.Replies!;
            var existing = savedReplies.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var reply in replies)
            {
                if (!existing.Add(reply.Id)) continue;
                savedReplies.Add(reply);
                imported++;
            }
        });
        return imported;
    }

    public int ImportTickets(IReadOnlyList<ImportedHappyFoxTicket> tickets, string sourceKey, DateTimeOffset scannedAt)
    {
        var imported = 0;
        Save(edits =>
        {
            var savedTickets = edits.ImportedTickets!;
            foreach (var ticket in tickets)
            {
                if (savedTickets.TryAdd(ticket.Number, ticket)) imported++;
                else
                {
                    var prior = savedTickets[ticket.Number];
                    if ((ticket.Updated is { } incoming && incoming >= (prior.Updated ?? DateTimeOffset.MinValue))
                        || (prior.Source == HappyFoxTicketImport.OutlookAcknowledgment && ticket.Source != prior.Source))
                        savedTickets[ticket.Number] = ticket;
                }
            }

            var checkpoints = edits.ImportCheckpoints!;
            if (scannedAt > checkpoints.GetValueOrDefault(sourceKey)) checkpoints[sourceKey] = scannedAt;
        });
        return imported;
    }

    private void Save(Action<AssetTicketEdits> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var gate = new InventoryLock(path + ".lock");
        var handle = gate.Acquire() ?? throw new IOException("Ticket history is busy. Try again in a moment.");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var current = Load();
            var edits = current with
            {
                Replies = current.Replies ?? [],
                ImportedTickets = current.ImportedTickets ?? new Dictionary<string, ImportedHappyFoxTicket>(),
                ImportCheckpoints = current.ImportCheckpoints ?? new Dictionary<string, DateTimeOffset>()
            };
            change(edits);

            File.WriteAllText(temp, JsonSerializer.Serialize(edits));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            finally { gate.Release(handle); }
        }
    }

    public static string? StaffTicketUrl(string reference)
    {
        var match = Regex.Match(reference.Trim(), @"\A#?(?:[A-Z][A-Z&-]{0,15})?([0-9]{1,18})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var number = match.Groups[1].Value.TrimStart('0');
        return number.Length == 0 ? null : $"https://support.contoso.example/staff/ticket/{number}/";
    }
}

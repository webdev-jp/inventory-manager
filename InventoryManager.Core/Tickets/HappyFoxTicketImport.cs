using System.Text.RegularExpressions;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

public sealed record ImportedHappyFoxTicket(string Number, string Subject, string Requester, DateTimeOffset Created,
    string Description, string Source, string Category = "", string Status = "", string Assignee = "", DateTimeOffset? Updated = null)
{
    public const string OpenedAction = "HappyFox ticket opened";

    public TicketUpdate OpeningEntry() => new("happyfox-open-" + Number, "HappyFox", Requester, OpenedAction,
        Description, Number, Created, State: "Received", Machine: Source, RequestSubject: Subject, AllowMissingTicketCreation: false);
}

public static class HappyFoxTicketImport
{
    internal const string OutlookAcknowledgment = "Outlook acknowledgment";
    private const string Reference = @"[A-Z][A-Z&-]{0,15}[0-9]{1,18}";
    private static readonly Regex SubjectPattern = new($@"\A(?:New ticket|Ticket created):\s*(.*?)\s*#({Reference})\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Task<IReadOnlyList<ImportedHappyFoxTicket>> ReadOutlookAsync(TicketEmailFolder? folder,
        IReadOnlyDictionary<string, ImportedHappyFoxTicket>? known, DateTimeOffset? since)
    {
        var property = OutlookLoanerTicketReply.SubjectProperty;
        var detailed = new HashSet<string>(known?.Values.Where(t => t.Source != OutlookAcknowledgment).Select(t => t.Number) ?? [], StringComparer.OrdinalIgnoreCase);
        var acknowledgments = new HashSet<string>(known?.Values.Where(t => t.Source == OutlookAcknowledgment).Select(t => t.Number) ?? [], StringComparer.OrdinalIgnoreCase);
        return OutlookLoanerTicketReply.ScanTicketMailAsync<ImportedHappyFoxTicket>(folder,
            $"{property} LIKE 'New ticket:%' OR {property} LIKE 'Ticket created:%'", 5000, (item, _) =>
            {
                dynamic mail = item;
                if (!HappyFoxReply.HelpDesk.Equals((string)mail.SenderEmailAddress, StringComparison.OrdinalIgnoreCase)) return null;
                var subject = (string)(mail.Subject ?? "");
                var match = SubjectPattern.Match(subject);
                if (!match.Success || detailed.Contains(Normalize(match.Groups[2].Value))) return null;
                var ticket = ParseOutlook(subject, (string)(mail.Body ?? ""), new DateTimeOffset((DateTime)mail.ReceivedTime));
                if (ticket is null) return null;
                if (ticket.Source == OutlookAcknowledgment && !acknowledgments.Add(ticket.Number)) return null;
                if (ticket.Source != OutlookAcknowledgment) detailed.Add(ticket.Number);
                return ticket;
            }, since);
    }

    public static ImportedHappyFoxTicket? ParseOutlook(string subject, string body, DateTimeOffset received)
    {
        var match = SubjectPattern.Match(subject);
        if (!match.Success) return null;
        var number = Normalize(match.Groups[2].Value);
        if (AssetTicketEditsStore.StaffTicketUrl(number) is not { } url) return null;
        var lines = body.Split('\n').Select(line => line.TrimEnd()).ToArray();
        var reference = match.Groups[2].Value;
        var header = Array.FindIndex(lines, line => line.Equals("New ticket created #" + reference, StringComparison.OrdinalIgnoreCase)
            || line.Equals("Ticket created #" + reference, StringComparison.OrdinalIgnoreCase));
        if (header is < 0 or > 30) return null;
        var link = Array.FindIndex(lines, header + 1, line => Regex.IsMatch(line,
            "^" + Regex.Escape(url.TrimEnd('/')) + @"/?(?:\s|$)", RegexOptions.IgnoreCase));
        if (link < 0 || link - header > 20)
        {
            // The contact acknowledgment has the ticket number but omits the staff link and request body.
            if (!subject.StartsWith("Ticket created:", StringComparison.OrdinalIgnoreCase)
                || !lines[header].Equals("Ticket created #" + reference, StringComparison.OrdinalIgnoreCase)
                || lines.Skip(header + 1).Take(20).Any(line => line.Contains("/staff/ticket/", StringComparison.OrdinalIgnoreCase))) return null;
            return new(number, Title(match.Groups[1].Value), "", received, "", OutlookAcknowledgment);
        }

        var footer = Array.FindLastIndex(lines, line => line.StartsWith("Client:", StringComparison.OrdinalIgnoreCase));
        var end = footer > link ? footer : lines.Length;
        var category = footer > link ? lines.Skip(footer + 1).FirstOrDefault(l => l.StartsWith("Category:", StringComparison.OrdinalIgnoreCase))?[9..].Trim() ?? "" : "";
        return new(number, Title(match.Groups[1].Value), footer > link ? lines[footer][7..].Trim() : "", received,
            Limit(string.Join("\r\n", lines[(link + 1)..end]).Trim(), 12000), "Outlook notification", category);
    }

    internal static string Normalize(string value) => TicketReference.Normalize(value.Trim().TrimStart('#')).ToUpperInvariant();
    internal static string Title(string value) => string.IsNullOrWhiteSpace(value) ? "(No subject)" : Limit(value.Trim(), 400);
    internal static string Limit(string value, int length) => value.Length > length ? value[..length] : value;
}

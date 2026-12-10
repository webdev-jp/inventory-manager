using System.Text.RegularExpressions;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

public sealed record HappyFoxReply(string Id, string Ticket, DateTimeOffset Received, string Text, string Source = "Outlook notification")
{
    internal const string HelpDesk = "helpdesk@contoso.example";
    private static readonly Regex NotificationPrefixes = new(@"\A(?:RE:[ \t]*)*(?:(?:New reply|New ticket|Ticket created):[ \t]*)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NotificationTicket = new(@"[ \t]+#([A-Z][A-Z&-]{0,15}[0-9]{1,18})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsHelpDeskNotification(TicketMail mail) =>
        mail.Sender.EndsWith($" <{HelpDesk}>", StringComparison.OrdinalIgnoreCase);

    internal static string? CleanReplySubject(TicketMail source, string ticket)
    {
        if (!IsHelpDeskNotification(source) || !source.ReplyAddress.Equals(HelpDesk, StringComparison.OrdinalIgnoreCase)) return null;
        var subject = source.Subject.Trim();
        if (subject.Contains('\r') || subject.Contains('\n')) return null;
        var prefixes = NotificationPrefixes.Match(subject);
        if (!prefixes.Success) return null;
        var cleaned = subject[prefixes.Length..];
        var number = NotificationTicket.Match(cleaned);
        if (!number.Success || number.Index == 0 || !HappyFoxTicketImport.Normalize(number.Groups[1].Value)
            .Equals(HappyFoxTicketImport.Normalize(ticket), StringComparison.OrdinalIgnoreCase)) return null;
        return "RE: " + cleaned;
    }

    public static async Task<IReadOnlyList<HappyFoxReply>> ReadAsync(string ticket, TicketEmailFolder? folder)
    {
        var matches = await OutlookLoanerTicketReply.FindAsync(ticket, folder);
        return await OutlookLoanerTicketReply.Sta<IReadOnlyList<HappyFoxReply>>(() =>
        {
            dynamic? app = null, session = null;
            var replies = new List<HappyFoxReply>();
            try
            {
                app = ClassicOutlookNewHireReader.CreateOutlook();
                session = app.GetNamespace("MAPI");
                foreach (var match in matches.Where(m => m.Subject.StartsWith("New reply:", StringComparison.OrdinalIgnoreCase)
                    && IsHelpDeskNotification(m)))
                {
                    dynamic? message = null;
                    try
                    {
                        message = session.GetItemFromID(match.EntryId, match.StoreId);
                        if (!string.Equals((string)message.SenderEmailAddress, HelpDesk, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals((string)message.Subject, match.Subject, StringComparison.Ordinal)) continue;
                        var reply = Parse(ticket, (string)message.Body, new DateTimeOffset(match.Received));
                        if (reply is not null) replies.Add(reply);
                    }
                    finally { ClassicOutlookNewHireReader.Release(message); }
                }
                return replies.DistinctBy(r => r.Id).ToArray();
            }
            finally
            {
                ClassicOutlookNewHireReader.Release(session);
                ClassicOutlookNewHireReader.Release(app);
            }
        });
    }

    public static HappyFoxReply? Parse(string ticket, string body, DateTimeOffset received)
    {
        if (AssetTicketEditsStore.StaffTicketUrl(ticket) is not { } url) return null;
        var lines = body.Split('\n').Select(line => line.TrimEnd()).ToArray();
        var header = Array.FindIndex(lines, line => string.Equals(line, "New reply for ticket #" + ticket, StringComparison.OrdinalIgnoreCase));
        if (header is < 0 or > 30) return null;
        var linkPattern = "^" + Regex.Escape(url.TrimEnd('/')) + @"/?#([0-9]+)(?:\s|$)";
        var link = Array.FindIndex(lines, header + 1, line => Regex.IsMatch(line, linkPattern, RegexOptions.IgnoreCase));
        if (link < 0 || link - header > 20) return null;
        var updateId = Regex.Match(lines[link], linkPattern, RegexOptions.IgnoreCase).Groups[1].Value;
        var end = Array.FindIndex(lines, link + 1, line => Regex.IsMatch(line, @"^(?:Original Issue\s*:|From:|[- ]*Original Message[- ]*$|Client:)", RegexOptions.IgnoreCase));
        if (end < 0) return null;
        var text = string.Join("\r\n", lines[(link + 1)..end]).Trim();
        if (text.Length == 0 || text.StartsWith("Asset Management update for ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Offboarding has been completed for user ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\nCompleted/reported by:", StringComparison.OrdinalIgnoreCase)) return null;
        return new HappyFoxReply($"happyfox-{url.TrimEnd('/').Split('/')[^1]}-{updateId}", ticket, received,
            text.Length > 12000 ? text[..12000] + "\r\n[Open in HappyFox to read the rest.]" : text);
    }
}

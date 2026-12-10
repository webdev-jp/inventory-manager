using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.Transfer;

public sealed record LoanerTicketEmail(string Id, string Ticket, string Person, string Username, string OriginalDevice,
    string LoanerDevice, string Actor, string Signature, DateTimeOffset AssignedAt, string State = "Pending", string Detail = "",
    string MailEntryId = "", string MailStoreId = "", string Subject = "", string DraftEntryId = "",
    string EventKind = "Assigned", string LoanerModel = "", string LoanerSerial = "",
    string RepairProblem = "", string PlannedRepairs = "");
public sealed record TicketMail(string EntryId, string StoreId, string Subject, string Sender, string ConversationId, DateTime Received, string ReplyAddress = "");
public sealed record TicketEmailFolder(string EntryId, string StoreId, string FolderPath);

public static class LoanerTicketMessage
{
    public static string NormalizeReference(string value) => Tickets.TicketReference.Normalize(value);
    public static bool SameTicket(string? first, string? second) => Tickets.TicketReference.Normalize(first).Equals(Tickets.TicketReference.Normalize(second), StringComparison.OrdinalIgnoreCase);
    public static string SearchFragment(string ticket)
    {
        var normalized = Ticket(ticket);
        if (!Regex.IsMatch(normalized, @"\AIT[0-9]+\z")) return normalized;
        var digits = normalized[2..].TrimStart('0');
        return digits.Length > 0 ? digits : "0";
    }
    public static string SignatureName(string value) => Regex.Replace(value.Trim(), @"\ASU(?:\s*[-:]\s*|\s+)", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
    public static string Ticket(string value)
    {
        var ticket = value.Trim();
        if (!Regex.IsMatch(ticket, @"\A[A-Za-z0-9&/#-]{1,64}\z"))
            throw new ArgumentException("Use the exact ticket number from the email subject (letters, digits, &, /, # or -; no extra repair notes).");
        return NormalizeReference(ticket);
    }
    public static bool Matches(string subject, string ticket)
    {
        var normalized = Ticket(ticket);
        var pattern = Regex.IsMatch(normalized, @"\AIT[0-9]+\z")
            ? @"(?:IT)?0*" + Regex.Escape(SearchFragment(normalized)) : Regex.Escape(normalized);
        return Regex.IsMatch(subject, @"(?<![A-Za-z0-9&/-])" + pattern + @"(?![A-Za-z0-9&/-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
    public static TicketMail? UniqueThread(IEnumerable<TicketMail> messages)
    {
        var threads = messages.GroupBy(m => m.StoreId + "|" + (!string.IsNullOrWhiteSpace(m.ReplyAddress) ? "reply:" + m.ReplyAddress : string.IsNullOrWhiteSpace(m.ConversationId)
            ? "subject:" + Regex.Replace(m.Subject.Trim(), @"^(?:(?:RE|FW|FWD):\s*)+", "", RegexOptions.IgnoreCase)
            : "conversation:" + m.ConversationId), StringComparer.OrdinalIgnoreCase).ToList();
        return threads.Count == 1 ? threads[0].OrderByDescending(m => m.Received).First() : null;
    }
    public static string Text(LoanerTicketEmail job) => (job.EventKind == "Returned"
        ? $"{job.Person} returned loaner {job.LoanerDevice}.\r\n\r\nLoaner device information:\r\nDevice: {job.LoanerDevice}\r\nModel: {job.LoanerModel}\r\nSerial #: {job.LoanerSerial}\r\nOriginal device: {job.OriginalDevice}\r\nTicket: {Tickets.TicketRequirement.Display(job.Ticket)}"
        : $"{job.Person} was assigned loaner {job.LoanerDevice}.\r\n\r\nOriginal device: {job.OriginalDevice}\r\nTicket: {Tickets.TicketRequirement.Display(job.Ticket)}")
        + (job.EventKind == "Assigned" && job.RepairProblem.Length > 0
            ? "\r\n\r\nReason for loaner\r\n" + job.RepairProblem : "")
        + (job.EventKind == "Assigned" && job.PlannedRepairs.Length > 0 ? "\r\n\r\nAdditional details / next steps\r\n" + job.PlannedRepairs : "")
        + $"\r\n\r\n{SignatureName(job.Signature)}\r\n{job.AssignedAt:MMMM d, yyyy 'at' h:mm tt zzz}";
    public static string Html(LoanerTicketEmail job) => "<div style=\"font-family:Calibri,Arial,sans-serif;font-size:11pt\"><p>"
        + WebUtility.HtmlEncode(Text(job)).Replace("\r\n\r\n", "</p><p>").Replace("\r\n", "<br>") + "</p></div>";
    public static string PrependHtml(string original, string addition) => Regex.IsMatch(original, @"<body\b", RegexOptions.IgnoreCase)
        ? new Regex(@"<body\b[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)).Replace(original, m => m.Value + addition, 1)
        : "<html><body>" + addition + original + "</body></html>";
}

public sealed class LoanerTicketEmailStore(string path)
{
    public IReadOnlyList<LoanerTicketEmail> Load()
    {
        if (!File.Exists(path)) return [];
        var entries = JsonSerializer.Deserialize<List<LoanerTicketEmail>>(File.ReadAllText(path)) ?? throw new InvalidDataException("Loaner email queue is unreadable.");
        if (entries.Any(e => e is null || string.IsNullOrWhiteSpace(e.Id) || e.EventKind is not ("Assigned" or "Returned") || e.State is not ("Pending" or "NeedsAttention" or "Sending" or "Submitted" or "Unknown" or "Cancelled"))
            || entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new InvalidDataException("Loaner email queue contains invalid or duplicate entries. It was preserved for review.");
        return entries;
    }
    private T Update<T>(Func<List<LoanerTicketEmail>, T> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var gate = new InventoryLock(path + ".lock"); var handle = gate.Acquire() ?? throw new IOException("Loaner email queue is busy. Try again.");
        try
        {
            var entries = Load().ToList(); var result = change(entries);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true })); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return result;
        }
        finally { gate.Release(handle); }
    }
    public LoanerTicketEmail Add(LoanerTicketEmail job) => Update(entries =>
    {
        job = job with { Ticket = NormalizeTicket(job.Ticket) };
        var existing = entries.SingleOrDefault(e => e.Id == job.Id);
        if (existing is not null) return existing;
        if (string.IsNullOrWhiteSpace(job.Id) || string.IsNullOrWhiteSpace(job.Actor)) throw new ArgumentException("Loaner session and operator are required.");
        entries.Add(job); return job;
    });
    private static string NormalizeTicket(string ticket) => LoanerTicketMessage.NormalizeReference(ticket);
    public void CancelSession(string sessionId,Action cancelInventory)=>Update(entries=>
    {
        var linked=entries.Where(e=>e.Id==sessionId||e.Id.StartsWith(sessionId+":",StringComparison.Ordinal)).ToList();
        if(linked.Any(e=>e.State=="Sending"))throw new InvalidOperationException("An Outlook submission is in progress for this loaner. Wait for it to finish before cancelling.");
        cancelInventory();
        foreach(var entry in linked.Where(e=>e.State is "Pending" or "NeedsAttention"))
        {
            var index=entries.IndexOf(entry);
            entries[index]=entry with{State="Cancelled",Detail="Loaner arrangement cancelled; this pending email was not submitted."};
        }
        return true;
    });
    public void BeginSend(LoanerTicketEmail job, TicketMail mail, string draftId, Action? verifyCurrentTicket = null) => Update(entries =>
    {
        InventoryManager.Core.Tickets.TicketEmailPause.ThrowIfPaused(path,job.Username);
        var index = entries.FindIndex(e => e.Id == job.Id); if (index < 0) throw new InvalidOperationException("Loaner email job no longer exists.");
        var current = entries[index];
        if (current.Actor != job.Actor || !LoanerTicketMessage.SameTicket(current.Ticket, job.Ticket) || current.LoanerDevice != job.LoanerDevice || current.EventKind != job.EventKind
            || current.State is not ("Pending" or "NeedsAttention"))
            throw new InvalidOperationException("This ticket reply was already submitted, is being sent, or has an uncertain outcome. Check the queue and Outlook Sent Items before any manual follow-up.");
        if (!LoanerTicketMessage.Matches(mail.Subject, job.Ticket)) throw new InvalidOperationException("The selected email does not match the ticket number.");
        verifyCurrentTicket?.Invoke();
        entries[index] = current with { State = "Sending", Detail = "Reply saved; send is being attempted. Do not automatically retry.", MailEntryId = mail.EntryId, MailStoreId = mail.StoreId, Subject = mail.Subject, DraftEntryId = draftId };
        return true;
    });
    public void LinkActiveLoanerTicket(string sessionId,string ticket,Action saveInventory) => Update(entries=>
    {
        ticket=LoanerTicketMessage.Ticket(ticket);
        var related=entries.Where(e=>e.Id==sessionId||e.Id==sessionId+":return").ToList();
        if(related.Any(e=>e.State is "Sending" or "Unknown"))throw new InvalidOperationException("A ticket reply is being submitted or has an uncertain outcome. Check Outlook and resolve it before changing this loaner's ticket.");
        saveInventory();
        for(var i=0;i<entries.Count;i++)
            if((entries[i].Id==sessionId||entries[i].Id==sessionId+":return")&&entries[i].State is "Pending" or "NeedsAttention")
                entries[i]=entries[i] with{Ticket=ticket,State="NeedsAttention",Detail="Linked ticket changed. Review/retry this email update to use the new ticket."};
        return true;
    });
    public void Submitted(string id) => Update(entries =>
    {
        var index = entries.FindIndex(e => e.Id == id); if (index < 0 || entries[index].State != "Sending") throw new InvalidOperationException("Email submission state changed.");
        entries[index] = entries[index] with { State = "Submitted", Detail = "Submitted to Outlook. Delivery and HappyFox processing are not independently confirmed." }; return true;
    });
    public void BeginNewTicket(LoanerTicketEmail job,string draftId,Action verifyCurrentTicket)=>Update(entries=>
    {
        InventoryManager.Core.Tickets.TicketEmailPause.ThrowIfPaused(path,job.Username);
        if(job.EventKind=="Returned")throw new InvalidOperationException("A loaner return must reply to its original ticket; creating a second ticket is disabled.");
        var index=entries.FindIndex(e=>e.Id==job.Id);
        if(index<0||entries[index]!=job||job.State is not ("Pending" or "NeedsAttention"))throw new InvalidOperationException("Loaner email changed, was submitted, or has an uncertain outcome. Check Outlook before retrying.");
        verifyCurrentTicket();
        entries[index]=job with{State="Sending",Detail="No matching email was found; submitting a new helpdesk ticket request.",DraftEntryId=draftId};return true;
    });
    public void Attention(string id, string detail) => Update(entries =>
    {
        var index = entries.FindIndex(e => e.Id == id); if (index < 0) throw new InvalidOperationException("Email job was not found.");
        if (entries[index].State is "Submitted" or "Cancelled") return false;
        entries[index] = entries[index] with { State = entries[index].State is "Sending" or "Unknown" ? "Unknown" : "NeedsAttention", Detail = detail }; return true;
    });
}

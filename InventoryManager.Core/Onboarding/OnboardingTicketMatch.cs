using System.Text.RegularExpressions;
using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Onboarding;

public sealed record OnboardingTicketMatches(IReadOnlyList<NewHireRequestDraft> Requests, IReadOnlyList<OnboardingJob> Jobs);

public static class OnboardingTicketMatch
{
    public static string ReferenceFromSubject(string subject)
    {
        var match = Regex.Match(subject, @"(?:^|\s)#([A-Z][A-Z&-]{0,15}[0-9]{1,18})\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? HappyFoxTicketImport.Normalize(match.Groups[1].Value) : "";
    }

    public static OnboardingTicketMatches Find(string reference, IEnumerable<NewHireRequestDraft> requests, IEnumerable<OnboardingJob> jobs)
    {
        if (AssetTicketEditsStore.StaffTicketUrl(reference) is null) return new([], []);
        var number = HappyFoxTicketImport.Normalize(reference);
        var forms = requests.Where(r => ReferenceFromSubject(r.Subject) == number).ToArray();
        var requestIds = forms.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var matchingJobs = jobs.Where(j => requestIds.Contains(j.EmailRequestId)
            || HappyFoxTicketImport.Normalize(j.Plan.TicketNumber) == number).ToArray();
        return new(forms, matchingJobs);
    }

    public static NewHireRequestDraft? ParseForm(string reference, string subject, string html, string text, DateTime received)
    {
        if (AssetTicketEditsStore.StaffTicketUrl(reference) is null || ReferenceFromSubject(subject) != HappyFoxTicketImport.Normalize(reference)) return null;
        return NewHireFormParser.TryParse(subject, html, text, HappyFoxReply.HelpDesk, received,
            "happyfox-onboarding-" + HappyFoxTicketImport.Normalize(reference), out var request) ? request : null;
    }

    public static Task<IReadOnlyList<NewHireRequestDraft>> ReadFormsAsync(string reference, TicketEmailFolder? folder)
    {
        var fragment = LoanerTicketMessage.SearchFragment(reference).Replace("'", "''");
        return OutlookLoanerTicketReply.ScanTicketMailAsync<NewHireRequestDraft>(folder,
            $"{OutlookLoanerTicketReply.SubjectProperty} LIKE '%{fragment}%'", 500, (item, _) =>
            {
                dynamic mail = item;
                var subject = (string)(mail.Subject ?? "");
                if (!HappyFoxReply.HelpDesk.Equals((string)mail.SenderEmailAddress, StringComparison.OrdinalIgnoreCase)
                    || !(subject.StartsWith("New ticket:", StringComparison.OrdinalIgnoreCase) || subject.StartsWith("Ticket created:", StringComparison.OrdinalIgnoreCase))
                    || ReferenceFromSubject(subject) != HappyFoxTicketImport.Normalize(reference)) return null;
                return ParseForm(reference, subject, (string)(mail.HTMLBody ?? ""), (string)(mail.Body ?? ""), (DateTime)mail.ReceivedTime);
            });
    }
}

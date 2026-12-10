using System.Text;
using System.Text.RegularExpressions;
using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Onboarding;

public static class ImportedManagerResolver
{
    private static string Clean(string value)=>Regex.Replace(value.Trim().Normalize(NormalizationForm.FormC),@"\s+"," ").ToUpperInvariant();
    public static AdUserInfo? Resolve(IAdService ad,string supervisor)
    {
        var text=Clean(supervisor);if(text.Length==0)return null;
        var matches=ad.ListAllPeople().Where(p=>Matches(p,text))
            .DistinctBy(p=>p.SamAccountName,StringComparer.OrdinalIgnoreCase).ToArray();
        if(matches.Length!=1||!matches[0].Enabled||string.IsNullOrWhiteSpace(matches[0].DistinguishedName))return null;
        var current=ad.GetUser(matches[0].SamAccountName);
        var match = matches[0];
        return current is { Enabled: true } &&
            current.DistinguishedName.Equals(match.DistinguishedName, StringComparison.OrdinalIgnoreCase) &&
            Clean(current.GivenName) == Clean(match.GivenName) && Clean(current.Surname) == Clean(match.Surname)
            ? current : null;
    }

    private static bool Matches(AdPersonInfo person, string text)
    {
        if (new[] { person.SamAccountName, person.Email, person.DisplayName, person.GivenName + " " + person.Surname,
            AdUserNaming.FormatName(person.Surname, person.GivenName) }.Any(value => Clean(value) == text)) return true;

        // Some AD records put a middle name in sn, while the display name puts it after the comma.
        // Use the full family name from the display and confirm it against sn before accepting the short form.
        var display = Clean(person.DisplayName).Split(',', StringSplitOptions.TrimEntries);
        if (display.Length != 2 || display[0].Length == 0) return false;
        var family = display[0];
        var surname = Clean(person.Surname);
        if (surname != family && !surname.EndsWith(" " + family, StringComparison.Ordinal)) return false;
        var first = Clean(person.GivenName).Split(' ')[0];
        if (first.Length == 0 || (display[1] != first && !display[1].StartsWith(first + " ", StringComparison.Ordinal))) return false;
        return text == first + " " + family || text == family + ", " + first;
    }
}

using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Onboarding;

public static class OnboardingGroupDefaults
{
    public const string Staff = "ExampleStaff";
    public const string DomainUsers = "Domain Users";
    private const string Domain = "DC=contoso,DC=local";
    private static readonly Dictionary<string, string[]> PrinterGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OU=Example Central"] = ["Central Printers"],
        ["OU=Example North"] = ["Example North Printers"],
        ["OU=Board Members,OU=Example North"] = ["Example North Printers"],
        ["OU=Accounting,OU=Example North"] = ["Example North Printers", "Accounting Printer"],
        ["OU=HR,OU=Example North"] = ["Example North Printers", "HR Team Printers"],
        ["OU=Example Youth Team,OU=Example North"] = ["Example North Printers", "Example North Example Youth Team"],
        ["OU=Example East"] = ["Example East Printers"],
        ["OU=Example West"] = ["Example West Printers"],
        ["OU=Example Region"] = ["Example Region Printers"],
        ["OU=ACM,OU=Example Annex,OU=Example Region"] = ["Example Region-ACM"],
        ["OU=ACT,OU=Example Annex,OU=Example Region"] = ["Example Region-ACT"],
        ["OU=ADMIN,OU=Example Annex,OU=Example Region"] = ["Example Region-Admin Printer"],
        ["OU=CCM,OU=Example Annex,OU=Example Region"] = ["Example Region-CCM"],
        ["OU=PROS,OU=Example Annex,OU=Example Region"] = ["Example Region-PROS"],
        ["OU=EXAMPLE YOUTH TEAM,OU=Example Annex,OU=Example Region"] = ["Annex Youth Group"],
        ["OU=Example South"] = ["Example South Printers"],
        ["OU=Example South Annex"] = ["Example South Annex Printers"]
    };

    public static IReadOnlyList<string> Printers(string? ou)
    {
        const string suffix = "," + OuPolicy.AllowedUserOuBaseDn;
        if (ou is null || !ou.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return [];
        return PrinterGroups.TryGetValue(ou[..^suffix.Length], out var printers) ? printers : [];
    }

    public static string[] IncludeDefaults(string? ou, IEnumerable<string> selected) =>
        selected.Concat([Staff, DomainUsers]).Concat(Printers(ou)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Bind automatic grants to the intended security groups, even if a CN also exists elsewhere.
    public static string? ExpectedGroupDn(string ou, string name)
    {
        if (name.Equals(Staff, StringComparison.OrdinalIgnoreCase)) return $"CN={Staff},OU=Groups,{Domain}";
        if (name.Equals(DomainUsers, StringComparison.OrdinalIgnoreCase)) return $"CN={DomainUsers},CN=Users,{Domain}";
        var printer = Printers(ou).FirstOrDefault(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));
        return printer is null ? null : $"CN={printer},OU=Printers,{Domain}";
    }
}

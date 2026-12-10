using System.Text.RegularExpressions;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core;

public sealed record PersonDevice(string DeviceName, string StatusKey, string StatusLabel, bool IsOffDomain = false);

/// <summary>Where a person on the All Staff tab came from.</summary>
public enum PersonSource
{
    /// <summary>AD hasn't been loaded (yet) - only the inventory is known.</summary>
    InventoryOnly,
    /// <summary>In both the inventory and AD.</summary>
    InventoryAndAd,
    /// <summary>In AD but nowhere in the inventory - never assigned a device (or never entered).</summary>
    AdOnly,
    /// <summary>In the inventory but no AD user matches (AD was loaded).</summary>
    InventoryNotInAd,
}

/// <summary>One person as seen across the whole inventory and AD: who they are and every real device
/// recorded against them. A person with no real device has "No Device".</summary>
public sealed record PersonSummary(
    string Username,
    string FirstName,
    string LastName,
    IReadOnlyList<PersonDevice> Devices,
    string CellPhone,
    string CellPhoneModel,
    bool IsAdDisabled = false)
{
    /// <summary>The user exists in the inventory but has no real device (only a "No PC" placeholder).</summary>
    public bool HasNoDevice => Devices.Count == 0 && Records.Count > 0;

    // IsAdDisabled: the person's AD account is disabled - the live AD value when AD is loaded, else
    // the "AD account disabled" flag AD Sync / Check AD stamped on their rows. Shown red.

    /// <summary>Their AD account, when AD was loaded and has them.</summary>
    public AdPersonInfo? Ad { get; init; }

    /// <summary>Every inventory row recorded against them (real devices and "No PC" placeholders).</summary>
    public IReadOnlyList<InventoryItem> Records { get; init; } = [];

    public PersonSource Source { get; init; } = PersonSource.InventoryOnly;

    /// <summary>True when any of their devices is on the Off Domain Laptops tab.</summary>
    public bool IsOffDomain => Devices.Any(d => d.IsOffDomain);

    /// <summary>The short category used by the All Staff tab's filter and Status column.</summary>
    public string Category { get; init; } = "";

    /// <summary>Why they have no active device, in plain words; empty when they have one in Device Inventory.</summary>
    public string Reason { get; init; } = "";
}

/// <summary>
/// The "People" view: the inventory (and, when supplied, every AD user) regrouped by person instead
/// of by device, without changing how anything is stored. Rows are grouped by Username; a row with
/// only a name joins the username group that has the same Last + First Name, else stands as its own
/// person. "No PC" placeholder rows give a person a presence but are not devices. AD users are then
/// matched in by account name (else by Last + First Name); an AD user nobody in the inventory
/// matches is still listed - those are the people with no device record at all.
/// </summary>
public static partial class PeopleView
{
    private static readonly string[] HiddenPeopleMarkers =
    [
        "MSOL", "$", "svc-", "test", "N/A", "AZUREADASSOC", "AZUREADSSOACC", "conference", "DVE",
        "front", "shared", "tech", "help", "ID MACHINE", "IDMACHINE", "krbtgt",
        "sharegate", "PROS", "Remote", "residential", "Room7", "server", "Example South",
        "Example South Annex", "doors", "Youth", "apartment treatment", "apartmenttreatment",
        "LegacyOrg Scan", "ExampleScan", "Example_Scan", "Example-Scan", "guest",
    ];
    private static readonly string[] HiddenPeoplePrefixes = ["Contoso", "IT"];

    /// <summary>People-list exclusions apply to identity fields only; device/phone/job fields
    /// do not hide a person. The underlying records and other inventory views are retained.</summary>
    public static bool IsVisiblePerson(PersonSummary person)
    {
        var identities = new List<string> { person.Username, person.FirstName, person.LastName, $"{person.FirstName} {person.LastName}", $"{person.LastName} {person.FirstName}" };
        if (person.Ad is { } ad)
        {
            identities.AddRange([ad.SamAccountName, ad.GivenName, ad.Surname, ad.DisplayName, $"{ad.GivenName} {ad.Surname}", $"{ad.Surname} {ad.GivenName}"]);
        }
        foreach (var record in person.Records)
        {
            identities.AddRange([record.Username, record.FirstName, record.LastName, $"{record.FirstName} {record.LastName}", $"{record.LastName} {record.FirstName}"]);
        }
        return !identities.Any(IsExcludedIdentity);
    }

    /// <summary>Exclude these accounts before the All Staff AD-pull results are returned/cached.
    /// Does not affect AD Sync, security lookups, or any AD account itself.</summary>
    public static bool IncludeInAdPeoplePull(AdPersonInfo ad) =>
        !new[] { ad.SamAccountName, ad.GivenName, ad.Surname, ad.DisplayName, $"{ad.GivenName} {ad.Surname}", $"{ad.Surname} {ad.GivenName}" }
            .Any(IsExcludedIdentity);

    private static bool IsExcludedIdentity(string value)
    {
        var name = Regex.Replace(value.Trim(), @"\s+", " ");
        return HiddenPeopleMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            || HiddenPeoplePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The ADFlagReason AD Sync / Check AD stamps on a row whose matched AD user is disabled.</summary>
    public const string AdDisabledFlag = "AD account disabled";

    public const string CategoryHasDevice = "Has device";
    public const string CategoryNoDevice = "No Device";
    public const string CategoryDevicesNotActive = "Devices not active";
    public const string CategoryNoRecord = "No inventory record";

    private sealed class Group
    {
        public string Username = "";
        public string FirstName = "";
        public string LastName = "";
        public string CellPhone = "";
        public string CellPhoneModel = "";
        public bool AdDisabledFlagged;
        public AdPersonInfo? Ad;
        public readonly List<InventoryItem> Records = [];
        public readonly List<PersonDevice> Devices = [];

        public void Absorb(InventoryItem item)
        {
            if (Username.Length == 0) { Username = item.Username.Trim(); }
            if (FirstName.Length == 0) { FirstName = item.FirstName.Trim(); }
            if (LastName.Length == 0) { LastName = item.LastName.Trim(); }
            if (CellPhone.Length == 0) { CellPhone = item["CellPhone"].Trim(); }
            if (CellPhoneModel.Length == 0) { CellPhoneModel = item["DeviceModel"].Trim(); }
            if (item.ADFlagReason == AdDisabledFlag) { AdDisabledFlagged = true; }
            if (!Records.Contains(item)) { Records.Add(item); }
            if (!InventorySchema.IsNoDevice(item.DeviceName))
            {
                var name = item.DeviceName.Trim();
                if (!Devices.Any(d => string.Equals(d.DeviceName, name, StringComparison.OrdinalIgnoreCase) && d.StatusKey == item.Status))
                {
                    var label = InventorySchema.Statuses.FirstOrDefault(s => s.Key == item.Status)?.Label ?? item.Status;
                    var loanerLabel = InventoryManager.Core.Transfer.LoanerAssignment.Label(item);
                    if (loanerLabel.Length > 0) label += " — " + loanerLabel;
                    Devices.Add(new PersonDevice(name, item.Status, label, item["Domain"].Trim() == "Off-Domain"));
                }
            }
        }
    }

    private static string NameKey(InventoryItem item) => NameKey(item.LastName, item.FirstName);

    private static string NameKey(string last, string first) => $"{last.Trim()}|{first.Trim()}".ToLowerInvariant();

    /// <summary>
    /// True when the person has at least one record on the Device Inventory tab or the Off Domain Laptops tab - a
    /// record with Status Current (it shows on Device Inventory, or on Off Domain Laptops when its Domain is
    /// Off-Domain), or any Off-Domain record that isn't a server. Used to limit the cell phone import to those
    /// people (Maintainer, 2026-10-19: "matched to everyone who's in Device Inventory and OffDomain. Anything
    /// outside of those two tabs people can be left out").
    /// </summary>
    public static bool IsInCurrentOrOffDomain(PersonSummary person) =>
        person.Records.Any(r => r.Status == "Current" || (r["Domain"].Trim() == "Off-Domain" && r.Status != "Servers"));

    public static IReadOnlyList<PersonSummary> Build(IEnumerable<InventoryItem> items, IReadOnlyList<AdPersonInfo>? adPeople = null)
    {
        var rows = items.Where(i => !i.IsSharedGeneric && UserHasSomeone(i)).ToList();
        var groups = new Dictionary<string, Group>();
        var byName = new Dictionary<string, Group>();

        foreach (var item in rows.Where(i => i.Username.Trim().Length > 0))
        {
            var key = "u:" + item.Username.Trim().ToLowerInvariant();
            if (!groups.TryGetValue(key, out var group))
            {
                group = new Group();
                groups[key] = group;
            }
            group.Absorb(item);
        }
        foreach (var group in groups.Values)
        {
            var nameKey = NameKey(group.LastName, group.FirstName);
            if (nameKey != "|")
            {
                byName.TryAdd(nameKey, group);
            }
        }

        foreach (var item in rows.Where(i => i.Username.Trim().Length == 0))
        {
            var nameKey = NameKey(item);
            if (!byName.TryGetValue(nameKey, out var group))
            {
                group = new Group();
                groups["n:" + nameKey + "#" + groups.Count] = group;
                byName[nameKey] = group;
            }
            group.Absorb(item);
        }

        var adLoaded = adPeople is not null;
        if (adPeople is not null)
        {
            MergeAd(adPeople, groups, byName);
        }

        return groups.Values
            .Select(g => ToSummary(g, adLoaded))
            .OrderBy(p => p.LastName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.FirstName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>IT service / system accounts (the "System Apps" OU and its sub-OUs, e.g. System Apps  IT -
    /// iPad logins, calendars, ADsync, ...) are not people. An AD user like that with no inventory record is left
    /// off the All Staff tab (Maintainer, 2026-10-19). Nothing in AD changes - it is only hidden from this list.</summary>
    public static bool IsServiceAccount(AdPersonInfo ad) =>
        ad.OuPath.Contains("System Apps", StringComparison.OrdinalIgnoreCase);

    private static void MergeAd(IReadOnlyList<AdPersonInfo> adPeople, Dictionary<string, Group> groups, Dictionary<string, Group> byName)
    {
        // Pass 1: by account name. Pass 2: AD users still unmatched try a name-only inventory group
        // (same Last + First). Whatever is left becomes an AD-only person.
        var unmatched = new List<AdPersonInfo>();
        foreach (var ad in adPeople)
        {
            if (groups.TryGetValue("u:" + ad.SamAccountName.Trim().ToLowerInvariant(), out var group) && group.Ad is null)
            {
                group.Ad = ad;
            }
            else
            {
                unmatched.Add(ad);
            }
        }
        foreach (var ad in unmatched)
        {
            if (IsServiceAccount(ad))
            {
                continue;
            }
            var nameKey = NameKey(ad.Surname, ad.GivenName);
            if (nameKey != "|" && byName.TryGetValue(nameKey, out var group) && group.Ad is null && group.Username.Length == 0)
            {
                group.Ad = ad;
                group.Username = ad.SamAccountName;
                continue;
            }
            groups["a:" + ad.SamAccountName.Trim().ToLowerInvariant() + "#" + groups.Count] = new Group
            {
                Username = ad.SamAccountName,
                FirstName = ad.GivenName,
                LastName = ad.Surname,
                Ad = ad,
            };
        }
    }

    private static PersonSummary ToSummary(Group g, bool adLoaded)
    {
        var first = g.FirstName;
        var last = g.LastName;
        if (g.Ad is { } ad)
        {
            if (first.Length == 0) { first = ad.GivenName; }
            if (last.Length == 0) { last = ad.Surname; }
            if (first.Length == 0 && last.Length == 0) { last = ad.DisplayName.Length > 0 ? ad.DisplayName : ad.SamAccountName; }
        }

        var source = !adLoaded ? PersonSource.InventoryOnly
            : g.Ad is null ? PersonSource.InventoryNotInAd
            : g.Records.Count == 0 ? PersonSource.AdOnly
            : PersonSource.InventoryAndAd;
        var adDisabled = g.Ad is not null ? !g.Ad.Enabled : g.AdDisabledFlagged;
        var (category, reason) = Explain(g, source, adDisabled);

        return new PersonSummary(g.Username, first, last, g.Devices, g.CellPhone, g.CellPhoneModel, adDisabled)
        {
            Ad = g.Ad,
            Records = g.Records,
            Source = source,
            Category = category,
            Reason = reason,
        };
    }

    private static (string Category, string Reason) Explain(Group g, PersonSource source, bool adDisabled)
    {
        var disabledPrefix = adDisabled ? "Their AD account is disabled. " : "";
        if (g.Devices.Any(d => d.StatusKey == "Current"))
        {
            return (CategoryHasDevice, "");
        }
        if (g.Devices.Count > 0)
        {
            var where = string.Join(", ", g.Devices.Select(d => d.StatusLabel).Distinct());
            return (CategoryDevicesNotActive, $"{disabledPrefix}None of their devices is in active use - all are in: {where}.");
        }
        if (g.Records.Count > 0)
        {
            return (CategoryNoDevice, $"{disabledPrefix}They are in the inventory as 'No Device' (a \"No PC\" record) - their device was disabled or returned and nothing new was assigned, or they never got one.");
        }
        // No inventory record at all: AD only. Say what AD can tell us about who they are.
        var hint = AdHint(g.Ad);
        return (CategoryNoRecord, $"{disabledPrefix}Not in the inventory at all - no device has ever been recorded for them.{(hint.Length > 0 ? " " + hint : "")}");
    }

    [GeneratedRegex(@"intern|student|volunteer|temp\b|temporary|contractor|consultant|vendor|trainee|extern|fellow|per diem", RegexOptions.IgnoreCase)]
    private static partial Regex TempWorkerRegex();

    [GeneratedRegex(@"service|svc|shared|mailbox|room|resource|equipment|test|noreply|no-reply|scanner|printer|admin|system apps|ipad", RegexOptions.IgnoreCase)]
    private static partial Regex NonPersonRegex();

    /// <summary>Clues from the AD account about why someone might legitimately have no device - an
    /// intern/student/temp, or an account that isn't a person at all.</summary>
    public static string AdHint(AdPersonInfo? ad)
    {
        if (ad is null) { return ""; }
        var text = $"{ad.Title} | {ad.Department} | {ad.Description} | {ad.OuPath}";
        var temp = TempWorkerRegex().Match(text);
        if (temp.Success)
        {
            return $"Looks like a temporary/intern-type account (matches \"{temp.Value}\" in their title, department, description or OU).";
        }
        var other = NonPersonRegex().Match($"{ad.Description} | {ad.OuPath} | {ad.SamAccountName}");
        if (other.Success)
        {
            return $"Might not be a person (matches \"{other.Value}\" in the account name, description or OU).";
        }
        return "";
    }

    private static bool UserHasSomeone(InventoryItem item) =>
        !string.IsNullOrWhiteSpace(item.Username)
        || !string.IsNullOrWhiteSpace(item.FirstName)
        || !string.IsNullOrWhiteSpace(item.LastName);
}

using InventoryManager.Core.Models;

namespace InventoryManager.Core.CellPhones;

/// <summary>Where a person's phone number gets written.</summary>
public enum CellPhoneTargetKind
{
    /// <summary>On one of their real devices in Device Inventory (the phone number lives on a device row).</summary>
    CurrentDevice,
    /// <summary>On their existing "No PC" (No Device) record.</summary>
    ExistingNoDeviceRecord,
    /// <summary>They have no suitable record, so a new "No PC" record is created for them.</summary>
    NewNoDeviceRecord,
}

/// <summary>One CSV row matched to exactly one person, and the record that will receive the number.</summary>
public sealed record CellPhonePersonMatch(CellPhoneCsvRow CsvRow, PersonSummary Person, CellPhoneTargetKind TargetKind, InventoryItem? TargetRow)
{
    /// <summary>What the operator sees in the "Updates" column.</summary>
    public string TargetDescription => TargetKind switch
    {
        CellPhoneTargetKind.CurrentDevice => $"Device {TargetRow!.DeviceName}",
        CellPhoneTargetKind.ExistingNoDeviceRecord => "Their No Device record",
        _ => "New No Device record",
    };

    public string CurrentNumber => TargetRow?["CellPhone"] ?? "";
    public string CurrentModel => TargetRow?["DeviceModel"] ?? "";

    /// <summary>True when applying would change nothing (same number, and the CSV model is blank or the same).</summary>
    public bool IsNoChange =>
        TargetRow is not null
        && CellPhonePersonMatcher.SameNumber(CurrentNumber, CsvRow.WirelessNumber)
        && (string.IsNullOrWhiteSpace(CsvRow.DeviceModel) || string.Equals(CurrentModel.Trim(), CsvRow.DeviceModel.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the record already has a DIFFERENT number that applying would overwrite.</summary>
    public bool OverwritesDifferentNumber =>
        TargetRow is not null
        && !string.IsNullOrWhiteSpace(CurrentNumber)
        && !CellPhonePersonMatcher.SameNumber(CurrentNumber, CsvRow.WirelessNumber);
}

/// <summary>One CSV row whose name fits more than one person.</summary>
public sealed record CellPhonePersonAmbiguity(CellPhoneCsvRow CsvRow, IReadOnlyList<PersonSummary> Candidates);

public sealed record CellPhonePersonMatchResult(
    IReadOnlyList<CellPhonePersonMatch> Matched,
    IReadOnlyList<CellPhonePersonAmbiguity> Ambiguous,
    IReadOnlyList<CellPhoneCsvRow> Unmatched);

/// <summary>
/// Matches carrier device-report rows to PEOPLE (the All Staff tab's list: everyone in the inventory plus
/// everyone in AD once loaded) instead of to device rows, so someone with no device - No Device, devices
/// that are all disabled, or no inventory record at all - can still be given their phone number
/// (Maintainer, 2026-10-19: "when I import the cellphone numbers they're matched to the users"). The
/// name rule is the same as before: every split point of the CSV's free-text name is tried as a
/// (First, Last) pair against the people's real names, plus "Last, First" when the CSV has a comma.
/// </summary>
public static class CellPhonePersonMatcher
{
    public static CellPhonePersonMatchResult Match(IReadOnlyList<CellPhoneCsvRow> csvRows, IReadOnlyList<PersonSummary> people)
    {
        var matched = new List<CellPhonePersonMatch>();
        var ambiguous = new List<CellPhonePersonAmbiguity>();
        var unmatched = new List<CellPhoneCsvRow>();

        foreach (var row in csvRows)
        {
            var candidates = FindCandidates(row.RawUserName, people);
            if (candidates.Count == 1)
            {
                matched.Add(Resolve(row, candidates[0]));
            }
            else if (candidates.Count > 1)
            {
                ambiguous.Add(new CellPhonePersonAmbiguity(row, candidates));
            }
            else
            {
                unmatched.Add(row);
            }
        }
        return new CellPhonePersonMatchResult(matched, ambiguous, unmatched);
    }

    /// <summary>Decides which record receives the number for this person: a row that already holds a
    /// number (so it is updated in place), else a real device in Device Inventory, else their No Device
    /// record, else a new No Device record. Never a disabled/stock device - Clear Assignment would wipe it.</summary>
    public static CellPhonePersonMatch Resolve(CellPhoneCsvRow row, PersonSummary person)
    {
        var current = person.Records
            .Where(r => r.Status == "Current" && !InventorySchema.IsNoDevice(r.DeviceName))
            .OrderBy(r => r.Id)
            .ToList();
        var noDevice = person.Records
            .Where(r => (r.Status == "Current" || r.Status == InventorySchema.PeopleOnlyStatus) && InventorySchema.IsNoDevice(r.DeviceName))
            .OrderBy(r => r.Id)
            .ToList();

        var withNumber = current.Concat(noDevice).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r["CellPhone"]));
        if (withNumber is not null)
        {
            return new CellPhonePersonMatch(row, person, InventorySchema.IsNoDevice(withNumber.DeviceName) ? CellPhoneTargetKind.ExistingNoDeviceRecord : CellPhoneTargetKind.CurrentDevice, withNumber);
        }
        if (current.Count > 0)
        {
            return new CellPhonePersonMatch(row, person, CellPhoneTargetKind.CurrentDevice, current[0]);
        }
        if (noDevice.Count > 0)
        {
            return new CellPhonePersonMatch(row, person, CellPhoneTargetKind.ExistingNoDeviceRecord, noDevice[0]);
        }
        return new CellPhonePersonMatch(row, person, CellPhoneTargetKind.NewNoDeviceRecord, null);
    }

    /// <summary>Writes the number (and the model, only when the CSV has one) to the target record,
    /// creating the person's No Device record in <paramref name="items"/> when they had none. Returns
    /// the record that was updated.</summary>
    public static InventoryItem Apply(CellPhonePersonMatch match, List<InventoryItem> items)
    {
        var target = match.TargetRow;
        if (target is null)
        {
            var person = match.Person;
            // Two CSV lines for the same person, or a record created a moment ago, must not make a second one.
            target = items.FirstOrDefault(i => (i.Status == "Current" || i.Status == InventorySchema.PeopleOnlyStatus) && InventorySchema.IsNoDevice(i.DeviceName)
                && ((person.Username.Length > 0 && string.Equals(i.Username.Trim(), person.Username, StringComparison.OrdinalIgnoreCase))
                    || (person.Username.Length == 0 && Same(i.FirstName, person.FirstName) && Same(i.LastName, person.LastName))));
        }
        if (target is null)
        {
            var person = match.Person;
            target = new InventoryItem
            {
                Id = InventorySchema.GetNextId(items),
                Status = "Current",
                DeviceName = InventorySchema.NoDevicePlaceholder,
                Username = person.Username,
                FirstName = person.FirstName,
                LastName = person.LastName,
            };
            items.Add(target);
        }
        target["CellPhone"] = match.CsvRow.WirelessNumber;
        if (!string.IsNullOrWhiteSpace(match.CsvRow.DeviceModel))
        {
            target["DeviceModel"] = match.CsvRow.DeviceModel;
        }
        return target;
    }

    /// <summary>Phone numbers compared by digits only, ignoring a leading US country code.</summary>
    public static bool SameNumber(string a, string b)
    {
        static string Digits(string s)
        {
            var d = new string(s.Where(char.IsDigit).ToArray());
            return d.Length == 11 && d[0] == '1' ? d[1..] : d;
        }
        var da = Digits(a);
        return da.Length > 0 && da == Digits(b);
    }

    private static List<PersonSummary> FindCandidates(string rawName, IReadOnlyList<PersonSummary> people)
    {
        var pairs = NamePairs(rawName);
        if (pairs.Count == 0)
        {
            return [];
        }
        var result = new List<PersonSummary>();
        foreach (var person in people)
        {
            if (PersonNames(person).Any(n => pairs.Any(p => Same(n.First, p.First) && Same(n.Last, p.Last))))
            {
                result.Add(person);
            }
        }
        return result;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Every (First, Last) reading of the CSV name: "Last, First" if it has a comma, else each split of its words.</summary>
    private static List<(string First, string Last)> NamePairs(string rawName)
    {
        var pairs = new List<(string, string)>();
        var comma = rawName.IndexOf(',');
        if (comma >= 0)
        {
            var last = rawName[..comma].Trim();
            var first = rawName[(comma + 1)..].Trim();
            if (last.Length > 0 && first.Length > 0)
            {
                pairs.Add((first, last));
            }
            return pairs;
        }
        var tokens = rawName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var splitAt = 1; splitAt < tokens.Length; splitAt++)
        {
            pairs.Add((string.Join(' ', tokens[..splitAt]), string.Join(' ', tokens[splitAt..])));
        }
        return pairs;
    }

    /// <summary>The names a person goes by: the merged inventory/AD name, and the AD account's own given name / surname.</summary>
    private static IEnumerable<(string First, string Last)> PersonNames(PersonSummary person)
    {
        yield return (person.FirstName, person.LastName);
        if (person.Ad is { } ad && (ad.GivenName.Length > 0 || ad.Surname.Length > 0))
        {
            yield return (ad.GivenName, ad.Surname);
        }
    }
}

using InventoryManager.Core.Models;

namespace InventoryManager.Core;

/// <summary>
/// Direct port of InventoryManager.ps1's $script:FieldDefs and $script:Statuses. Order here is
/// the display order in the grid and the Add/Edit dialog, same as there - keep it that way when
/// adding fields.
/// </summary>
public static class InventorySchema
{
    public const string PeopleOnlyStatus = "People";
    public static readonly IReadOnlyList<FieldDefinition> FieldDefs =
    [
        new FieldDefinition { Key = "AssetDetails", Label = "Asset Details", Type = FieldType.Text, Hidden = true },
        new FieldDefinition { Key = "DeviceName", Label = "Device Name", Type = FieldType.Text, Aliases = ["Device"] },
        new FieldDefinition { Key = "DeviceUse", Label = "Device use", Type = FieldType.Dropdown, Options = ["Assigned user", "Shared / generic"], Default = "Assigned user", Hidden = true },
        new FieldDefinition { Key = "LastName", Label = "Last Name", Type = FieldType.Text },
        new FieldDefinition { Key = "FirstName", Label = "First Name", Type = FieldType.Text },
        new FieldDefinition { Key = "StaffType", Label = "Staff Type", Type = FieldType.Dropdown, Options = ["", "Regular Staff", "Consultant", "Intern"] },
        new FieldDefinition { Key = "Model", Label = "Model", Type = FieldType.Text },
        new FieldDefinition { Key = "SerialNumber", Label = "Serial #", Type = FieldType.Text, Aliases = ["Serial"] },
        new FieldDefinition { Key = "Domain", Label = "Domain", Type = FieldType.Dropdown, Options = ["CONTOSO", "Off-Domain"], Default = "CONTOSO", Aliases = ["Domain?"] },
        new FieldDefinition { Key = "ESET", Label = "ESET", Type = FieldType.Dropdown, Options = ["Installed", "Not installed"], Default = "Installed", Aliases = ["ESET on Laptop?"] },
        new FieldDefinition { Key = "AdminProfile", Label = "Admin Profile", Type = FieldType.Dropdown, Options = ["ExampleAdmin", "LegacyAdmin", "Other"], Default = "ExampleAdmin" },
        new FieldDefinition { Key = "Splashtop", Label = "Splashtop", Type = FieldType.Dropdown, Options = ["Yes", "No"], Default = "Yes", Aliases = ["Splashtop installed?"] },
        new FieldDefinition { Key = "Docking", Label = "Docking", Type = FieldType.Dropdown, Options = ["Yes", "No"], Default = "No" },
        new FieldDefinition { Key = "SecondMonitor", Label = "2nd Monitor", Type = FieldType.Dropdown, Options = ["Yes", "No"], Default = "No", Aliases = ["2nd screen"] },
        new FieldDefinition { Key = "PortableMonitor", Label = "Portable Mon.", Type = FieldType.Dropdown, Options = ["Yes", "No"], Default = "No", Aliases = ["Portable screen"] },
        new FieldDefinition { Key = "Topaz", Label = "Topaz", Type = FieldType.Dropdown, Options = ["Yes", "No"], Default = "No" },
        new FieldDefinition { Key = "CellPhone", Label = "Cellphone #", Type = FieldType.Text, Aliases = ["Wireless Number"] },
        new FieldDefinition { Key = "DeviceModel", Label = "Device Model", Type = FieldType.DynamicDropdown, Aliases = ["Mobile Device Model"] },
        new FieldDefinition { Key = "Description", Label = "Description", Type = FieldType.Text, SyncToAd = true },
        new FieldDefinition { Key = "Username", Label = "Username", Type = FieldType.Text, ReadOnly = true },
    ];

    /// <summary>FieldDefs minus Hidden ones - what the Add/Edit dialog, search, and CSV export show.</summary>
    public static readonly IReadOnlyList<FieldDefinition> VisibleFieldDefs =
        FieldDefs.Where(f => !f.Hidden).ToList();

    /// <summary>
    /// The small subset of fields shown as grid columns, in display order, with a grid-only header
    /// override where it differs from the field's normal Label. Everything else - every other
    /// field, plus Id/Status/ADFlagReason/ADComputerDisabled/ADComputerNotFound/IgnoreHighlight -
    /// stays out of the grid entirely; the full record is still visible via double-click/right-
    /// click Edit, which uses VisibleFieldDefs and every field's normal Label unchanged.
    /// </summary>
    public static readonly IReadOnlyList<(string Key, string Header)> GridColumns =
    [
        // Device first, then the person assigned to it (Maintainer, 2026-10-19: "the inventory should
        // be device based - the device is assigned to the user, not the other way around").
        ("DeviceName", "Device"),
        ("LoanerStatus", "Loaner / repair"),
        ("Model", "Device Model"),
        ("SerialNumber", "Serial #"),
        ("Domain", "Domain"),
        ("ESET", "ESET Profile"),
        ("Splashtop", "Splashtop"),
        ("FirstName", "First Name"),
        ("LastName", "Last Name"),
        ("CellPhone", "Cellphone #"),
        ("DeviceModel", "Cellphone Model"),
        ("Description", "Description"),
        ("Username", "Username"),
    ];

    /// <summary>Servers tab columns (Maintainer, 2026-10-19): a server has no assignee, phone or serial
    /// to track here - just Device, Domain, ESET Profile and Description.</summary>
    public static readonly IReadOnlyList<(string Key, string Header)> ServerGridColumns =
    [
        ("DeviceName", "Device"),
        ("Domain", "Domain"),
        ("ESET", "ESET Profile"),
        ("Description", "Description"),
    ];

    /// <summary>Disabled Devices tab columns (Maintainer, 2026-10-19): the device and its hardware/management
    /// details only - no assignee, phone or username, since a disabled device is no longer assigned.</summary>
    public static readonly IReadOnlyList<(string Key, string Header)> DisabledDevicesGridColumns =
    [
        ("DeviceName", "Device"),
        ("Model", "Device Model"),
        ("SerialNumber", "Serial #"),
        ("Domain", "Domain"),
        ("ESET", "ESET Profile"),
        ("Splashtop", "Splashtop"),
        ("Description", "Description"),
    ];

    /// <summary>Repair tracking omits endpoint management columns.</summary>
    public static readonly IReadOnlyList<(string Key, string Header)> RepairGridColumns =
        [.. GridColumns.Where(column => column.Key is not "ESET" and not "Splashtop" and not "Description"),
            ("RepairProblem", "Reported problem"), ("PlannedRepairs", "Repairs planned / in progress"), ("RepairTicket", "Repair ticket")];

    /// <summary>The grid columns for each tab, with shorter lists for servers, disabled devices and repairs.</summary>
    public static IReadOnlyList<(string Key, string Header)> GridColumnsFor(string statusKey) =>
        statusKey switch
        {
            "Servers" => ServerGridColumns,
            "DisabledDevices" => DisabledDevicesGridColumns,
            "Limbo" => RepairGridColumns,
            _ => GridColumns,
        };

    public static readonly IReadOnlyList<InventoryStatus> Statuses =
    [
        new InventoryStatus("Current", "Device Inventory"),
        new InventoryStatus("Limbo", "Loaners & Repairs"),
        new InventoryStatus("ITStock", "IT Stock"),
        new InventoryStatus("DisabledDevices", "Disabled Devices"),
        // Maintainer, 2026-09-24: "so I can separate the servers from the list of
        // computers/items" - deliberately exempt from the automatic AD enable/disable +
        // Disabled-Computers-OU-relocation that every other Move to/from triggers (see
        // MainForm.MoveSelectedItems) - "the items are not in Device Inventory... they should
        // not be affected." A server's AD lifecycle isn't tied to a person the way a laptop's is.
        new InventoryStatus("Servers", "Servers"),
        // Backing records for people without equipment, exposed through the derived All Staff tab.
        new InventoryStatus(PeopleOnlyStatus, "All Staff"),
    ];

    /// <summary>Statuses kept in the data model (labels, old records, tests) but with no tab and no
    /// "Move to" / import target in the UI. IT Stock was hidden 2026-10-19 (Maintainer: "get rid of the IT stock
    /// tab and anything that can be linked to it. Hide it all"); it held no records at the time. To bring it
    /// back, remove "ITStock" from this set.</summary>
    public static readonly IReadOnlySet<string> HiddenStatusKeys = new HashSet<string>(StringComparer.Ordinal) { "ITStock", PeopleOnlyStatus };

    /// <summary>The statuses the UI shows as tabs, Move to targets and import targets.</summary>
    public static IReadOnlyList<InventoryStatus> VisibleStatuses { get; } = Statuses.Where(s => !HiddenStatusKeys.Contains(s.Key)).ToList();

    /// <summary>Synthetic Device Name for an assigned-user-only row (CSV import, Users with no
    /// Devices import). It is NOT a computer name - every AD computer lookup must treat it the same
    /// as a blank Device Name. Before 2026-10-01 AD Sync looked "No PC" up as a real computer, moved
    /// 153 freshly-imported placeholder rows to Computer Not in AD, and the resulting per-row audit
    /// mirror wrote to 146 AD accounts' Notes (service and admin accounts included).</summary>
    public const string NoDevicePlaceholder = "No PC";

    /// <summary>True for a Device Name that doesn't name a real computer: blank, or the
    /// <see cref="NoDevicePlaceholder"/>.</summary>
    public static bool IsNoDevice(string? deviceName) =>
        string.IsNullOrWhiteSpace(deviceName) ||
        string.Equals(deviceName.Trim(), NoDevicePlaceholder, StringComparison.OrdinalIgnoreCase);

    public static string GetFieldDefault(FieldDefinition field) =>
        field.Type == FieldType.Dropdown ? field.Default : "";

    /// <summary>
    /// Live options for a DynamicDropdown field - whatever values already exist in the inventory
    /// right now, not a fixed list, so it grows on its own as new ones get typed in.
    /// </summary>
    public static IReadOnlyList<string> GetDistinctFieldValues(IEnumerable<InventoryItem> items, string fieldKey)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var value = item[fieldKey].Trim();
            if (!string.IsNullOrWhiteSpace(value))
            {
                set.Add(value);
            }
        }
        return set.ToList();
    }

    public static int GetNextId(IEnumerable<InventoryItem> items)
    {
        var ids = items.Select(i => i.Id).ToList();
        return ids.Count == 0 ? 1 : ids.Max() + 1;
    }
}

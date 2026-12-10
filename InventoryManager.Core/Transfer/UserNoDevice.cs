using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public sealed record NoDeviceResult(InventoryItem NoDeviceRow, bool Created);

/// <summary>
/// "No Device" - a person who still exists but whose device has been taken away. Maintainer, 2026-10-14:
/// disabling a device should not disable (or lose track of) the user attached to it; if the user
/// isn't being given a new device right away they go into No Device. No Device is represented the way the
/// app already represents a user with no computer: a Device Inventory row whose Device Name is the
/// "No PC" placeholder (<see cref="InventorySchema.NoDevicePlaceholder"/>), so every existing
/// feature (AD Sync, CSV import, the All Staff tab) already understands it.
/// <para>Pure inventory-side logic - this never touches Active Directory. The caller disables the
/// computer; this only splits the person off the device row.</para>
/// </summary>
public static class UserNoDevice
{
    /// <summary>True when the row carries anything that belongs to an assignment: a person (Username /
    /// First / Last Name), their Cellphone # or Cellphone Model, or the assignee Description.</summary>
    public static bool HasAssignmentData(InventoryItem item) =>
        HasAssignedUser(item)
        || !string.IsNullOrWhiteSpace(item["CellPhone"])
        || !string.IsNullOrWhiteSpace(item["DeviceModel"])
        || (!string.IsNullOrWhiteSpace(item.Description) && !IsDisabledNote(item.Description));

    /// <summary>A "Disabled per ticket # ..." description is the record of why the device was disabled,
    /// not part of who had it - Clear Assignment keeps it (Maintainer, 2026-10-19).</summary>
    public static bool IsDisabledNote(string? description) =>
        (description ?? "").TrimStart().StartsWith("Disabled per", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// "Clear Assignment" (Maintainer, 2026-10-19): empties everything that says who has this device -
    /// Username, First Name, Last Name, Cellphone #, Cellphone Model, Description (and the AD user flag
    /// that belonged to that person) - except a Description that starts with "Disabled per", which is
    /// kept as the record of why the device was disabled. The device itself - name, model, serial, domain, ESET, Splashtop,
    /// status - is untouched. Unlike <see cref="MoveUserToNoDevice"/> the person is NOT kept anywhere:
    /// this just wipes the assignment. Returns false when there was nothing to clear.
    /// </summary>
    public static bool ClearAssignment(InventoryItem item)
    {
        if (!HasAssignmentData(item) && string.IsNullOrEmpty(item.ADFlagReason))
        {
            return false;
        }
        item.Username = "";
        item.FirstName = "";
        item.LastName = "";
        if (!IsDisabledNote(item.Description))
        {
            item.Description = "";
        }
        item["CellPhone"] = "";
        item["DeviceModel"] = "";
        item.ADFlagReason = "";
        return true;
    }

    /// <summary>
    /// Clear Assignment for someone who is STILL EMPLOYED (their AD account is enabled) - Maintainer, 2026-10-19:
    /// after Clear Assignment wiped 31 working people's names and phone numbers along with their old
    /// laptops. The device is cleared exactly as <see cref="ClearAssignment"/> does (a "Disabled per..."
    /// Description stays), but the PERSON - Username, name, Cellphone # and model - is first moved onto their
    /// No Device record (reused if they have one, created otherwise), the same as Disable Device does. A row
    /// with nobody on it, or a No PC row itself, just gets the plain clear.
    /// </summary>
    public static bool ClearAssignmentKeepingPerson(List<InventoryItem> items, InventoryItem deviceRow)
    {
        if (InventorySchema.IsNoDevice(deviceRow.DeviceName) || !HasAssignedUser(deviceRow))
        {
            return ClearAssignment(deviceRow);
        }
        var keptDescription = IsDisabledNote(deviceRow.Description) ? deviceRow.Description : "";
        MoveUserToNoDevice(items, deviceRow);
        deviceRow.Description = keptDescription;
        return true;
    }

    /// <summary>True when the row has anyone attached to it (a linked Username, or just a name).</summary>
    public static bool HasAssignedUser(InventoryItem item) =>
        !string.IsNullOrWhiteSpace(item.Username)
        || !string.IsNullOrWhiteSpace(item.FirstName)
        || !string.IsNullOrWhiteSpace(item.LastName);

    /// <summary>
    /// Moves the person off <paramref name="deviceRow"/> into a "No PC" row (reusing one that already
    /// exists for them, adding a new one otherwise) and clears the person's details from the device
    /// row. What belongs to the PERSON - name, Username, Cellphone # and Cellphone Model, the same set
    /// Transfer User moves - goes with them; the device keeps its hardware fields. The device row's
    /// Description is cleared too (it described the assignee), exactly as a transfer does.
    /// </summary>
    public static NoDeviceResult MoveUserToNoDevice(List<InventoryItem> items, InventoryItem deviceRow)
    {
        if (InventorySchema.IsNoDevice(deviceRow.DeviceName))
        {
            throw new ArgumentException("This row is already a no-device row - the user is already with No Device.", nameof(deviceRow));
        }
        if (!HasAssignedUser(deviceRow))
        {
            throw new ArgumentException("This device has no user attached.", nameof(deviceRow));
        }

        var username = deviceRow.Username.Trim();
        var firstName = deviceRow.FirstName.Trim();
        var lastName = deviceRow.LastName.Trim();
        var cellPhone = deviceRow["CellPhone"];
        var cellPhoneModel = deviceRow["DeviceModel"];
        var staffType = deviceRow["StaffType"];

        var existing = items.FirstOrDefault(i =>
            !ReferenceEquals(i, deviceRow)
            && InventorySchema.IsNoDevice(i.DeviceName)
            && SamePerson(i, username, firstName, lastName));

        InventoryItem noDeviceRow;
        bool created;
        if (existing is not null)
        {
            noDeviceRow = existing;
            created = false;
            if (string.IsNullOrWhiteSpace(noDeviceRow["CellPhone"]))
            {
                noDeviceRow["CellPhone"] = cellPhone;
            }
            if (string.IsNullOrWhiteSpace(noDeviceRow["DeviceModel"]))
            {
                noDeviceRow["DeviceModel"] = cellPhoneModel;
            }
        }
        else
        {
            noDeviceRow = new InventoryItem
            {
                Id = InventorySchema.GetNextId(items),
                Status = "Current",
                DeviceName = InventorySchema.NoDevicePlaceholder,
                Username = username,
                FirstName = firstName,
                LastName = lastName,
            };
            noDeviceRow["CellPhone"] = cellPhone;
            noDeviceRow["DeviceModel"] = cellPhoneModel;
            items.Add(noDeviceRow);
            created = true;
        }

        noDeviceRow["StaffType"] = staffType;
        deviceRow["StaffType"] = "";
        deviceRow.Username = "";
        deviceRow.FirstName = "";
        deviceRow.LastName = "";
        deviceRow.Description = "";
        deviceRow["CellPhone"] = "";
        deviceRow["DeviceModel"] = "";
        deviceRow.ADFlagReason = "";
        return new NoDeviceResult(noDeviceRow, created);
    }

    private static bool SamePerson(InventoryItem row, string username, string firstName, string lastName)
    {
        if (username.Length > 0 && row.Username.Trim().Length > 0)
        {
            return string.Equals(row.Username.Trim(), username, StringComparison.OrdinalIgnoreCase);
        }
        return lastName.Length > 0
            && string.Equals(row.LastName.Trim(), lastName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(row.FirstName.Trim(), firstName, StringComparison.OrdinalIgnoreCase);
    }
}

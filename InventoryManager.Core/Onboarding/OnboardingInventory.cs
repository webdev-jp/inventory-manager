using InventoryManager.Core.Models;
namespace InventoryManager.Core.Onboarding;

public static class OnboardingInventory
{
    public static InventoryItem Upsert(List<InventoryItem> items, OnboardingRequest request, OnboardingResult result, IReadOnlyDictionary<string, string> deviceFields)
    {
        var name = request.NoLaptopRequired ? InventorySchema.NoDevicePlaceholder : request.ComputerName;
        var row = items.FirstOrDefault(i => request.NoLaptopRequired
            ? InventorySchema.IsNoDevice(i.DeviceName) && string.Equals(i.Username, request.SamAccountName, StringComparison.OrdinalIgnoreCase)
            : string.Equals(i.DeviceName.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new InventoryItem { Id = InventorySchema.GetNextId(items), DeviceName = name };
            items.Add(row);
        }
        row.Status = request.NoLaptopRequired ? InventorySchema.PeopleOnlyStatus : "Current";
        row.Username = result.CreatedUser.SamAccountName;
        row.FirstName = request.FirstName;
        row.LastName = request.LastName;
        row.Description = $"{result.FullName}***";
        row.ADFlagReason = row.ADComputerDisabled = "";
        row.ADComputerNotFound = request.NoLaptopRequired || request.ComputerFoundInAd ? "" : "No matching AD computer object found";
        row["StaffType"] = request.StaffType;
        if (!request.NoLaptopRequired)
            foreach (var (key, value) in deviceFields) row[key] = value;
        return row;
    }
}

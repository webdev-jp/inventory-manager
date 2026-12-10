namespace InventoryManager.Core.Ad;

/// <summary>Infrastructure groups excluded from the assignment picker; actual AD membership
/// reporting and privileged-group enforcement remain independent of this display rule.</summary>
public static class GroupPickerVisibility
{
    private static readonly string[] HiddenMarkers = ["MSOL", "SQLSERVER", "FIM", "DC$", "CERT"];

    public static bool IsVisible(string? name) => !string.IsNullOrWhiteSpace(name)
        && (name.Contains("print", StringComparison.OrdinalIgnoreCase)
            || !HiddenMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase)));
}

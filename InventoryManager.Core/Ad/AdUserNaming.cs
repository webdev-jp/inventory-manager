namespace InventoryManager.Core.Ad;

/// <summary>
/// The org's naming convention for user accounts is "Lastname, Firstname" (Maintainer, 2026-10-19) -
/// used for both the AD display name and the object's Name/CN (what ADUC lists).
/// </summary>
public static class AdUserNaming
{
    /// <summary>"Last, First". With only one of the two present, returns that one without a stray comma.</summary>
    public static string FormatName(string? lastName, string? firstName)
    {
        var last = (lastName ?? "").Trim();
        var first = (firstName ?? "").Trim();
        if (last.Length == 0)
        {
            return first;
        }
        return first.Length == 0 ? last : $"{last}, {first}";
    }

    /// <summary>
    /// Splits a typed/imported full name into (first, last). "Smith, John" is read as Last, First;
    /// otherwise "John Q Smith" is read as First ... Last (the last word is the surname).
    /// </summary>
    public static (string First, string Last) SplitFullName(string? fullName)
    {
        var text = (fullName ?? "").Trim();
        var comma = text.IndexOf(',');
        if (comma >= 0)
        {
            return (text[(comma + 1)..].Trim(), text[..comma].Trim());
        }
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            0 => ("", ""),
            1 => (parts[0], ""),
            _ => (string.Join(" ", parts[..^1]), parts[^1]),
        };
    }
}

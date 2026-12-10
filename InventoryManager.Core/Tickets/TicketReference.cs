using System.Text.RegularExpressions;

namespace InventoryManager.Core.Tickets;

public static class TicketReference
{
    public static string Normalize(string? value)
    {
        var trimmed = value?.Trim() ?? "";
        var match = Regex.Match(trimmed, @"\A#?(?:IT)?([0-9]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return trimmed;
        var digits = match.Groups[1].Value.TrimStart('0');
        return "IT" + (digits.Length == 0 ? "0" : digits).PadLeft(8, '0');
    }
}

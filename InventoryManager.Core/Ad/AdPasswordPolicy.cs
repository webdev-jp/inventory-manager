using System.Globalization;
using System.Text;

namespace InventoryManager.Core.Ad;

/// <summary>Policy at initial account creation, before any group-based fine-grained policy applies.</summary>
public sealed record AdPasswordPolicy(int MinimumLength, bool ComplexityEnabled)
{
    public string Description => $"AD minimum: {MinimumLength} characters. " + (ComplexityEnabled
        ? "Use at least 3 character categories (uppercase, lowercase, digits, symbols, other Unicode letters). Do not include the account name or full-name words of 3+ characters."
        : "Complexity is not required by the domain default.") + " AD may enforce additional password filters.";

    public IReadOnlyList<string> Validate(string password, string accountName, string displayName)
    {
        var errors = new List<string>();
        if (password.Length < MinimumLength) errors.Add($"Use at least {MinimumLength} characters.");
        if (string.IsNullOrWhiteSpace(password)) errors.Add("Enter a temporary password.");
        if (!ComplexityEnabled) return errors;
        if (accountName.Length >= 3 && password.Contains(accountName, StringComparison.OrdinalIgnoreCase))
            errors.Add("The password must not contain the account name.");
        var tokens = displayName.Split([' ', ',', '.', '-', '_', '#', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Any(t => t.Length >= 3 && password.Contains(t, StringComparison.OrdinalIgnoreCase)))
            errors.Add("The password must not contain a full-name word of 3 or more characters.");
        var categories = new HashSet<int>();
        foreach (var rune in password.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.UppercaseLetter) categories.Add(0);
            else if (category == UnicodeCategory.LowercaseLetter) categories.Add(1);
            else if (category == UnicodeCategory.DecimalDigitNumber) categories.Add(2);
            else if (category is UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter) categories.Add(3);
            // Windows' documented symbol set; currency/whitespace do not count as symbols.
            else if (rune.IsAscii && "'-!\"#$%&()*,./:;?@[]^_`{|}~+<=>\\".Contains((char)rune.Value)) categories.Add(4);
        }
        if (categories.Count < 3) errors.Add("Use at least 3 character categories: uppercase, lowercase, digits, symbols, or other Unicode letters.");
        return errors;
    }
}

public sealed class AdUserCreationException(string message) : Exception(message);

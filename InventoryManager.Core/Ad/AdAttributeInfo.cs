using System.Globalization;
using System.Security.Principal;

namespace InventoryManager.Core.Ad;

public sealed record AdAttributeInfo(string Name, IReadOnlyList<string> Values)
{
    public bool IsSet => Values.Count > 0;
    public string DisplayValue => IsSet ? string.Join(Environment.NewLine, Values) : "(not set or not readable)";
}

public static class AdAttributeFormatter
{
    private static readonly HashSet<string> CredentialAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "unicodePwd", "userPassword", "dBCSPwd", "ntPwdHistory", "lmPwdHistory", "supplementalCredentials",
        "msDS-ManagedPassword", "ms-Mcs-AdmPwd", "msLAPS-Password", "msLAPS-EncryptedPassword", "msLAPS-EncryptedPasswordHistory",
    };
    private static readonly HashSet<string> FileTimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "accountExpires", "badPasswordTime", "lastLogon", "lastLogoff", "lastLogonTimestamp", "pwdLastSet",
        "lockoutTime", "msDS-UserPasswordExpiryTimeComputed",
    };

    public static string Format(string attribute, object? value)
    {
        if (CredentialAttributes.Contains(attribute)) return "(credential value not displayed)";
        if (value is null) return "";
        if (value is byte[] bytes)
        {
            if (attribute.Equals("objectGUID", StringComparison.OrdinalIgnoreCase) && bytes.Length == 16) return new Guid(bytes).ToString();
            if (attribute.Equals("objectSid", StringComparison.OrdinalIgnoreCase) || attribute.Equals("sIDHistory", StringComparison.OrdinalIgnoreCase))
            {
                try { return new SecurityIdentifier(bytes, 0).Value; } catch (ArgumentException) { }
            }
            var preview = Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 256)));
            return bytes.Length <= 256 ? preview : $"{preview} ... (binary: {bytes.Length} bytes; first 256 shown)";
        }
        if (value is DateTime date) return date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (value is DateTimeOffset offset) return offset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (FileTimes.Contains(attribute) && long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var time))
        {
            if (time == 0) return attribute.Equals("accountExpires", StringComparison.OrdinalIgnoreCase) ? "0 (never expires)" : "0 (not set / special value)";
            if (time == long.MaxValue) return $"{time} (never expires)";
            try { return $"{time} ({DateTime.FromFileTimeUtc(time):yyyy-MM-dd HH:mm:ss} UTC)"; } catch (ArgumentOutOfRangeException) { }
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }
}

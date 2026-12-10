using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.Eset;

/// <summary>
/// One admin's ESET Connect settings. The API user's password is never stored in the clear: it is
/// encrypted with Windows DPAPI for the CURRENT USER (see <see cref="EsetSettingsStore"/>), so only
/// that admin on that PC can decrypt it, it is not on the shared data share, and it is not in the app.
/// </summary>
public sealed class EsetSettings
{
    public static readonly IReadOnlyList<string> Regions = ["us", "eu", "de", "ca", "jpn"];

    public string Region { get; set; } = "us";
    public string RetiredGroupName { get; set; } = "Retired Devices";
    public string Username { get; set; } = "";
}

public sealed class EsetSettingsStore
{
    private sealed class FileShape
    {
        public string Region { get; set; } = "us";
        public string RetiredGroupName { get; set; } = "Retired Devices";
        public string Username { get; set; } = "";
        public string ProtectedPassword { get; set; } = "";
    }

    // Binds the ciphertext to this application, so another program running as the same Windows user
    // can't trivially unprotect it with a bare ProtectedData call.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InventoryManager.EsetConnect.v1");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;

    public EsetSettingsStore(string filePath) => _path = filePath;

    public string FilePath => _path;

    /// <summary>The saved settings, or defaults if nothing is saved or the file is unreadable.</summary>
    public EsetSettings Load()
    {
        var shape = Read();
        return new EsetSettings { Region = NormalizeRegion(shape.Region), RetiredGroupName = shape.RetiredGroupName, Username = shape.Username };
    }

    /// <summary>The decrypted password, or null when none is saved or it can't be decrypted (for
    /// example the file was copied from another account or PC).</summary>
    public string? LoadPassword()
    {
        var shape = Read();
        if (string.IsNullOrEmpty(shape.ProtectedPassword))
        {
            return null;
        }
        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(shape.ProtectedPassword), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>True when a username and a decryptable password are both saved.</summary>
    public bool IsConfigured()
    {
        var settings = Load();
        return !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrEmpty(LoadPassword());
    }

    /// <summary>Saves the settings. <paramref name="newPassword"/> null keeps the already-saved
    /// password (so changing the region or group doesn't make you re-type it).</summary>
    public void Save(EsetSettings settings, string? newPassword)
    {
        var existing = Read();
        var shape = new FileShape
        {
            Region = NormalizeRegion(settings.Region),
            RetiredGroupName = settings.RetiredGroupName.Trim(),
            Username = settings.Username.Trim(),
            ProtectedPassword = existing.ProtectedPassword,
        };
        if (newPassword is not null)
        {
            shape.ProtectedPassword = newPassword.Length == 0
                ? ""
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(newPassword), Entropy, DataProtectionScope.CurrentUser));
        }
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(_path, JsonSerializer.Serialize(shape, Json));
    }

    /// <summary>Deletes the saved login (region/group/username/password).</summary>
    public void Clear()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    public static string NormalizeRegion(string? region)
    {
        var r = (region ?? "").Trim().ToLowerInvariant();
        return EsetSettings.Regions.Contains(r) ? r : "us";
    }

    private FileShape Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new FileShape();
            }
            return JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path)) ?? new FileShape();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new FileShape();
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.RemoteSupport;

public sealed record SplashtopAccountSettings(string Region, string ProtectedToken);

public sealed class SplashtopAccountStore(string folder, string actor)
{
    private string PathName => Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor.ToLowerInvariant()))) + ".json");
    private byte[] Entropy => Encoding.UTF8.GetBytes("InventoryManager.Splashtop.Api.v1:" + actor.ToLowerInvariant());

    public (string Region, string Token)? Load()
    {
        if (!File.Exists(PathName)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<SplashtopAccountSettings>(File.ReadAllText(PathName)) ?? throw new InvalidDataException();
            _ = SplashtopApi.BaseUrl(data.Region);
            var token = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(data.ProtectedToken), Entropy, DataProtectionScope.CurrentUser));
            return (data.Region, token);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException or InvalidDataException)
        { throw new InvalidOperationException("Saved Splashtop connection could not be opened. Reconnect your account in File > Splashtop account."); }
    }

    public void Save(string region, string token)
    {
        _ = SplashtopApi.BaseUrl(region);
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Enter a Splashtop API token.");
        var encrypted = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), Entropy, DataProtectionScope.CurrentUser));
        Directory.CreateDirectory(folder);
        var temporary = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(new SplashtopAccountSettings(region, encrypted))); File.Move(temporary, PathName, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Clear() { if (File.Exists(PathName)) File.Delete(PathName); }
}

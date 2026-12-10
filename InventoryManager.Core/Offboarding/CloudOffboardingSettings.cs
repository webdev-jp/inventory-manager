using System.Text.Json;
using System.Text.RegularExpressions;
namespace InventoryManager.Core.Offboarding;

public sealed class CloudOffboardingSettings
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Organization { get; set; } = "";
    public string CertificateThumbprint { get; set; } = "";
    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManager", "offboarding-cloud.json");
    public static CloudOffboardingSettings Load() => File.Exists(FilePath) ? JsonSerializer.Deserialize<CloudOffboardingSettings>(File.ReadAllText(FilePath)) ?? new() : new();
    public void Validate()
    {
        if (!Guid.TryParse(TenantId, out _) || !Guid.TryParse(ClientId, out _) || !Regex.IsMatch(CertificateThumbprint, "^[A-Fa-f0-9]{40}$") || string.IsNullOrWhiteSpace(Organization))
            throw new InvalidOperationException("Configure the tenant ID, application ID, organization (tenant.onmicrosoft.com), and certificate thumbprint in File > Offboarding Cloud Authentication before scheduling cloud actions.");
    }
    public void Save()
    {
        Validate(); Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.Onboarding;

public sealed record OnboardingAutomationRequest(string JobId, string RequestId, string ExpectedSid,
    string Actor, string Machine, DateTimeOffset AtUtc, string Fingerprint);

public static class OnboardingAutomation
{
    public static string[] ExcludedOus(string inventoryPath)
    {
        var path=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"onboarding-sync-scope.json");
        if(!File.Exists(path))return [];
        using var scope=JsonDocument.Parse(File.ReadAllText(path));
        return scope.RootElement.GetProperty("ExcludedOrganizationalUnits").EnumerateArray()
            .Select(e=>e.GetString()).OfType<string>().ToArray();
    }
    public static bool IsExcluded(string ou,IEnumerable<string> exclusions)=>exclusions.Any(excluded=>
        ou.Equals(excluded,StringComparison.OrdinalIgnoreCase)||ou.EndsWith(","+excluded,StringComparison.OrdinalIgnoreCase));
    public static bool ApplyStatus(OnboardingJobStore jobs, OnboardingJob job, OnboardingAutomationRequest request, JsonElement status)
    {
        ValidateStatus(status,request,job);
        var cloud=status.GetProperty("Cloud");
        if(cloud.ValueKind!=JsonValueKind.Object)return false;
        string Value(string name)=>cloud.GetProperty(name).GetString()??"";
        if(Value("ExpectedSid")!=job.AccountSid || Value("UsageLocation")!=job.Plan.UsageLocation ||
            !string.Equals(Value("UserPrincipalName"),job.Plan.SamAccountName+"@"+job.Plan.UpnSuffix,StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(Value("UserId"),out var cloudId)||cloudId==Guid.Empty ||
            cloud.GetProperty("NoLicenseRequired").GetBoolean()!=job.Plan.NoCloudLicenseRequired)
            throw new InvalidDataException("Central cloud verification did not match this onboarding.");
        if(!job.Plan.NoCloudLicenseRequired && cloud.GetProperty("LicenseVerified").GetBoolean() &&
            (!Guid.TryParse(Value("SkuId"),out var sku)||sku==Guid.Empty || Value("Product")!=job.Plan.LicenseProduct))
            throw new InvalidDataException("The server verified a different license.");
        if(cloud.GetProperty("UsageVerified").GetBoolean()&&job.Steps["Cloud usage location"].State!="Verified")
            jobs.Step(job,"Cloud usage location","Verified","United States verified by the onboarding service.");
        if(!job.Plan.NoCloudLicenseRequired && cloud.GetProperty("LicenseVerified").GetBoolean()&&job.Steps["Microsoft 365 license"].State!="Verified")
            jobs.Step(job,"Microsoft 365 license","Verified",Value("Product")+" assignment verified by the onboarding service.");
        if(status.GetProperty("State").GetString()!="Completed")return false;
        var member=status.GetProperty("Membership");
        CloudMembershipResultEvaluator.RequireVerified(member.GetRawText(),member.GetProperty("RunId").GetString()!,
            job.Plan.SamAccountName+"@"+job.Plan.UpnSuffix,request.AtUtc,DateTimeOffset.UtcNow);
        if(member.GetProperty("CloudUserId").GetString()!=cloudId.ToString() ||
            job.Steps["Cloud usage location"].State!="Verified" || job.Steps["Microsoft 365 license"].State is not ("Verified" or "Not required"))
            throw new InvalidDataException("Required cloud settings have not all been verified.");
        if(job.Steps["All Staff membership"].State!="Verified")
            jobs.Step(job,"All Staff membership","Verified","All Staff membership verified by the onboarding service.");
        return true;
    }
    public static void RequireService(string inventoryPath)
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!, "onboarding-service.json");
        if (!File.Exists(path)) throw new InvalidOperationException("Central onboarding setup is required. Ask the administrator to complete the one-time setup on SYNC-SERVER.");
        using var settings = JsonDocument.Parse(File.ReadAllText(path));
        if (!settings.RootElement.GetProperty("Enabled").GetBoolean() ||
            settings.RootElement.GetProperty("Server").GetString() != "SYNC-SERVER")
            throw new InvalidOperationException("The central onboarding service is unavailable. Administrator attention is required.");
    }

    public static OnboardingAutomationRequest Submit(OnboardingJobStore jobs, OnboardingJob job, string actor)
    {
        if(jobs.IsRemoved(job.Id))throw new IOException("This onboarding entry was deleted and cannot submit more work.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { job.AccountSid, job.Plan.SamAccountName, job.Plan.UpnSuffix, job.Plan.UsageLocation, job.Plan.LicenseProduct, job.Plan.NoCloudLicenseRequired }))));
        var path = Path.Combine(jobs.Root, job.Id + ".automation.request.json");
        if (File.Exists(path))
        {
            var saved = JsonSerializer.Deserialize<OnboardingAutomationRequest>(File.ReadAllText(path))
                ?? throw new InvalidDataException("The onboarding automation request is unreadable.");
            if (saved.JobId == job.Id && saved.ExpectedSid == job.AccountSid && saved.Fingerprint == fingerprint) return saved;
        }
        var request = new OnboardingAutomationRequest(job.Id, Guid.NewGuid().ToString("N"), job.AccountSid,
            actor, Environment.MachineName, DateTimeOffset.UtcNow, fingerprint);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(request));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return request;
    }

    public static void ValidateStatus(JsonElement status, OnboardingAutomationRequest request, OnboardingJob job)
    {
        if (status.GetProperty("JobId").GetString() != request.JobId ||
            status.GetProperty("RequestId").GetString() != request.RequestId ||
            status.GetProperty("ExpectedSid").GetString() != job.AccountSid ||
            !string.Equals(status.GetProperty("UserPrincipalName").GetString(),
                job.Plan.SamAccountName + "@" + job.Plan.UpnSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The central onboarding response belongs to another account or request.");
    }
}

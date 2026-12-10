using System.Text.Json;

namespace InventoryManager.Core.Onboarding;

public sealed record CloudMembershipResult(string RunId, string UserPrincipalName, string DistributionSmtp, string Status,
    bool MembershipVerified, string RecipientGuid, string GroupGuid, string Outcome, bool WriteAttempted, DateTimeOffset VerifiedAtUtc);

public static class CloudMembershipResultEvaluator
{
    public const string DistributionSmtp = "exampleallstaff@contoso.example";
    public static CloudMembershipResult RequireVerified(string? json, string runId, string upn, DateTimeOffset startedUtc, DateTimeOffset nowUtc)
    {
        CloudMembershipResult? result;
        try { result = JsonSerializer.Deserialize<CloudMembershipResult>(json ?? "", new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { throw new InvalidOperationException("Cloud membership returned no valid verification result. Verify membership before retrying."); }
        if (result is null || result.RunId != runId || !string.Equals(result.UserPrincipalName, upn, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(result.DistributionSmtp, DistributionSmtp, StringComparison.OrdinalIgnoreCase)
            || result.Status != "Verified" || !result.MembershipVerified
            || !Guid.TryParse(result.RecipientGuid, out var recipient) || recipient == Guid.Empty
            || !Guid.TryParse(result.GroupGuid, out var group) || group == Guid.Empty
            || result.Outcome is not ("Added" or "AlreadyMember" or "VerifiedAfterWriteError")
            || result.WriteAttempted != (result.Outcome != "AlreadyMember")
            || result.VerifiedAtUtc < startedUtc.AddSeconds(-5) || result.VerifiedAtUtc > nowUtc.AddSeconds(5))
            throw new InvalidOperationException("Cloud membership verification did not match this user, list and onboarding attempt. Verify membership before retrying.");
        return result;
    }
}

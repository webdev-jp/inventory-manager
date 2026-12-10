namespace InventoryManager.Core.Offboarding;

public sealed class AutomaticOffboardingPlan
{
    public int Version { get; set; } = 1;
    public string UserSid { get; set; } = "";
    public string MachineName { get; set; } = Environment.MachineName;
    public string WindowsUser { get; set; } = $"{Environment.UserDomainName}\\{Environment.UserName}";
    public List<string> Steps { get; set; } = [];
    public string Manager { get; set; } = "";
    public string DisabledUsersOu { get; set; } = "OU=Disabled users,OU=Domain Users,DC=contoso,DC=local";
}

public sealed record OffboardingAction(string Id, string Label, bool Cloud = false, bool NeedsManager = false)
{
    public override string ToString() => Label;
}

public static class AutomaticOffboardingActions
{
    // IDs and ordering match the signed Offboarding2026.ps1 step registry.
    public static readonly IReadOnlyList<OffboardingAction> All =
    [
        new("DisableAD", "AD: Disable account"),
        new("RandomPassword", "AD: Randomize password"),
        new("StampDescription", "AD: Stamp description with date and ticket"),
        new("HideGAL_AD", "AD: Hide from address lists"),
        new("ExportGroups", "AD: Export group memberships"),
        new("RemoveGroups", "AD: Remove group memberships"),
        new("MoveOU", "AD: Move to Disabled Users OU"),
        new("DeltaSync", "AD: Trigger Entra Connect delta sync"),
        new("RemoveDistributionLists", "Mailbox: Remove from all distribution lists", true),
        new("ExportMbxPerms", "Mailbox: Export permissions", true),
        new("ConvertShared", "Mailbox: Convert to shared", true),
        new("ForwardMail", "Mailbox: Forward to manager (keep delivery)", true, true),
        new("AutoReply", "Mailbox: Enable automatic reply", true),
        new("GrantMbxAccess", "Mailbox: Grant manager Full Access and Send As", true, true),
        new("DisableProtocols", "Mailbox: Disable ActiveSync, OWA, IMAP and POP", true),
        new("RevokeSessions", "Cloud: Revoke sign-in sessions", true),
        new("ArchiveOneDrive", "Cloud: Copy OneDrive to SharePoint (originals retained)", true),
        new("OneDriveAccess", "Cloud: Give manager access to OneDrive", true, true),
        new("RemoveLicenses", "Cloud: Remove direct licenses after mailbox safety checks", true)
    ];

    public static void Validate(AutomaticOffboardingPlan plan)
    {
        if (plan.Steps.Contains("OneDriveAccess"))
            throw new InvalidOperationException("Manager OneDrive access is temporarily disabled. Remove it from the scheduled actions.");
        if (plan.Steps.Contains("ArchiveOneDrive"))
            throw new InvalidOperationException("OneDrive archiving is temporarily disabled. Remove it from the scheduled actions.");
        if (plan.Version != 1 || plan.Steps.Count == 0 || plan.Steps.Distinct().Count() != plan.Steps.Count
            || plan.Steps.Any(id => All.All(a => a.Id != id)))
            throw new InvalidOperationException("Select at least one supported offboarding action.");
        if (All.Any(a => a.NeedsManager && plan.Steps.Contains(a.Id)) && string.IsNullOrWhiteSpace(plan.Manager))
            throw new InvalidOperationException("Enter the manager's UPN/email for the selected actions.");
        if (plan.Steps.Contains("MoveOU") && string.IsNullOrWhiteSpace(plan.DisabledUsersOu))
            throw new InvalidOperationException("Enter the Disabled Users OU.");
    }
}

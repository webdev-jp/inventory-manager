using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

public sealed record DirectGroupMembership(string UserSid, AdGroupInfo Group);
public sealed record GroupAdditionOptions(string UserSid, string DomainSid, bool CanPickPrivileged,
    IReadOnlyList<AdGroupSummary> Groups);

/// <summary>Reads direct memberships and removes one selected security membership, never a group object.</summary>
public sealed class AdGroupMembershipService(IAdService ad, ISecurityAudit audit, string actor)
{
    public GroupAdditionOptions GetAdditionOptions(string username)
    {
        var domainSid = RequireGrantTarget(username);
        var sid = ad.GetUserSid(username);
        if (string.IsNullOrWhiteSpace(sid)) throw new InvalidOperationException("Could not verify the AD user identity.");
        audit.Record(SecurityEventType.GroupMembershipsViewed, SecuritySeverity.Info, actor, username, "Requested available security groups for membership addition.");
        var current = ad.GetUserGroupDistinguishedNames(username).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = ad.SearchGroupsByName("").Where(g => g.IsSecurityGroup == true && !current.Contains(g.DistinguishedName)).ToList();
        return new(sid, domainSid, PrivilegedGroupGrantPolicy.IsAllowed(actor), groups);
    }

    private string RequireGrantTarget(string username)
    {
        if (string.IsNullOrWhiteSpace(username) || ad.Credentials is null) throw new InvalidOperationException("A linked AD user and signed-in SU credentials are required.");
        if (HoneytokenPolicy.IsHoneytokenUser(username))
        {
            audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, actor, username, "Group addition refused for monitored account.");
            throw new InvalidOperationException("This account cannot be changed through Inventory Manager.");
        }
        var domainSid = ad.GetDomainSid();
        if (string.IsNullOrWhiteSpace(domainSid)) throw new InvalidOperationException("Could not verify the AD domain identity.");
        var protection = ProtectedAccountPolicy.Load(ad, domainSid).GetProtectionReason(username);
        if (protection is not null)
        {
            audit.Record(SecurityEventType.ProtectedAccountRefused, SecuritySeverity.Warning, actor, username, "Group addition refused: " + protection);
            throw new InvalidOperationException("This is a protected account. Manage its memberships directly in AD.");
        }
        var user = ad.GetUser(username) ?? throw new InvalidOperationException("The AD user no longer exists.");
        if (!user.Enabled) throw new InvalidOperationException("The AD user is disabled. No memberships were added.");
        return domainSid;
    }

    public void CancelAddition(string username) => audit.Record(SecurityEventType.GroupMembershipAdditionCancelled,
        SecuritySeverity.Info, actor, username, "Group addition cancelled before any membership write.");

    public string Add(string username, string expectedUserSid, AdGroupSummary selected)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin();
        audit.Record(SecurityEventType.GroupMembershipAdditionRequested, SecuritySeverity.Warning, actor, username,
            $"Requested direct membership addition: {selected.Name} ({selected.DistinguishedName}).");
        try
        {
            var domainSid = RequireGrantTarget(username);
            if (string.IsNullOrWhiteSpace(expectedUserSid) || ad.GetUserSid(username) != expectedUserSid)
                throw new InvalidOperationException("The AD user identity changed. Close this window and reload the person.");
            var group = ad.GetGroupByDistinguishedName(selected.DistinguishedName)
                ?? throw new InvalidOperationException("The selected AD group could not be read.");
            if (!group.IsSecurityGroup || string.IsNullOrWhiteSpace(group.Sid) || group.Sid != selected.Sid)
                throw new InvalidOperationException("The selected security group changed. Refresh before continuing.");
            var decision = GroupGrantGuard.Evaluate(ad, group.SamAccountName, domainSid, actor, username,
                "Person record group addition", null, HoneytokenPolicy.Groups, audit);
            if (!decision.Allowed) throw new InvalidOperationException(decision.RefusalReason);
            if (ad.GetUserGroupDistinguishedNames(username).Contains(group.DistinguishedName, StringComparer.OrdinalIgnoreCase))
            {
                audit.Record(SecurityEventType.GroupMembershipAdded, SecuritySeverity.Info, actor, username, "Already a direct member: " + group.Name);
                return "Already a direct member: " + group.Name;
            }
            ad.AddUserToGroupByDistinguishedName(username, group.DistinguishedName);
            try { audit.Record(SecurityEventType.GroupMembershipAdded, SecuritySeverity.Info, actor, username, "AD accepted direct membership addition: " + group.Name + " (" + group.DistinguishedName + ")."); }
            catch { throw new InvalidOperationException("AD accepted the addition, but completion audit logging failed. Refresh before retrying."); }
            return "Added: " + group.Name;
        }
        catch
        {
            audit.Record(SecurityEventType.GroupMembershipAdditionFailed, SecuritySeverity.Warning, actor, username,
                $"Membership addition refused, failed, or not fully confirmed for {selected.Name}. Refresh AD before retrying.");
            throw;
        }
    }

    public IReadOnlyList<DirectGroupMembership> List(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new InvalidOperationException("This person has no linked AD username.");
        if (ad.Credentials is null) throw new InvalidOperationException("Sign in with SU credentials to read memberships.");
        audit.Record(SecurityEventType.GroupMembershipsViewed, SecuritySeverity.Info, actor, username, "Requested direct AD group memberships.");
        var user = ad.GetUser(username) ?? throw new InvalidOperationException("The AD user no longer exists.");
        var sid = ad.GetUserSid(user.SamAccountName);
        if (string.IsNullOrWhiteSpace(sid)) throw new InvalidOperationException("Could not verify the AD user's identity.");
        return ad.GetUserGroupDistinguishedNames(user.SamAccountName).Select(dn =>
            new DirectGroupMembership(sid, ad.GetGroupByDistinguishedName(dn)
                ?? throw new InvalidOperationException("Could not read a direct membership. Refresh before making changes.")))
            .OrderBy(m => m.Group.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Remove(string username, DirectGroupMembership selected)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin();
        audit.Record(SecurityEventType.GroupMembershipRemovalRequested, SecuritySeverity.Warning, actor, username,
            $"Requested direct membership removal: {selected.Group.Name} ({selected.Group.DistinguishedName}).");
        try { RemoveCore(username, selected); }
        catch
        {
            audit.Record(SecurityEventType.GroupMembershipRemovalFailed, SecuritySeverity.Warning, actor, username,
                $"Membership removal refused, failed, or not fully confirmed for {selected.Group.Name}. Refresh AD memberships before retrying.");
            throw;
        }
    }
    private void RemoveCore(string username, DirectGroupMembership selected)
    {
        if (ad.Credentials is null) throw new InvalidOperationException("SU credentials are required.");
        if (HoneytokenPolicy.IsHoneytokenUser(username) || HoneytokenPolicy.IsHoneytokenGroup(selected.Group.SamAccountName))
        {
            audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, actor, username, "Group membership removal refused for monitored object.");
            throw new InvalidOperationException("This membership cannot be changed through Inventory Manager.");
        }
        var domainSid = ad.GetDomainSid();
        if (string.IsNullOrWhiteSpace(domainSid)) throw new InvalidOperationException("Could not verify the AD domain identity. No memberships were changed.");
        var protection = ProtectedAccountPolicy.Load(ad, domainSid).GetProtectionReason(username);
        if (protection is not null)
        {
            audit.Record(SecurityEventType.ProtectedAccountRefused, SecuritySeverity.Warning, actor, username, "Group removal refused: " + protection);
            throw new InvalidOperationException("This is a protected account. Manage its memberships directly in AD.");
        }
        var user = ad.GetUser(username) ?? throw new InvalidOperationException("The AD user no longer exists.");
        if (ad.GetUserSid(user.SamAccountName) != selected.UserSid)
            throw new InvalidOperationException("The AD user identity changed. Close this window and reload the person.");
        var members = ad.GetUserGroupDistinguishedNames(user.SamAccountName);
        if (!members.Contains(selected.Group.DistinguishedName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("This is no longer a direct membership. Refresh the groups list.");
        var group = ad.GetGroupByDistinguishedName(selected.Group.DistinguishedName)
            ?? throw new InvalidOperationException("The selected group could not be read.");
        if (!group.IsSecurityGroup || string.IsNullOrWhiteSpace(group.Sid) || group.Sid != selected.Group.Sid)
            throw new InvalidOperationException("Only a verified, unchanged AD security group can be removed here.");
        if (HoneytokenPolicy.IsHoneytokenGroup(group.SamAccountName)
            || PrivilegedGroupPolicy.IsPrivileged(group.SamAccountName, group.Sid, domainSid))
            throw new InvalidOperationException("Manage protected security group memberships directly in AD.");
        ad.RemoveUserFromGroup(user.SamAccountName, group.DistinguishedName);
        try
        {
            audit.Record(SecurityEventType.GroupMembershipRemoved, SecuritySeverity.Info, actor, username,
                $"AD accepted direct membership removal from {group.Name} ({group.DistinguishedName}).");
        }
        catch { throw new InvalidOperationException("AD accepted the removal, but completion audit logging failed. Refresh groups; do not automatically repeat the removal."); }
    }
}

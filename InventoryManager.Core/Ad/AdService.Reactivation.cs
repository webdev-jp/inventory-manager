using System.DirectoryServices;

namespace InventoryManager.Core.Ad;

public sealed partial class AdService
{
    private static bool HasDirectMember(DirectoryEntry group, string memberDn, string? groupSid)
    {
        using var search = new DirectorySearcher(group) {
            SearchScope = SearchScope.Base, Filter = $"(&(objectClass=group)(member={EscapeLdapFilterValue(memberDn)}))",
            ClientTimeout = TimeSpan.FromSeconds(15), ServerTimeLimit = TimeSpan.FromSeconds(15)
        };
        search.PropertiesToLoad.Add("objectSid");
        var match = search.FindOne();
        if (match is null) return false;
        if (match.Properties["objectSid"].Count != 1 ||
            new System.Security.Principal.SecurityIdentifier((byte[])match.Properties["objectSid"][0], 0).Value != groupSid)
            throw new InvalidOperationException("The AD group identity changed during membership verification.");
        return true;
    }
    public string RestoreReturningUserGroup(UserReactivationSnapshot expected,ReturnGroup selected)
    {
        if(_credentials is null)throw new UnauthorizedAccessException("Explicit SU credentials are required.");
        var server=_computerDomainController.Value;
        var current=ReadReactivation(expected.Identity.ObjectGuid,server);
        if(!current.Enabled||!ReturnToWorkRunner.SameAccount(expected.Identity,current.Identity))throw new InvalidOperationException("The returning AD account changed before group restoration.");
        using var group=Open($"LDAP://{server}/{EscapeAdsiPath(selected.DistinguishedName)}");
        group.RefreshCache(["objectSid","objectGUID","objectClass"]);
        if(!group.SchemaClassName.Equals("group",StringComparison.OrdinalIgnoreCase)||
            group.Properties["objectSid"].Value is not byte[] sidBytes||new System.Security.Principal.SecurityIdentifier(sidBytes,0).Value!=selected.Sid)
            throw new InvalidOperationException("The selected AD group identity changed: "+selected.Name);
        var groupGuid=group.Guid;
        bool IsMember()
        {
            using var read=Open($"LDAP://{server}/<GUID={groupGuid:D}>");
            return HasDirectMember(read,current.Identity.DistinguishedName,selected.Sid);
        }
        if(IsMember())return server;
        group.Properties["member"].Add(current.Identity.DistinguishedName);
        Tickets.TicketRequirement.Require();group.CommitChanges();
        for(var attempt=0;attempt<4;attempt++){if(IsMember())return server;if(attempt<3)Thread.Sleep(250);}
        throw new InvalidOperationException($"AD membership was not verified on {server}: {selected.Name}. The write may have applied; no automatic write retry was made.");
    }
    public void ClearReturningUserExpiration(string username,string expectedSid)
    {
        if(_credentials is null)throw new UnauthorizedAccessException("Explicit SU credentials are required.");
        var target=GetUserReactivationSnapshot(username);
        if(target.Identity.Sid!=expectedSid)throw new InvalidOperationException("The AD identity changed.");
        using var entry=Open($"LDAP://{target.Identity.Server}/<GUID={Guid.Parse(target.Identity.ObjectGuid):D}>");
        entry.Properties["accountExpires"].Value=0;
        Tickets.TicketRequirement.Require();entry.CommitChanges();
        using var query=new DirectorySearcher(entry){Filter="(objectClass=user)",SearchScope=SearchScope.Base,ClientTimeout=TimeSpan.FromSeconds(15),ServerTimeLimit=TimeSpan.FromSeconds(15)};
        query.PropertiesToLoad.Add("accountExpires");
        var result=query.FindOne();
        if(result is null||result.Properties["accountExpires"].Count!=1||Convert.ToInt64(result.Properties["accountExpires"][0]) is not (0 or long.MaxValue))throw new InvalidOperationException("Account expiration clearance was not verified.");
    }
    public AdGroupInfo? GetReturnGroupByGuid(string guid)
    {
        using var entry=Open($"LDAP://{_computerDomainController.Value}/<GUID={Guid.Parse(guid):D}>");
        if(!entry.SchemaClassName.Equals("group",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Recorded group identity is no longer a group.");
        return GetGroupByDistinguishedName(entry.Properties["distinguishedName"].Value?.ToString()??throw new InvalidOperationException("Group DN unavailable."));
    }
    public UserReactivationSnapshot GetUserReactivationSnapshot(string username)
    {
        var identity=GetUserNameSnapshot(username);
        return ReadReactivation(identity.ObjectGuid,identity.Server);
    }

    private UserReactivationSnapshot ReadReactivation(string guid,string server)
    {
        using var entry=Open($"LDAP://{server}/<GUID={Guid.Parse(guid):D}>");
        entry.RefreshCache();
        var identity=NameSnapshot(entry,server);
        // Name/Parent and MoveHere are unsupported on GUID-bound ADSI objects.
        // Resolve by GUID, then rebind the verified DN for container operations.
        var binding=UserMoveBinding.From(identity);
        using var named=Open(binding.SourcePath);
        if(named.Guid!=Guid.Parse(identity.ObjectGuid))throw new InvalidOperationException("The AD name now belongs to a different object. Reload the person.");
        using var parent=named.Parent;
        var parentDn=parent.Properties["distinguishedName"].Value?.ToString()??throw new InvalidOperationException("AD parent container is unavailable.");
        using var search=new DirectorySearcher(entry){Filter="(objectClass=user)",SearchScope=SearchScope.Base,
            ClientTimeout=TimeSpan.FromSeconds(15),ServerTimeLimit=TimeSpan.FromSeconds(15)};
        search.PropertiesToLoad.AddRange(["userAccountControl","lockoutTime","accountExpires"]);
        var found=search.FindOne()??throw new InvalidOperationException("AD account state is unavailable.");
        if(found.Properties["userAccountControl"].Count!=1)throw new InvalidOperationException("AD account enabled state is unavailable.");
        long? locked=found.Properties["lockoutTime"].Count==1?Convert.ToInt64(found.Properties["lockoutTime"][0]):null;
        long? expires=found.Properties["accountExpires"].Count==1?Convert.ToInt64(found.Properties["accountExpires"][0]):null;
        return new(identity,parentDn,(Convert.ToInt32(found.Properties["userAccountControl"][0])&2)==0,locked,expires);
    }

    public UserReactivationSnapshot ReactivateUser(UserReactivationSnapshot expected,string destinationOu,bool unlock)
    {
        if(_credentials is null)throw new UnauthorizedAccessException("Explicit SU credentials are required.");
        var server=_computerDomainController.Value;
        if(!expected.Identity.Server.Equals(server,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The directory server changed. Reload the person.");
        var current=ReadReactivation(expected.Identity.ObjectGuid,server);
        if(current.Enabled || !UserNameChangePolicy.SameIdentityAndEmail(expected.Identity,current.Identity) || current.ParentDn!=expected.ParentDn)
            throw new InvalidOperationException("The AD identity or account state changed. Reload the person.");
        var guid=Guid.Parse(expected.Identity.ObjectGuid);
        // Move and verify while the account is still disabled. An OU permission failure
        // cannot leave an enabled user in the offboarding OU. Every bind uses SU credentials.
        if(destinationOu.Length>0 && !destinationOu.Equals(current.ParentDn,StringComparison.OrdinalIgnoreCase))
        {
            using var destination=Open($"LDAP://{server}/{EscapeAdsiPath(destinationOu)}");
            if(!destination.SchemaClassName.Equals("organizationalUnit",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The destination is not an AD organizational unit.");
            var binding=UserMoveBinding.From(current.Identity);
            using var moving=Open(binding.SourcePath);
            moving.RefreshCache();
            if(!UserNameChangePolicy.SameIdentityAndEmail(current.Identity,NameSnapshot(moving,server)))throw new InvalidOperationException("The AD identity changed before the OU move. Reload the person.");
            Tickets.TicketRequirement.Require();moving.MoveTo(destination,binding.RelativeName);
            current=ReadReactivation(guid.ToString("D"),server);
            if(current.Enabled || !current.ParentDn.Equals(destinationOu,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The OU move was not confirmed. The tool has not enabled the account.");
        }
        using(var entry=Open($"LDAP://{server}/<GUID={guid:D}>"))
        {
            entry.RefreshCache(["userAccountControl","objectSid"]);
            if(NameSnapshot(entry,server).Sid!=expected.Identity.Sid)throw new InvalidOperationException("The AD account identity changed.");
            var uac=Convert.ToInt32(entry.Properties["userAccountControl"].Value);
            entry.Properties["userAccountControl"].Value=uac&~2;
            Tickets.TicketRequirement.Require();entry.CommitChanges();
        }
        if(unlock)
        {
            using var entry=Open($"LDAP://{server}/<GUID={guid:D}>");
            entry.Properties["lockoutTime"].Value=0;
            Tickets.TicketRequirement.Require();entry.CommitChanges();
        }
        return ReadReactivation(guid.ToString("D"),server);
    }
}

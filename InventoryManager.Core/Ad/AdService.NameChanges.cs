using System.DirectoryServices;
using System.Security.Principal;

namespace InventoryManager.Core.Ad;

public sealed partial class AdService
{
    public UserNameSnapshot GetUserNameSnapshot(string username)
    {
        using var found=FindEntry(username,"user")??throw new InvalidOperationException("User not found in AD.");
        return ReadNameSnapshot(found.Guid.ToString("D"),_computerDomainController.Value);
    }
    private UserNameSnapshot ReadNameSnapshot(string guid,string server)
    {
        using var entry=Open($"LDAP://{server}/<GUID={Guid.Parse(guid):D}>");
        entry.RefreshCache();return NameSnapshot(entry,server);
    }
    private static UserNameSnapshot NameSnapshot(DirectoryEntry entry,string server)
    {
        string Value(string name)=>entry.Properties[name].Value?.ToString()??"";
        var sid=entry.Properties["objectSid"].Value is byte[] bytes?new SecurityIdentifier(bytes,0).Value:throw new InvalidOperationException("AD account SID unavailable.");
        var consistency=entry.Properties["mS-DS-ConsistencyGuid"].Value is byte[] anchor?Convert.ToBase64String(anchor):"";
        return new(server,sid,entry.Guid.ToString("D"),consistency,Value("distinguishedName"),Value("sAMAccountName"),Value("userPrincipalName"),Value("mail"),
            entry.Properties["proxyAddresses"].Cast<object>().Select(v=>v.ToString()??"").ToArray(),new(Value("givenName"),Value("sn"),Value("displayName")));
    }
    public UserNameSnapshot ChangeUserNames(UserNameSnapshot expected,UserNameValues values)
    {
        values=UserNameChangePolicy.Validate(values);
        if(!expected.Server.Equals(_computerDomainController.Value,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The directory server changed. Reload the preview.");
        using var entry=Open($"LDAP://{_computerDomainController.Value}/<GUID={Guid.Parse(expected.ObjectGuid):D}>");
        entry.RefreshCache();var current=NameSnapshot(entry,_computerDomainController.Value);
        if(!UserNameChangePolicy.SameIdentityAndEmail(expected,current)||current.Names!=expected.Names)throw new InvalidOperationException("The account changed. Reload before applying a name change.");
        static void Set(DirectoryEntry target,string attribute,string value){if(value.Length==0)target.Properties[attribute].Clear();else target.Properties[attribute].Value=value;}
        // This is an update of three attributes on the existing object. No rename,
        // move, username, mail, alias, source-anchor or membership operation occurs.
        if(current.Names.FirstName!=values.FirstName)Set(entry,"givenName",values.FirstName);
        if(current.Names.LastName!=values.LastName)Set(entry,"sn",values.LastName);
        if(current.Names.DisplayName!=values.DisplayName)Set(entry,"displayName",values.DisplayName);
        Tickets.TicketRequirement.Require();entry.CommitChanges();
        return ReadNameSnapshot(expected.ObjectGuid,_computerDomainController.Value);
    }
}

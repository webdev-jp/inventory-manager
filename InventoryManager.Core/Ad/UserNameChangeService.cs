using System.Text.Json;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Ad;

public sealed record UserNameValues(string FirstName,string LastName,string DisplayName);
public sealed record UserNameSnapshot(string Server,string Sid,string ObjectGuid,string ConsistencyGuid,string DistinguishedName,
    string Username,string UserPrincipalName,string Mail,string[] ProxyAddresses,UserNameValues Names);

public static class UserNameChangePolicy
{
    public static bool CanChange(string actor)=>actor.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase);
    public static UserNameValues Validate(UserNameValues values)
    {
        var result=new UserNameValues(values.FirstName.Trim(),values.LastName.Trim(),values.DisplayName.Trim());
        if(result.DisplayName.Length==0)throw new ArgumentException("Enter the display name people should see in Microsoft 365.");
        if(result.FirstName.Length>64||result.LastName.Length>64||result.DisplayName.Length>256||new[]{result.FirstName,result.LastName,result.DisplayName}.Any(v=>v.Any(char.IsControl)))throw new ArgumentException("Names must contain no control characters. First/last name allow 64 characters; display name allows 256.");
        return result;
    }
    public static bool SameIdentityAndEmail(UserNameSnapshot expected,UserNameSnapshot actual)=>
        expected.Server.Equals(actual.Server,StringComparison.OrdinalIgnoreCase)&&expected.Sid==actual.Sid&&expected.ObjectGuid==actual.ObjectGuid&&
        expected.ConsistencyGuid==actual.ConsistencyGuid&&expected.DistinguishedName==actual.DistinguishedName&&expected.Username==actual.Username&&
        expected.UserPrincipalName==actual.UserPrincipalName&&expected.Mail==actual.Mail&&
        expected.ProxyAddresses.OrderBy(v=>v,StringComparer.Ordinal).SequenceEqual(actual.ProxyAddresses.OrderBy(v=>v,StringComparer.Ordinal),StringComparer.Ordinal);
}

public sealed class UserNameChangeService(IAdService ad,ISecurityAudit audit,string actor)
{
    private void Check(string username)
    {
        if(!UserNameChangePolicy.CanChange(actor))throw new UnauthorizedAccessException("Name changes are currently available only to suexampleowner.");
        if(ad.Credentials is null)throw new UnauthorizedAccessException("Sign in with your SU account before changing a name.");
        if(HoneytokenPolicy.IsHoneytokenUser(username)||ProtectedAccountPolicy.Load(ad,ad.GetDomainSid()).GetProtectionReason(username) is not null)
            throw new InvalidOperationException("This protected account cannot be renamed through Inventory Manager.");
    }
    public UserNameSnapshot Load(string username){Check(username);return ad.GetUserNameSnapshot(username);}
    public UserNameSnapshot Apply(UserNameSnapshot expected,UserNameValues values,string ticket)
    {
        Check(expected.Username);values=UserNameChangePolicy.Validate(values);
        using var choice=TicketRequirement.Begin(ticket);ticket=TicketRequirement.Current;
        if(values==expected.Names)throw new InvalidOperationException("No name changes were entered.");
        var before=ad.GetUserNameSnapshot(expected.Username);
        if(!UserNameChangePolicy.SameIdentityAndEmail(expected,before)||expected.Names!=before.Names)throw new InvalidOperationException("The account changed since the preview was loaded. Close this form and reload the person.");
        // Keep before/after evidence durable before any directory mutation.
        var payload=JsonSerializer.Serialize(new{Before=expected,After=values,Ticket=ticket});
        if(audit is SecurityEventLog ledger)ledger.RecordRequired(SecurityEventType.UserNameChangeRequested,SecuritySeverity.Warning,actor,expected.Username,payload);
        else audit.Record(SecurityEventType.UserNameChangeRequested,SecuritySeverity.Warning,actor,expected.Username,payload);
        try{
            var result=ad.ChangeUserNames(expected,values);
            if(!UserNameChangePolicy.SameIdentityAndEmail(expected,result)||result.Names!=values)throw new InvalidOperationException("Name change could not be fully verified. Some changes may already have applied; reload the account before retrying.");
            audit.Record(SecurityEventType.UserNameChangeCompleted,SecuritySeverity.Info,actor,expected.Username,JsonSerializer.Serialize(new{Before=expected.Names,After=result.Names,Ticket=ticket,Cloud="Pending synchronization; not yet verified"}));
            return result;
        }catch{
            audit.Record(SecurityEventType.UserNameChangeFailed,SecuritySeverity.Warning,actor,expected.Username,$"Name change failed or is unconfirmed. Some changes may have applied. Ticket: {ticket}. Reload before retrying.");throw;
        }
    }
}

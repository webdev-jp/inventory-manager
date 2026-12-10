using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tickets;

public static class UserNameChangeTicketMessage
{
    public static string Fingerprint(UserNameSnapshot snapshot)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new{snapshot.Sid,snapshot.ObjectGuid,snapshot.ConsistencyGuid,snapshot.DistinguishedName,snapshot.Username,snapshot.UserPrincipalName,snapshot.Mail,Aliases=snapshot.ProxyAddresses.OrderBy(v=>v,StringComparer.Ordinal).ToArray(),snapshot.Names}))));
    public static string Create(UserNameValues before,UserNameValues after)
    {
        static string Full(UserNameValues names)=>$"{names.FirstName} {names.LastName}".Trim();
        var oldName=Full(before);var newName=Full(after);
        // A display-only edit must show the actual old/new display names instead
        // of claiming that the unchanged first/last names were renamed.
        if(oldName==newName){oldName=before.DisplayName;newName=after.DisplayName;}
        return $"The name change has been approved and updated successfully.\r\n\r\nThe name was successfully changed from {oldName} to {newName}.\r\n\r\nPlease allow approximately 15–30 minutes for the name change to appear.\r\nSign out of all applications and sign back in for the update to take effect.";
    }
}

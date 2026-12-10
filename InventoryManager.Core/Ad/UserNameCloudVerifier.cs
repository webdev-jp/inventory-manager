using System.Net.Http.Headers;
using System.Text.Json;

namespace InventoryManager.Core.Ad;

public static class UserNameCloudVerifier
{
    public static bool Matches(UserNameSnapshot target,UserNameValues names,JsonElement user)
    {
        string S(string key)=>user.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
        if(S("onPremisesSecurityIdentifier")!=target.Sid||!S("userPrincipalName").Equals(target.UserPrincipalName,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Microsoft 365 record does not match the selected AD identity. No cloud change was made.");
        if(!user.TryGetProperty("onPremisesSyncEnabled",out var sync)||sync.ValueKind!=JsonValueKind.True)throw new InvalidOperationException("This Microsoft 365 account was not confirmed as synchronized from AD.");
        if(target.Mail.Length>0&&!S("mail").Equals(target.Mail,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Microsoft 365 email differs from the AD preview. Review the account; no cloud change was made.");
        return S("givenName")==names.FirstName&&S("surname")==names.LastName&&S("displayName")==names.DisplayName;
    }
    public static async Task<bool> VerifyAsync(UserNameSnapshot target,UserNameValues names,string accessToken,CancellationToken cancellation=default)
    {
        if(string.IsNullOrWhiteSpace(accessToken))throw new InvalidOperationException("Sign in to Entra in the person's Mailbox & access window, then return here and verify Microsoft 365.");
        if(target.UserPrincipalName.Length==0)throw new InvalidOperationException("The AD account has no verified Microsoft 365 sign-in name.");
        using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(20)};
        var user=target.UserPrincipalName.StartsWith('$')?"users('"+Uri.EscapeDataString(target.UserPrincipalName.Replace("'","''"))+"')":"users/"+Uri.EscapeDataString(target.UserPrincipalName);
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://graph.microsoft.com/v1.0/"+user+"?$select=id,displayName,givenName,surname,userPrincipalName,mail,onPremisesSecurityIdentifier,onPremisesSyncEnabled");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",accessToken);
        using var response=await http.SendAsync(request,cancellation);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Microsoft 365 verification could not complete (HTTP {(int)response.StatusCode}). AD changes are retained. Check the Entra sign-in and directory-read permission.");
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        return Matches(target,names,json.RootElement);
    }
}

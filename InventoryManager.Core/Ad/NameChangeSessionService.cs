using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Ad;

public sealed record NameChangeWindowsSignOutResult(string Device,string State,int Sessions);
public sealed class NameChangeSessionService(IAdService ad,ISecurityAudit audit,string actor,HttpMessageHandler? transport=null)
{
    private void Check(UserNameSnapshot target)
    {
        var current=new UserNameChangeService(ad,audit,actor).Load(target.Username);
        if(!UserNameChangePolicy.SameIdentityAndEmail(target,current)||target.Names!=current.Names)throw new InvalidOperationException("The AD account changed. Reload and verify its name before signing out sessions.");
    }
    private void RecordRequired(SecurityEventType type,string target,string detail)
    {
        if(audit is SecurityEventLog ledger)ledger.RecordRequired(type,SecuritySeverity.Warning,actor,target,detail);
        else audit.Record(type,SecuritySeverity.Warning,actor,target,detail);
    }
    public async Task RevokeMicrosoft365Async(UserNameSnapshot target,string accessToken,string ticket,CancellationToken cancellation=default)
    {
        Check(target);using var choice=TicketRequirement.Begin(ticket);ticket=TicketRequirement.Current;
        if(string.IsNullOrWhiteSpace(accessToken))throw new InvalidOperationException("Sign in to Entra before requesting Microsoft 365 sign-out.");
        using var http=new HttpClient(transport??new HttpClientHandler(),transport is null){Timeout=TimeSpan.FromSeconds(25)};
        var path="https://graph.microsoft.com/v1.0/users/"+Uri.EscapeDataString(target.UserPrincipalName);
        using var get=new HttpRequestMessage(HttpMethod.Get,path+"?$select=id,displayName,givenName,surname,userPrincipalName,mail,onPremisesSecurityIdentifier,onPremisesSyncEnabled");get.Headers.Authorization=new("Bearer",accessToken);
        using var response=await http.SendAsync(get,cancellation);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("Microsoft 365 identity verification failed; no sign-out was requested.");
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        if(!UserNameCloudVerifier.Matches(target,target.Names,json.RootElement))throw new InvalidOperationException("The new name is not yet verified in Microsoft 365. No sign-out was requested.");
        var id=json.RootElement.GetProperty("id").GetString();if(!Guid.TryParse(id,out var cloudId))throw new InvalidOperationException("Microsoft 365 account identity could not be verified.");
        using var post=new HttpRequestMessage(HttpMethod.Post,$"https://graph.microsoft.com/v1.0/users/{cloudId:D}/revokeSignInSessions");post.Headers.Authorization=new("Bearer",accessToken);post.Content=new ByteArrayContent([]);post.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        RecordRequired(SecurityEventType.NameChangeCloudSignOutRequested,target.Username,$"Confirmed Microsoft 365 session revocation after name verification; cloud object {cloudId:D}; ticket {ticket}.");
        try{
            using var result=await http.SendAsync(post,cancellation);
            if(!result.IsSuccessStatusCode){audit.Record(SecurityEventType.NameChangeSessionSignOutFailed,SecuritySeverity.Warning,actor,target.Username,$"Microsoft 365 sign-out rejected with HTTP {(int)result.StatusCode}; ticket {ticket}.");throw new InvalidOperationException($"Microsoft 365 sign-out was rejected (HTTP {(int)result.StatusCode}). Check administrator permissions, including User.RevokeSessions.All. The name change is retained.");}
            var body=await result.Content.ReadAsStringAsync(cancellation);
            if(!string.IsNullOrWhiteSpace(body)){using var answer=JsonDocument.Parse(body);if(answer.RootElement.TryGetProperty("value",out var value)&&value.ValueKind==JsonValueKind.False){audit.Record(SecurityEventType.NameChangeSessionSignOutFailed,SecuritySeverity.Warning,actor,target.Username,$"Microsoft returned false for session revocation; ticket {ticket}.");throw new InvalidOperationException("Microsoft did not confirm session revocation. The name change is retained.");}}
            audit.Record(SecurityEventType.NameChangeCloudSignOutAccepted,SecuritySeverity.Info,actor,target.Username,$"Microsoft accepted session revocation; ticket {ticket}. App reauthentication may be delayed; cached names may remain.");
        }catch(HttpRequestException){audit.Record(SecurityEventType.NameChangeSessionSignOutFailed,SecuritySeverity.Warning,actor,target.Username,$"Microsoft 365 sign-out outcome uncertain; ticket {ticket}. Check Entra before repeating.");throw new InvalidOperationException("Microsoft 365 sign-out outcome is uncertain. Check Entra before repeating; the name change is retained.");}
        catch(OperationCanceledException){audit.Record(SecurityEventType.NameChangeSessionSignOutFailed,SecuritySeverity.Warning,actor,target.Username,$"Microsoft 365 sign-out timed out or was cancelled; outcome uncertain; ticket {ticket}.");throw new InvalidOperationException("Microsoft 365 sign-out timed out; its outcome is uncertain. Check Entra before repeating.");}
    }
    public async Task<NameChangeWindowsSignOutResult> SignOutWindowsAsync(UserNameSnapshot target,string device,string ticket,CancellationToken cancellation=default)
    {
        Check(target);using var choice=TicketRequirement.Begin(ticket);ticket=TicketRequirement.Current;
        if(!System.Text.RegularExpressions.Regex.IsMatch(device,@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,252}\z"))throw new ArgumentException("Select a valid assigned computer name.");
        var credential=ad.Credentials!;OperatorProcessIdentity.AssertAdCredentials(credential);
        using var source=typeof(NameChangeSessionService).Assembly.GetManifestResourceStream("InventoryManager.Core.Ad.NameChangeWindowsLogoff.ps1")??throw new InvalidOperationException("Windows sign-out helper unavailable.");using var reader=new StreamReader(source);var script=await reader.ReadToEndAsync(cancellation);
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),@"WindowsPowerShell\v1.0\powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add("-NoProfile");start.ArgumentList.Add("-NonInteractive");start.ArgumentList.Add("-EncodedCommand");start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        var username=credential.Username;if(!username.Contains('\\')&&!username.Contains('@'))username=(credential.Domain??ad.GetDomainNetBiosName())+"\\"+username;
        RecordRequired(SecurityEventType.NameChangeWindowsSignOutRequested,target.Username,$"Confirmed Windows logoff on {device}; target AD SID {target.Sid}; ticket {ticket}; unsaved-work warning accepted.");
        using var process=OperatorProcessIdentity.Start(start);using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(45));using var kill=timeout.Token.Register(()=>{try{process.Kill(true);}catch{}});
        var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
        try{
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new{Device=device,Sid=target.Sid,Username=username,Password=credential.ToNetworkCredential().Password}));process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);var raw=await output;await errors;
            var result=JsonSerializer.Deserialize<NameChangeWindowsSignOutResult>(raw)??throw new InvalidDataException();
            if(result.Device!=device||result.State is not ("SignedOut" or "NoSessions" or "Requested")||process.ExitCode!=0)throw new InvalidOperationException("Windows sign-out was not confirmed. Check remote-management access and permissions on the selected PC.");
            audit.Record(SecurityEventType.NameChangeWindowsSignOutCompleted,SecuritySeverity.Info,actor,target.Username,$"Windows {result.State} on {device}; matched sessions {result.Sessions}; ticket {ticket}.");return result;
        }catch{
            audit.Record(SecurityEventType.NameChangeSessionSignOutFailed,SecuritySeverity.Warning,actor,target.Username,$"Windows logoff failed or is unconfirmed on {device}; ticket {ticket}; name change retained.");throw new InvalidOperationException("Windows sign-out failed or could not be confirmed on "+device+". Check WinRM and remote sign-out permissions. Some sessions may have ended; no automatic retry was made.");
        }finally{try{if(!process.HasExited)process.Kill(true);}catch{}}
    }
}

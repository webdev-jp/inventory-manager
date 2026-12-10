using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

public enum SyncCyclePolicy { Delta, Initial }
public sealed record DeltaSyncResult(string RequestId,string Server,string State,string Detail,string RemoteActor,DateTimeOffset AtUtc);
public static class DeltaSyncService
{
    public const string Server="SYNC-SERVER";
    private static readonly SemaphoreSlim Gate=new(1,1);
    // Compiled, fixed command text. Credentials are sent only on this owned child's stdin.
    private const string Script = """
        $ErrorActionPreference='Stop'
        $ProgressPreference='SilentlyContinue'
        $WarningPreference='SilentlyContinue'
        $request=$null;$secure=$null
        try {
            $request=[Console]::In.ReadToEnd() | ConvertFrom-Json
            if(-not $env:INVMGR_OPERATOR_SID -or [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne $env:INVMGR_OPERATOR_SID){throw 'Windows session identity could not be verified.'}
            $secure=ConvertTo-SecureString ([string]$request.Password) -AsPlainText -Force
            $credential=New-Object System.Management.Automation.PSCredential([string]$request.Username,$secure)
            $expectedSid=[string]$request.OperatorSid
            $request.Password=''
            $options=New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 60000 -CancelTimeout 5000
            $result=Invoke-Command -ComputerName 'SYNC-SERVER' -Authentication Kerberos -Credential $credential -SessionOption $options -ArgumentList $expectedSid,([string]$request.PolicyType) -ErrorAction Stop -ScriptBlock {
                param($ExpectedSid,$PolicyType)
                $ErrorActionPreference='Stop'
                $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
                if($identity.User.Value -ne $ExpectedSid){throw 'The remote session is not running as the authenticated AD operator. Delta sync was not requested.'}
                if((Get-Service -Name ADSync -ErrorAction Stop).Status -ne 'Running'){throw 'The ADSync service is not running on SYNC-SERVER.'}
                Import-Module ADSync -ErrorAction Stop
                $scheduler=Get-ADSyncScheduler -ErrorAction Stop
                if($scheduler.StagingModeEnabled){throw 'This is a staging sync server; exports are disabled. Delta sync was not requested.'}
                if($scheduler.SchedulerSuspended){throw 'The sync scheduler is suspended, possibly by an installation/upgrade wizard.'}
                if($scheduler.SyncCycleEnabled -eq $false){throw 'The sync scheduler is disabled. No scheduler settings were changed.'}
                if($scheduler.SyncCycleInProgress -or @(Get-ADSyncConnectorRunStatus -ErrorAction Stop).Count -gt 0){
                    return [pscustomobject]@{State='Already running';Detail='The sync server is already processing a cycle. No additional cycle was started.';Actor=$identity.Name}
                }
                # One start request. A failed/uncertain request is never retried automatically.
                if($PolicyType -notin @('Delta','Initial')){throw 'Invalid sync policy.'}
                $started=Start-ADSyncSyncCycle -PolicyType $PolicyType -ErrorAction Stop
                if([string]$started.Result -ne 'Success'){throw ('Sync engine did not accept the delta request: '+[string]$started.Result)}
                [pscustomobject]@{State='Started';Detail='Sync request accepted by the sync engine. This does not confirm completion of cloud provisioning.';Actor=$identity.Name}
            }
            if(@($result).Count -ne 1 -or $result.State -notin @('Started','Already running')){throw 'No unique sync-engine result was returned.'}
            [pscustomobject]@{RequestId=[string]$request.RequestId;Server='SYNC-SERVER';State=[string]$result.State;Detail=[string]$result.Detail;RemoteActor=[string]$result.Actor;AtUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress
            exit 0
        } catch {
            $message=$_.Exception.Message
            [pscustomobject]@{RequestId=[string]$request.RequestId;Server='SYNC-SERVER';State='Failed or unconfirmed';Detail=$message;RemoteActor='';AtUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json -Compress
            exit 1
        } finally {
            if($secure){$secure.Dispose()}
        }
        """;
    public static async Task<DeltaSyncResult> PushAsync(IAdService ad,string actor,ISecurityAudit audit,CancellationToken cancellation,AdCredentialContext? requestCredentials=null,SyncCyclePolicy policy=SyncCyclePolicy.Delta)
    {
        if(!await Gate.WaitAsync(0,cancellation))throw new InvalidOperationException("A delta sync request is already being processed by this app.");
        if(!Enum.IsDefined(policy)){Gate.Release();throw new ArgumentOutOfRangeException(nameof(policy));}
        var id=Guid.NewGuid().ToString("N");
        var startedUtc=DateTimeOffset.UtcNow;
        var secret="";
        var recorded=false;
        try
        {
            var sessionCredentials=ad.Credentials ?? throw new UnauthorizedAccessException("Sign in to Inventory Manager before requesting delta sync.");
            OperatorProcessIdentity.AssertAdCredentials(sessionCredentials);
            // Explicit alternate credentials apply only to this sync request. Never rebind the app session.
            var credentials=requestCredentials??sessionCredentials;
            var username=credentials.Username;
            if(!username.Contains('\\')&&!username.Contains('@'))
            {
                var domain=string.IsNullOrWhiteSpace(credentials.Domain)?ad.GetDomainNetBiosName():credentials.Domain;
                if(string.IsNullOrWhiteSpace(domain))throw new InvalidOperationException("The AD credential domain could not be verified.");
                username=domain+"\\"+username;
            }
            var operatorSid=((SecurityIdentifier)new NTAccount(username).Translate(typeof(SecurityIdentifier))).Value;
            if(audit is not IRequiredSecurityAudit ledger)throw new InvalidOperationException("Shared security auditing is required before requesting delta sync.");
            ledger.RecordRequired(SecurityEventType.DeltaSyncRequested,SecuritySeverity.Warning,actor,Server,"Confirmed manual delta sync request "+id+"; policy "+policy+"; requested account "+username+"; remote SID "+operatorSid+"; explicit alternate account: "+(requestCredentials is not null));
            recorded=true;
            var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe"))
                {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))})start.ArgumentList.Add(arg);
            using var process=OperatorProcessIdentity.Start(start);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(90));
            using var cancel=timeout.Token.Register(()=>{try{if(!process.HasExited)process.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}});
            var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
            try
            {
                secret=credentials.ToNetworkCredential().Password;
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new{RequestId=id,Username=username,Password=secret,OperatorSid=operatorSid,PolicyType=policy.ToString()}));
                process.StandardInput.Close();
                await process.WaitForExitAsync();
                var stdout=await output;var stderr=await errors;
                if(timeout.IsCancellationRequested)throw new OperationCanceledException("Delta sync request stopped or timed out. Its outcome is unconfirmed; a server cycle may have started.");
                DeltaSyncResult? result;
                try{result=JsonSerializer.Deserialize<DeltaSyncResult>(stdout,new JsonSerializerOptions{PropertyNameCaseInsensitive=true});}
                catch(JsonException){throw new InvalidOperationException("The sync helper returned no readable result; its outcome is unconfirmed.");}
                if(result is null || result.RequestId!=id || result.Server!=Server || result.AtUtc<startedUtc.AddSeconds(-5) || result.AtUtc>DateTimeOffset.UtcNow.AddSeconds(5))
                    throw new InvalidOperationException("The sync result did not match this request. Its outcome is unconfirmed.");
                if(process.ExitCode!=0 || result.State is not ("Started" or "Already running"))throw new InvalidOperationException(result.Detail);
                ledger.RecordRequired(result.State=="Started"?SecurityEventType.DeltaSyncStarted:SecurityEventType.DeltaSyncAlreadyRunning,SecuritySeverity.Info,actor,Server,
                    $"Request {id}; policy {policy}; remote account {result.RemoteActor}; {result.Detail}");
                return result;
            }
            finally
            {
                if(!process.HasExited){try{process.Kill();await process.WaitForExitAsync();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}
            }
        }
        catch(Exception ex)
        {
            var message=Onboarding.OnboardingRunLog.Sanitize(ex.Message);
            if(secret.Length>0)message=message.Replace(secret,"[redacted]",StringComparison.Ordinal);
            if(recorded)audit.Record(SecurityEventType.DeltaSyncFailed,SecuritySeverity.Warning,actor,Server,$"Request {id} failed/unconfirmed: {message}");
            throw new InvalidOperationException(message);
        }
        finally{secret="";Gate.Release();}
    }
}

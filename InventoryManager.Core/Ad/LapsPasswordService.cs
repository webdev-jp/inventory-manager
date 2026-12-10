using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

public sealed class LapsPasswordResult
{
    public string Password { get; init; } = "";
    public string Account { get; init; } = "";
    public override string ToString()=>"LAPS credential [redacted]";
}

/// <summary>Read-only native Windows LAPS helper. Secrets travel only over inherited process pipes.</summary>
public sealed class LapsPasswordService(IAdService ad,ISecurityAudit audit,string actor)
{
    private const string Script="""
        $ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';$WarningPreference='SilentlyContinue'
        try {
            $request=[Console]::In.ReadToEnd()|ConvertFrom-Json
            if(-not (Get-Module -ListAvailable LAPS)){[Console]::Out.Write('{"State":"ModuleMissing"}');exit 1}
            Import-Module LAPS -ErrorAction Stop
            $secure=ConvertTo-SecureString $request.Password -AsPlainText -Force
            $credential=New-Object System.Management.Automation.PSCredential($request.Username,$secure)
            $request.Password=$null
            $result=Get-LapsADPassword -Identity $request.Identity -Credential $credential -DecryptionCredential $credential -AsPlainText -ErrorAction Stop | Select-Object -First 1
            if(-not $result -or [string]::IsNullOrEmpty($result.Password)){[Console]::Out.Write('{"State":"Unavailable"}');exit 1}
            [Console]::Out.Write((@{State='Available';Password=[string]$result.Password;Account=[string]$result.Account;Identity=[string]$result.DistinguishedName}|ConvertTo-Json -Compress))
            $result=$null;$credential=$null;$secure.Dispose()
        } catch {[Console]::Out.Write('{"State":"Unavailable"}');exit 1}
        """;

    public async Task<LapsPasswordResult> ReadAsync(string device,CancellationToken cancellation=default)
    {
        if(audit is not SecurityEventLog ledger)throw new InvalidOperationException("Shared security auditing is required to read a LAPS password.");
        ledger.RecordRequired(SecurityEventType.LapsPasswordReadRequested,SecuritySeverity.Warning,actor,device,"Read current LAPS credential requested; secret excluded from audit.");
        try
        {
            var credentials=ad.Credentials??throw new UnauthorizedAccessException("Sign in with an SU account to read LAPS.");
            OperatorProcessIdentity.AssertAdCredentials(credentials);
            var computer=await Task.Run(()=>ad.GetComputer(device),cancellation)??throw new InvalidOperationException("Computer not found in AD.");
            var username=credentials.Username;
            if(!username.Contains('\\')&&!username.Contains('@'))username=(credentials.Domain??ad.GetDomainNetBiosName())+"\\"+username;
            var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe"))
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))})start.ArgumentList.Add(arg);
            using var process=OperatorProcessIdentity.Start(start);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var stop=timeout.Token.Register(()=>{try{if(!process.HasExited)process.Kill();}catch{}});
            var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
            try
            {
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new{Identity=computer.DistinguishedName,Username=username,Password=credentials.ToNetworkCredential().Password}));
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                var raw=await output;await errors; // Never forward raw helper output or exceptions to logs/UI.
                using var json=JsonDocument.Parse(raw);
                var root=json.RootElement;
                var state=root.GetProperty("State").GetString();
                if(state=="ModuleMissing")throw new NotSupportedException("Windows LAPS tools are not installed on this PC. Install the Windows LAPS management tools, then reload.");
                if(process.ExitCode!=0||state!="Available")throw new UnauthorizedAccessException("LAPS password is not available. Check that this device backs up its password to AD and this SU account has read/decryption permission.");
                if(!string.Equals(root.GetProperty("Identity").GetString(),computer.DistinguishedName,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("LAPS response did not match the selected device.");
                var password=root.GetProperty("Password").GetString()??"";
                if(password.Length==0)throw new InvalidOperationException("No LAPS password returned.");
                ledger.RecordRequired(SecurityEventType.LapsPasswordReadCompleted,SecuritySeverity.Warning,actor,device,"Current LAPS credential retrieved; secret excluded from audit.");
                return new(){Password=password,Account=root.GetProperty("Account").GetString()??""};
            }
            finally{if(!process.HasExited){try{process.Kill();}catch{}}}
        }
        catch(NotSupportedException){ledger.RecordRequired(SecurityEventType.LapsPasswordReadFailed,SecuritySeverity.Warning,actor,device,"LAPS read failed: management module unavailable.");throw;}
        catch(Exception)
        {
            ledger.RecordRequired(SecurityEventType.LapsPasswordReadFailed,SecuritySeverity.Warning,actor,device,"LAPS read failed/unavailable; no secret or raw error recorded.");
            throw new InvalidOperationException("LAPS password could not be loaded. Check AD read/decryption permissions, device LAPS backup, and connectivity.");
        }
    }
}

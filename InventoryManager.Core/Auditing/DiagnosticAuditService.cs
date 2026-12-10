using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Auditing;

public sealed class DiagnosticAuditService(IAdService ad,ISecurityAudit audit,string actor)
{
    public async Task<DiagnosticAuditReport> RunAsync(DiagnosticAuditRequest request,IProgress<string>? progress,CancellationToken cancellation)
    {
        DiagnosticAuditPolicy.Validate(actor,request);
        var credentials=ad.Credentials??throw new InvalidOperationException("Sign in with your SU account before running an audit.");
        var started=DateTimeOffset.UtcNow;var id=Guid.NewGuid().ToString("N");
        audit.Record(SecurityEventType.DiagnosticAuditRequested,SecuritySeverity.Info,actor,request.Target,$"Read-only {request.Kind}; audit {id}; domain {request.Domain}; server {request.Server}; AD identity {credentials.Username}.");
        try {
            cancellation.ThrowIfCancellationRequested();
            var assembly=typeof(DiagnosticAuditService).Assembly;
            using var resource=assembly.GetManifestResourceStream("InventoryManager.Core.Auditing.DiagnosticAudit.ps1")??throw new InvalidOperationException("Audit helper is unavailable.");
            using var reader=new StreamReader(resource);var script=await reader.ReadToEndAsync(cancellation);
            var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),@"WindowsPowerShell\v1.0\powershell.exe")){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8};
            const string loader="$code=[Console]::In.ReadLine(); & ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($code))))";
            start.ArgumentList.Add("-NoProfile");start.ArgumentList.Add("-NonInteractive");start.ArgumentList.Add("-EncodedCommand");start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(loader)));
            using var process=OperatorProcessIdentity.Start(start);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromMinutes(12));
            using var stop=timeout.Token.Register(()=>{try{process.Kill(true);}catch{}});
            var errors=process.StandardError.ReadToEndAsync();
            var network=credentials.ToNetworkCredential();
            var username=credentials.Username;
            if(!username.Contains('\\')&&!username.Contains('@')&&!string.IsNullOrEmpty(credentials.Domain))username=credentials.Domain+"\\"+username;
            await process.StandardInput.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(script)));
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new{Kind=request.Kind.ToString(),request.Target,request.Domain,request.Server,request.IncludeDisabled,Username=username,Password=network.Password}));
            process.StandardInput.Close();
            DiagnosticAuditReport? report=null;
            try{
                while(await process.StandardOutput.ReadLineAsync(timeout.Token) is {} line){
                    // Only the embedded helper's typed metadata crosses this boundary. Never log raw output.
                    using var json=JsonDocument.Parse(line);var root=json.RootElement;
                    switch(root.GetProperty("Type").GetString()){
                        case "Progress": progress?.Report(root.GetProperty("Message").GetString()??"Running audit…");break;
                        case "Error": throw new InvalidOperationException(root.GetProperty("Code").GetString() switch {"ModuleMissing"=>"The AD or Windows LAPS management tools are missing from this PC.","TargetMissing"=>"The selected AD object was not found.",_=>"The audit could not query AD. Check the selected server, SU permissions and network access."});
                        case "Result":
                            var rows=JsonSerializer.Deserialize<DiagnosticAuditRow[]>(root.GetProperty("Rows").GetRawText())??[];
                            if(rows.Length>20000||rows.Any(r=>r is null||new[]{r.Target,r.Check,r.Result,r.Finding,r.Evidence,r.Recommendation}.Any(v=>v is null||v.Length>16000)))throw new InvalidDataException("Audit metadata was invalid.");
                            report=new(id,actor,started,DateTimeOffset.UtcNow,request,root.GetProperty("Server").GetString()??"",rows,username);break;
                    }
                    if(report is not null)break;
                }
            }finally{try{if(!process.HasExited)process.Kill(true);}catch{}}
            await process.WaitForExitAsync(CancellationToken.None);await errors;
            timeout.Token.ThrowIfCancellationRequested();
            if(report is null)throw new InvalidOperationException("The audit ended without a complete report. No successful result was assumed.");
            audit.Record(SecurityEventType.DiagnosticAuditCompleted,SecuritySeverity.Info,actor,request.Target,$"Audit {id}; {DiagnosticAuditPolicy.Summary(report)}.");
            return report;
        }catch(OperationCanceledException){
            audit.Record(SecurityEventType.DiagnosticAuditCancelled,SecuritySeverity.Warning,actor,request.Target,$"Audit {id} cancelled or timed out; no complete report returned.");throw;
        }catch(Exception) when(cancellation.IsCancellationRequested){
            audit.Record(SecurityEventType.DiagnosticAuditCancelled,SecuritySeverity.Warning,actor,request.Target,$"Audit {id} cancelled; no complete report returned.");throw new OperationCanceledException(cancellation);
        }catch{
            audit.Record(SecurityEventType.DiagnosticAuditFailed,SecuritySeverity.Warning,actor,request.Target,$"Audit {id} failed; no complete report returned. Credentials and passwords excluded.");throw;
        }
    }
}

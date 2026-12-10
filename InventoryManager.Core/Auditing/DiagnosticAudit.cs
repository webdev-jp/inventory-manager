using System.Net;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.Auditing;

public enum DiagnosticAuditKind { Device, LapsDomain, GroupHistory }
public sealed record DiagnosticAuditRequest(DiagnosticAuditKind Kind,string Target,string Domain,string Server="",bool IncludeDisabled=true);
public sealed record DiagnosticAuditRow(string Target,string Check,string Result,string Finding,string Evidence,string Recommendation);
public sealed record DiagnosticAuditReport(string Id,string Actor,DateTimeOffset StartedUtc,DateTimeOffset FinishedUtc,
    DiagnosticAuditRequest Request,string Server,IReadOnlyList<DiagnosticAuditRow> Rows,string AdIdentity="");

public static class DiagnosticAuditPolicy
{
    public static bool CanRun(string actor)=>actor.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase);
    public static void Validate(string actor,DiagnosticAuditRequest request)
    {
        if(!CanRun(actor))throw new UnauthorizedAccessException("Run Audit is currently available only to suexampleowner.");
        if(!Enum.IsDefined(request.Kind))throw new ArgumentException("Choose an audit type.");
        if(request.Kind!=DiagnosticAuditKind.LapsDomain && string.IsNullOrWhiteSpace(request.Target))throw new ArgumentException("Enter a device or group name.");
        foreach(var value in new[]{request.Target,request.Domain,request.Server})
            if(value.Length>512||value.Any(char.IsControl))throw new ArgumentException("The audit target or server is invalid.");
        if(string.IsNullOrWhiteSpace(request.Domain))throw new ArgumentException("The AD domain is required.");
    }
    public static string Summary(DiagnosticAuditReport report)=>
        $"{report.Rows.Count} checks: "+string.Join(", ",report.Rows.GroupBy(r=>r.Result).OrderBy(g=>g.Key).Select(g=>$"{g.Count()} {g.Key}"));
}

public static class DiagnosticAuditReportWriter
{
    public static string Html(DiagnosticAuditReport report)
    {
        static string H(string? value)=>WebUtility.HtmlEncode(value??"");
        var text=new StringBuilder("<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Inventory Manager audit</title><style>body{font:15px Arial;margin:32px;color:#17212b}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccd4df;padding:9px;text-align:left;vertical-align:top;white-space:pre-wrap;overflow-wrap:anywhere}th{background:#eaf0f8}small{color:#536274}@media print{body{margin:12px}thead{display:table-header-group}}</style><body><h1>Inventory Manager audit</h1>");
        var eastern=TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        text.Append($"<p><b>{H(report.Request.Kind.ToString())}</b> · {H(report.Request.Target.Length>0?report.Request.Target:"All AD computers")}<br>Run by: {H(report.Actor)} · AD identity: {H(report.AdIdentity)} · AD server: {H(report.Server)}<br>Completed: {H(TimeZoneInfo.ConvertTime(report.FinishedUtc,eastern).ToString("yyyy-MM-dd h:mm:ss tt zzz"))}<br>Disabled accounts included: {report.Request.IncludeDisabled}</p><p>{H(DiagnosticAuditPolicy.Summary(report))}</p><p>Read-only snapshot. Not checked, unavailable and timed-out results are not confirmed failures. AD logon timestamps may lag actual activity. Recommendations were not performed. No passwords are included.</p><table><thead><tr>");
        foreach(var header in new[]{"Target","Check","Result","Finding","Evidence","Recommended next step"})text.Append("<th>"+H(header)+"</th>");
        text.Append("</tr></thead><tbody>");
        foreach(var row in report.Rows){text.Append("<tr>");foreach(var cell in Cells(row))text.Append("<td>"+H(cell)+"</td>");text.Append("</tr>");}
        return text.Append("</tbody></table></body></html>").ToString();
    }
    public static string Csv(DiagnosticAuditReport report)
    {
        static string Q(string text){if(text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '\t' or '\r')text="'"+text;return "\""+text.Replace("\"","\"\"")+"\"";}
        var lines=new[]{new[]{"Target","Check","Result","Finding","Evidence","Recommended next step"}}.Concat(report.Rows.Select(Cells));
        return string.Join("\r\n",lines.Select(row=>string.Join(",",row.Select(Q))))+"\r\n";
    }
    private static string[] Cells(DiagnosticAuditRow row)=>[row.Target,row.Check,row.Result,row.Finding,row.Evidence,row.Recommendation];
    public static void Save(DiagnosticAuditReport report,string path)
    {
        var extension=Path.GetExtension(path).ToLowerInvariant();
        var content=extension switch {".html"=>Html(report),".csv"=>Csv(report),".json"=>JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}),_=>throw new ArgumentException("Choose HTML, CSV or JSON.")};
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,content,new UTF8Encoding(true));File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}
    }
}

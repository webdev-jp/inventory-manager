using InventoryManager.Core.Auditing;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class DiagnosticAuditTests
{
    private static DiagnosticAuditReport Report(params DiagnosticAuditRow[] rows)=>new("id","suexampleowner",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,new(DiagnosticAuditKind.Device,"LAB-VC-L49","example.local"),"dc.example.local",rows);
    [Theory]
    [InlineData("suexampleowner",true)]
    [InlineData("SUEXAMPLEOWNER",true)]
    [InlineData("suexampletech2",false)]
    [InlineData("exampleowner",false)]
    [InlineData("suexampleowner2",false)]
    public void PilotAccessIsExact(string actor,bool allowed)=>Assert.Equal(allowed,DiagnosticAuditPolicy.CanRun(actor));

    [Fact]
    public async Task UnauthorizedOperatorsCannotStartAHelper()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>new DiagnosticAuditService(new FakeAdService(),NullSecurityAudit.Instance,"suexampletech2").RunAsync(new(DiagnosticAuditKind.Device,"LAB-VC-L49","example.local"),null,CancellationToken.None));
    }
    [Fact]
    public void RequestValidationRejectsInvalidInputs()
    {
        Assert.Throws<ArgumentException>(()=>DiagnosticAuditPolicy.Validate("suexampleowner",new(DiagnosticAuditKind.Device,"","example.local")));
        Assert.Throws<ArgumentException>(()=>DiagnosticAuditPolicy.Validate("suexampleowner",new(DiagnosticAuditKind.Device,"LAB-VC-L49\nother","example.local")));
        Assert.Throws<ArgumentException>(()=>DiagnosticAuditPolicy.Validate("suexampleowner",new((DiagnosticAuditKind)999,"LAB-VC-L49","example.local")));
        DiagnosticAuditPolicy.Validate("suexampleowner",new(DiagnosticAuditKind.LapsDomain,"","example.local"));
    }
    [Fact]
    public void HtmlEscapesDeviceAndEvidenceAndDescribesLimits()
    {
        var html=DiagnosticAuditReportWriter.Html(Report(new DiagnosticAuditRow("<script>alert(1)</script>","LAPS","Unavailable","Not verified","<img src=x>","Check permissions")));
        Assert.DoesNotContain("<script>",html);Assert.Contains("&lt;script&gt;",html);Assert.Contains("&lt;img",html);
        Assert.Contains("not confirmed failures",html);Assert.Contains("No passwords",html);
    }
    [Theory]
    [InlineData("=HYPERLINK(\"example\")")]
    [InlineData("  +cmd")]
    [InlineData("-cmd")]
    [InlineData("@formula")]
    public void CsvNeutralizesSpreadsheetFormulas(string value)
    {
        var csv=DiagnosticAuditReportWriter.Csv(Report(new DiagnosticAuditRow(value,"LAPS","Unauthorized","A,B","Line1\r\nLine2","Next")));
        Assert.Contains("\"'",csv);Assert.Contains("\"A,B\"",csv);Assert.Contains("\"Line1\r\nLine2\"",csv);
    }
    [Fact]
    public void SummaryKeepsUnavailableSeparateFromConfirmedDenial()
    {
        var summary=DiagnosticAuditPolicy.Summary(Report(new DiagnosticAuditRow("one","LAPS","Unauthorized","","",""),new DiagnosticAuditRow("two","LAPS","Unavailable","","","")));
        Assert.Contains("1 Unauthorized",summary);Assert.Contains("1 Unavailable",summary);
    }
    [Theory]
    [InlineData(SecurityEventType.DiagnosticAuditRequested)]
    [InlineData(SecurityEventType.DiagnosticAuditCompleted)]
    [InlineData(SecurityEventType.DiagnosticAuditFailed)]
    [InlineData(SecurityEventType.DiagnosticAuditCancelled)]
    [InlineData(SecurityEventType.DiagnosticAuditReportExported)]
    public void AuditsNeverCreateHelpdeskTickets(SecurityEventType type)=>Assert.Null(TicketUpdateEvidence.From(new(DateTimeOffset.UtcNow.ToString("o"),"suexampleowner","PC",type,SecuritySeverity.Info,"device","ticket 12345"),[]));

    [Fact]
    public void ReportFilesAreWrittenWithoutInventoryChanges()
    {
        var folder=Path.Combine(Path.GetTempPath(),"AuditReportTest-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try {var path=Path.Combine(folder,"report.html");DiagnosticAuditReportWriter.Save(Report(),path);Assert.Contains("Inventory Manager audit",File.ReadAllText(path));Assert.Single(Directory.GetFiles(folder));Assert.Throws<ArgumentException>(()=>DiagnosticAuditReportWriter.Save(Report(),Path.Combine(folder,"report.exe")));}
        finally {Directory.Delete(folder,true);}
    }
}

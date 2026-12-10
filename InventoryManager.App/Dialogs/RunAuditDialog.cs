using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Auditing;
using InventoryManager.Core.Models;
using InventoryManager.Core.Security;

namespace InventoryManager.App.Dialogs;

public sealed class RunAuditDialog : Form
{
    private readonly ComboBox _kind=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=230};
    private readonly TextBox _target=new(){Width=190};
    private readonly TextBox _server=new(){Width=250,PlaceholderText="Automatically select a domain controller"};
    private readonly CheckBox _disabled=new(){Text="Include disabled computers",Checked=true,AutoSize=true};
    private readonly Button _run=new(){Text="Run Audit",AutoSize=true};
    private readonly Button _cancel=new(){Text="Close",AutoSize=true};
    private readonly Button _save=new(){Text="Export report…",AutoSize=true,Enabled=false};
    private readonly Button _open=new(){Text="Open report",AutoSize=true,Enabled=false};
    private readonly TextBox _filter=new(){Width=210,PlaceholderText="Filter findings"};
    private readonly Label _status=new(){Dock=DockStyle.Bottom,Height=52,Padding=new Padding(8),Text="Choose an audit. No changes are made to AD or devices."};
    private readonly DataGridView _grid=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AutoGenerateColumns=true,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect};
    private readonly IAdService _ad;
    private readonly ISecurityAudit _audit;
    private readonly string _actor,_domain,_reportFolder;
    private readonly InventoryItem[] _inventory;
    private CancellationTokenSource? _running;
    private DiagnosticAuditReport? _report;
    private string _reportHtml="";

    public RunAuditDialog(IAdService ad,ISecurityAudit audit,string actor,string domain,string reportFolder,IReadOnlyList<InventoryItem> inventory,string device="")
    {
        if(!DiagnosticAuditPolicy.CanRun(actor))throw new UnauthorizedAccessException("Run Audit is currently available only to suexampleowner.");
        _ad=ad;_audit=audit;_actor=actor;_domain=domain;_reportFolder=reportFolder;_inventory=inventory.Select(i=>i.Clone()).ToArray();
        Text="Run Audit";Size=new Size(1150,720);MinimumSize=new Size(850,540);StartPosition=FormStartPosition.CenterParent;
        _kind.Items.AddRange(["Device: AD, inventory, network & LAPS","LAPS access across AD","AD group creation history"]);_kind.SelectedIndex=0;_target.Text=device;
        var top=new FlowLayoutPanel{Dock=DockStyle.Top,Height=112,Padding=new Padding(8),WrapContents=true};
        top.Controls.AddRange([new Label{Text="Audit:",AutoSize=true,Padding=new Padding(0,6,0,0)},_kind,new Label{Text="Device / group:",AutoSize=true,Padding=new Padding(0,6,0,0)},_target,_disabled]);
        top.SetFlowBreak(_disabled,true);
        top.Controls.AddRange([new Label{Text="AD server:",AutoSize=true,Padding=new Padding(0,6,0,0)},_server,new Label{Text="AD identity: "+(ad.Credentials?.Username??"Not signed in"),AutoSize=true,Padding=new Padding(8,6,0,0)}]);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=46,Padding=new Padding(8)};buttons.Controls.AddRange([_run,_cancel,_save,_open,_filter]);
        _kind.SelectedIndexChanged+=(_,_)=>{_target.Enabled=_kind.SelectedIndex!=1;_disabled.Enabled=_kind.SelectedIndex==1;};_disabled.Enabled=false;
        _run.Click+=async(_,_)=>await RunAsync();_cancel.Click+=(_,_)=>{if(_running is null)Close();else{_running.Cancel();_status.Text="Stopping audit…";}};
        _save.Click+=(_,_)=>Export();_open.Click+=(_,_)=>{try{Process.Start(new ProcessStartInfo(_reportHtml){UseShellExecute=true});}catch(Exception ex){MessageBox.Show(this,ex.Message,"Open report");}};
        _filter.TextChanged+=(_,_)=>DisplayRows();
        FormClosing+=(_,e)=>{if(_running is not null){_running.Cancel();e.Cancel=true;_status.Text="Stopping audit. Close this window once it stops.";}};
        Controls.Add(_grid);Controls.Add(top);Controls.Add(_status);Controls.Add(buttons);
    }

    private async Task RunAsync()
    {
        if(_running is not null)return;
        _running=new();var token=_running.Token;
        _run.Enabled=_save.Enabled=_open.Enabled=_kind.Enabled=_target.Enabled=_server.Enabled=_disabled.Enabled=false;_cancel.Text="Cancel audit";
        _report=null;_grid.DataSource=null;_status.Text="Starting read-only audit…";
        try{
            var kind=(DiagnosticAuditKind)_kind.SelectedIndex;
            var request=new DiagnosticAuditRequest(kind,kind==DiagnosticAuditKind.LapsDomain?"":_target.Text.Trim(),_domain,_server.Text.Trim(),_disabled.Checked);
            var report=await new DiagnosticAuditService(_ad,_audit,_actor).RunAsync(request,new Progress<string>(message=>{if(!IsDisposed)_status.Text=message;}),token);
            if(kind==DiagnosticAuditKind.Device)report=await AddDeviceChecksAsync(report,token);
            token.ThrowIfCancellationRequested();_report=report;DisplayRows();
            var name=$"Audit_{kind}_{DateTime.Now:yyyyMMdd_HHmmss}_{report.Id[..8]}";
            try{
                Directory.CreateDirectory(_reportFolder);_reportHtml=Path.Combine(_reportFolder,name+".html");
                DiagnosticAuditReportWriter.Save(report,_reportHtml);DiagnosticAuditReportWriter.Save(report,Path.Combine(_reportFolder,name+".json"));
                _audit.Record(SecurityEventType.DiagnosticAuditReportExported,SecuritySeverity.Info,_actor,report.Request.Target,$"Audit {report.Id}; shared report {_reportHtml}.");
                _open.Enabled=true;_status.Text=DiagnosticAuditPolicy.Summary(report)+". Shared report saved; use Export report for a local copy.";
            }catch{_audit.Record(SecurityEventType.DiagnosticAuditFailed,SecuritySeverity.Warning,_actor,report.Request.Target,$"Audit {report.Id}; shared report save failed. Results remain available for local export.");_status.Text=DiagnosticAuditPolicy.Summary(report)+". Shared report could not be saved. Use Export report to save a local copy.";}
            _save.Enabled=true;
        }catch(OperationCanceledException){_status.Text="Audit cancelled or timed out. No complete report generated.";}
        catch(Exception ex){_status.Text="Audit could not complete: "+ex.Message;}
        finally{_running.Dispose();_running=null;_run.Enabled=_kind.Enabled=_server.Enabled=true;_target.Enabled=_kind.SelectedIndex!=1;_disabled.Enabled=_kind.SelectedIndex==1;_cancel.Text="Close";}
    }

    private async Task<DiagnosticAuditReport> AddDeviceChecksAsync(DiagnosticAuditReport report,CancellationToken token)
    {
        var rows=report.Rows.ToList();var device=report.Rows.FirstOrDefault()?.Target??report.Request.Target;
        var matches=_inventory.Where(i=>i.DeviceName.Equals(device,StringComparison.OrdinalIgnoreCase)).ToArray();
        rows.Add(new(device,"Inventory record",matches.Length==0?"Not in inventory":matches.Length>1?"Duplicate records":"Recorded",$"{matches.Length} matching inventory record(s).",string.Join("\n",matches.Select(i=>$"Status: {i.Status}; model: {i["Model"]}; serial: {i["SerialNumber"]}; assigned username: {i.Username}; ESET (recorded): {i["ESET"]}; Splashtop (recorded): {i["Splashtop"]}")),"Inventory software flags are recorded values, not live protection or service checks."));
        try{
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var host=device+"."+_domain;var addresses=await Dns.GetHostAddressesAsync(host,timeout.Token);
            rows.Add(new(device,"DNS","Resolved",host,string.Join(", ",addresses.Select(a=>a.ToString())),"DNS resolution does not confirm the device is online or that the address is current."));
            var address=addresses.FirstOrDefault(a=>a.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork)??addresses.FirstOrDefault();
            if(address is not null){using var ping=new Ping();var reply=await ping.SendPingAsync(address,1500).WaitAsync(token);rows.Add(new(device,"ICMP response",reply.Status==IPStatus.Success?"Responded":"No response",reply.Status.ToString(),address+"; round trip: "+reply.RoundtripTime+" ms","No response may mean ICMP is blocked; it does not prove the device is offline."));}
        }catch(OperationCanceledException)when(!token.IsCancellationRequested){rows.Add(new(device,"DNS / response","Timed out","The network check timed out.","","Check DNS and network connectivity."));}
        catch(Exception)when(!token.IsCancellationRequested){rows.Add(new(device,"DNS / response","Unavailable","The network check could not complete.","","Check DNS, ICMP restrictions and network connectivity. Offline status was not assumed."));}
        token.ThrowIfCancellationRequested();return report with{Rows=rows,FinishedUtc=DateTimeOffset.UtcNow};
    }

    private void DisplayRows()
    {
        if(_report is null)return;var filter=_filter.Text.Trim();
        _grid.DataSource=_report.Rows.Where(r=>filter.Length==0||string.Join(" ",r.Target,r.Check,r.Result,r.Finding,r.Evidence,r.Recommendation).Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach(DataGridViewColumn column in _grid.Columns)column.Width=column.Name switch {"Target"=>125,"Check"=>160,"Result"=>135,"Finding"=>320,_=>400};
    }
    private void Export()
    {
        if(_report is null)return;
        using var dialog=new SaveFileDialog{Title="Export audit report",Filter="HTML report (*.html)|*.html|CSV for Excel (*.csv)|*.csv|JSON data (*.json)|*.json",FileName=$"Audit_{_report.Request.Kind}_{DateTime.Now:yyyyMMdd_HHmmss}.html",InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)+"\\Downloads",AddExtension=true};
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        try{DiagnosticAuditReportWriter.Save(_report,dialog.FileName);_audit.Record(SecurityEventType.DiagnosticAuditReportExported,SecuritySeverity.Info,_actor,_report.Request.Target,$"Audit {_report.Id}; exported report {dialog.FileName}.");_status.Text="Report exported to "+dialog.FileName;}
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Export audit report");}
    }
}

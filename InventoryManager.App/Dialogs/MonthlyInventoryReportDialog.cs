using InventoryManager.Core.Reporting;
namespace InventoryManager.App.Dialogs;

public sealed class MonthlyInventoryReportDialog : Form
{
    public MonthlyInventoryReportDialog(string inventoryPath,Action<string> log)
    {
        Text="Monthly inventory Excel export";Size=new(720,350);StartPosition=FormStartPosition.CenterParent;MinimumSize=Size;
        var note=new Label{Dock=DockStyle.Top,Height=108,Padding=new(12),Text="Full saved inventory, all statuses, all fields, accessories and assignments.\r\nFirst of every month at 9:00 AM Eastern → your Windows Downloads folder.\r\nInventory Manager can be closed. Your Windows session must be signed in and connected to Contoso. Missed exports catch up on sign-in; the workbook shows the actual snapshot time."};
        var status=new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
        var bar=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=50};
        var enable=new Button{Text="Enable monthly export",AutoSize=true};var disable=new Button{Text="Disable schedule",AutoSize=true};var now=new Button{Text="Export now",AutoSize=true};
        bar.Controls.AddRange([enable,disable,now]);Controls.Add(status);Controls.Add(note);Controls.Add(bar);
        void RefreshStatus(){try{status.Text=MonthlyInventoryReport.Status()+"\r\nDownloads: "+InventoryWorkbookExporter.DownloadsDirectory();}catch(Exception ex){status.Text=ex.Message;}}
        enable.Click+=(_,_)=>{try{using var ticket=InventoryManager.Core.Tickets.TicketRequirement.Begin();MonthlyInventoryReport.Register(inventoryPath);log("Monthly full inventory export enabled for this Windows user: first of each month at 9 AM Eastern.");RefreshStatus();}catch(Exception ex){status.Text=ex.Message;log("Monthly report setup failed: "+ex.Message);}};
        disable.Click+=(_,_)=>{try{using var ticket=InventoryManager.Core.Tickets.TicketRequirement.Begin();MonthlyInventoryReport.Remove();log("Monthly inventory export schedule disabled for this Windows user.");RefreshStatus();}catch(Exception ex){status.Text=ex.Message;}};
        now.Click+=async(_,_)=>{bar.Enabled=false;status.Text="Preparing full inventory workbook...";try{using var ticket=InventoryManager.Core.Tickets.TicketRequirement.Begin();var path=await Task.Run(()=>MonthlyInventoryReport.Run(inventoryPath,false));status.Text="Exported: "+path;log("Full inventory Excel export saved: "+path);}catch(Exception ex){status.Text="Export failed: "+ex.Message;log(status.Text);}finally{bar.Enabled=true;}};
        RefreshStatus();
    }
}

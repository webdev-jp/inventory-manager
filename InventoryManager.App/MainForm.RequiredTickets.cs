using InventoryManager.App.Dialogs;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private volatile string _activeTaskTicket="";
    private void InitializeRequiredTickets()
    {
        TicketRequirement.Configure(ResolveTaskTicket,()=>_activeTaskTicket,value=>_activeTaskTicket=value,()=>_suUsername,reference=>
        {
            if(_audit is not Core.Security.SecurityEventLog ledger)throw new InvalidOperationException("Shared audit logging is required for Skip ticket.");
            ledger.RecordRequired(Core.Security.SecurityEventType.OwnerTicketBypassUsed,Core.Security.SecuritySeverity.Warning,_suUsername,"Ticket requirement",
                $"Owner selected Skip ticket for an action. Override reference: {reference}. Ticket emails are suppressed; platform permissions and account protection checks remain enforced.");
        });
        // An action can use several forms and worker threads. Keep its confirmed choice
        // through those handoffs, then clear it before the next main-window command.
        Shown+=(_,_)=>WireTaskTicketBoundaries(this);
        FormClosed+=(_,_)=>TicketRequirement.Clear();
        System.Threading.ThreadExceptionEventHandler validation=(_,e)=>{
            if(e.Exception is TicketRequiredException)MessageBox.Show(this,e.Exception.Message,"Ticket required",MessageBoxButtons.OK,MessageBoxIcon.Information);
            else{using var dialog=new ThreadExceptionDialog(e.Exception);if(dialog.ShowDialog(this)==DialogResult.Abort)Application.Exit();}
        };
        Application.ThreadException+=validation;FormClosed+=(_,_)=>Application.ThreadException-=validation;
    }
    private void WireTaskTicketBoundaries(Control control)
    {
        if(control is Button button){button.MouseDown+=(_,_)=>_activeTaskTicket="";button.KeyDown+=(_,e)=>{if(e.KeyCode is Keys.Enter or Keys.Space)_activeTaskTicket="";};}
        if(control is MenuStrip menu)foreach(var item in menu.Items.OfType<ToolStripMenuItem>())item.DropDownOpening+=(_,_)=>_activeTaskTicket="";
        if(control.ContextMenuStrip is {} context)context.Opening+=(_,_)=>_activeTaskTicket="";
        foreach(Control child in control.Controls)WireTaskTicketBoundaries(child);
    }
    private string ResolveTaskTicket()
    {
        if(InvokeRequired)return (string)Invoke(new Func<string>(ResolveTaskTicket));
        try{return TicketRequirement.Validate(_activeTaskTicket);}catch(TicketRequiredException){}
        return _activeTaskTicket = RequiredTicketField.CanOfferSkip
            ? TicketRequirement.NewBypass()
            : TicketRequirement.NewRequest();
    }
}


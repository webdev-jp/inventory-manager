using InventoryManager.App.Dialogs;
using InventoryManager.Core.Auditing;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private RunAuditDialog? _runAuditDialog;
    private void ShowRunAudit(string device="")
    {
        if(!DiagnosticAuditPolicy.CanRun(_suUsername))return;
        if(_runAuditDialog is {IsDisposed:false}){_runAuditDialog.Activate();return;}
        _runAuditDialog=new(_adService,_audit,_suUsername,_adDomainFqdn,
            Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!,"Logs","Reports","Audits",_suUsername),_store.Items,device);
        _runAuditDialog.Show(this);
    }
}

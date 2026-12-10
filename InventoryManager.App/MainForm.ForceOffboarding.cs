using InventoryManager.Core.Logging;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private void RestoreSavedOffboarding(string username)
    {
        if(!OwnerToolsVisible)return;
        InventoryManager.Core.Models.InventoryItem? locked=null;
        var launched=false;
        try
        {
            var sid=_adService.GetUserSid(username)??throw new InvalidOperationException("The AD identity could not be verified.");
            var parent=Path.GetDirectoryName(OffboardingLogStore.Reserve(_appLog.LogDirectory,username))!;
            var file=Directory.Exists(parent)?Directory.EnumerateFiles(parent,OffboardingOutcomeEvaluator.SessionFileSearchPattern,SearchOption.AllDirectories)
                .OrderByDescending(f=>Path.GetFileName(Path.GetDirectoryName(f)),StringComparer.Ordinal).FirstOrDefault():null;
            if(file is null)throw new InvalidOperationException("No saved offboarding run exists for this person.");
            var session=OffboardingOutcomeEvaluator.TryParseSession(TryReadAllText(file))??throw new InvalidOperationException("The saved run is unreadable.");
            if(string.IsNullOrWhiteSpace(session.ClosedAt))throw new InvalidOperationException("Close the offboarding tool before restoring its saved run.");
            var outcome=OffboardingOutcomeEvaluator.Evaluate(session,username,sid);
            if(outcome.Kind is not (OffboardingOutcomeKind.Succeeded or OffboardingOutcomeKind.CompletedWithErrors))throw new InvalidOperationException("No matching real offboarding run exists for the current AD identity.");
            var item=_store.Items.FirstOrDefault(i=>i.Username.Equals(username,StringComparison.OrdinalIgnoreCase))??throw new InvalidOperationException("No inventory person record exists for this account.");
            if(!ConfirmOffboardingUndo(item.DeviceName,username,outcome))return;
            locked=TryAcquireEditLock(item.Id,"restored");if(locked is null)return;
            if(!OwnerToolsVisible||_adService.GetUserSid(username)!=sid)throw new InvalidOperationException("The operator or AD identity changed.");
            launched=StartOffboardingUndo(item.Id,item.DeviceName,username,file,outcome.Ticket);
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Restore offboarding",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{if(locked is not null&&!launched)ReleaseOffboardLock(locked.Id);}
    }
    private void ForceCompleteSavedOffboarding(string username)
    {
        if(!OwnerToolsVisible)return;
        try
        {
            var sid=_adService.GetUserSid(username)??throw new InvalidOperationException("The AD identity could not be verified.");
            var parent=Path.GetDirectoryName(OffboardingLogStore.Reserve(_appLog.LogDirectory,username))!;
            var file=Directory.Exists(parent)?Directory.EnumerateFiles(parent,OffboardingOutcomeEvaluator.SessionFileSearchPattern,SearchOption.AllDirectories)
                .OrderByDescending(f=>Path.GetFileName(Path.GetDirectoryName(f)),StringComparer.Ordinal).FirstOrDefault():null;
            if(file is null)throw new InvalidOperationException("No saved offboarding run exists for this person.");
            var session=OffboardingOutcomeEvaluator.TryParseSession(TryReadAllText(file))??throw new InvalidOperationException("The saved run is unreadable.");
            if(string.IsNullOrWhiteSpace(session.ClosedAt))throw new InvalidOperationException("Close the offboarding tool before reviewing its saved run.");
            if(Directory.EnumerateFiles(Path.GetDirectoryName(file)!,OffboardingOutcomeEvaluator.UndoReportFileSearchPattern).Any())
                throw new InvalidOperationException("This run has an undo report. Review or restart the offboarding instead of completing an undone run.");
            var outcome=OffboardingOutcomeEvaluator.Evaluate(session,username,sid);
            if(outcome.Kind!=OffboardingOutcomeKind.CompletedWithErrors)throw new InvalidOperationException("This account has no incomplete offboarding run for its current AD identity.");
            var marker=file+".force-completed.json";
            if(File.Exists(marker))throw new InvalidOperationException("This run was already force completed. Review Ticket email updates instead of creating another message.");
            if(MessageBox.Show(this,$"Force complete account offboarding for {username}?\r\n\r\nUnfinished actions:\r\n"+string.Join("\r\n",outcome.FailedSteps.Select(s=>"• "+s))+"\r\n\r\nConfirm you reviewed these actions and accept completion. This option does not change the device, replay account actions, or mark failed steps as verified.","Force complete offboarding",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(!OwnerToolsVisible||_adService.GetUserSid(username)!=sid)throw new InvalidOperationException("The operator or AD identity changed. Reload the person.");
            var reference = Dialogs.RequiredTicketField.ChooseLinkedAction(this, outcome.Ticket ?? "", "Offboarding completion ticket");
            if (reference is null) return;
            using var ticket = Core.Tickets.TicketRequirement.Begin(reference);
            var detail=$"Owner force completed saved account offboarding. Session: {file}; Unfinished: {string.Join(" | ",outcome.FailedSteps)}";
            _audit.Record(SecurityEventType.OwnerTicketBypassUsed,SecuritySeverity.Warning,_suUsername,username,detail);
            ReportTicketAction("Account offboarding",username,$"Offboarding for {username} has been successfully completed.",reference);
            File.WriteAllText(marker,System.Text.Json.JsonSerializer.Serialize(new{Username=username,UserSid=sid,Actor=_suUsername,At=DateTimeOffset.UtcNow,Skipped=outcome.FailedSteps}));
            Log(detail,AppLogLevel.Warning);
            MessageBox.Show(this, Core.Tickets.TicketRequirement.IsBypass(Core.Tickets.TicketRequirement.Current)
                ? "Account offboarding marked complete. Ticket skipped."
                : "Account offboarding marked complete. Its completion email is queued.", "Force complete offboarding", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"Force complete offboarding",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
}
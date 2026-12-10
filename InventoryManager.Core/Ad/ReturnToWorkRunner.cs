using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Ad;

public sealed class ReturnToWorkRunner(IAdService ad,ISecurityAudit audit,string actor,ReturnToWorkStore store)
{
    public static bool SameAccount(UserNameSnapshot expected,UserNameSnapshot actual)=>
        UserNameChangePolicy.SameIdentityAndEmail(expected,actual with{Server=expected.Server,DistinguishedName=expected.DistinguishedName});

    private void Record(SecurityEventType type,SecuritySeverity severity,ReturnToWorkJob job,string detail)
    {
        if(audit is SecurityEventLog ledger)ledger.RecordRequired(type,severity,actor,job.Before.Identity.Username,detail);
        else audit.Record(type,severity,actor,job.Before.Identity.Username,detail);
    }
    private void Step(ReturnToWorkJob job,string name,string state,string detail)
    {
        job.Steps[name]=state;store.Save(job);
        Record(SecurityEventType.ReturnToWorkStep,SecuritySeverity.Info,job,name+": "+state+". "+detail);
    }
    public async Task<ReturnToWorkJob> Run(string id,string password,string confirmation,Func<ReturnToWorkJob,Task> cloud,Func<ReturnToWorkJob,bool> device,Action? checkPending=null)
    {
        using var lease=store.Acquire(id);var job=store.Get(id);
        if(job.Status=="Completed")throw new InvalidOperationException("This return to work is already completed.");
        using var ticket=TicketRequirement.Begin(TicketRequirement.Validate(job.Ticket));
        var service=new UserReactivationService(ad,audit,actor);service.CheckAccess(job.Before.Identity.Username);
        checkPending?.Invoke();
        var current=ad.GetUserReactivationSnapshot(job.Before.Identity.Username);
        if(!SameAccount(job.Before.Identity,current.Identity))throw new InvalidOperationException("The queued AD account identity or email changed. No changes were made.");
        if(job.ResetPassword && job.Steps.GetValueOrDefault("Password")!="Verified" && (string.IsNullOrWhiteSpace(password)||password!=confirmation))
            throw new InvalidOperationException("Enter and confirm the returning employee's temporary password.");
        Record(SecurityEventType.ReturnToWorkRequested,SecuritySeverity.Warning,job,$"Reviewed return-to-work job {job.Id}; ticket {job.Ticket}; OU {job.DestinationOu}; restore {job.Groups.Length} AD groups; cloud mailbox, license and distribution review required. Remove reviewed manager grants: {job.RemoveManagerAccess}.");
        job.Status="Running";job.Error="";store.Save(job);
        try
        {
            checkPending?.Invoke();
            Step(job,"AD account","Running","Enable/move/unlock requested.");
            if(!current.Enabled)current=service.Apply(current,job.DestinationOu,job.Unlock,job.Ticket);
            else
            {
                if(!current.ParentDn.Equals(job.DestinationOu.Length>0?job.DestinationOu:job.Before.ParentDn,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The enabled account is in a different OU from the saved return-to-work plan. Review AD before continuing.");
                if(job.Unlock){ad.ForceUnlockUser(current.Identity.Username,current.Identity.Sid);current=ad.GetUserReactivationSnapshot(current.Identity.Username);}
            }
            if(!current.Enabled || !SameAccount(job.Before.Identity,current.Identity) || (job.Unlock&&current.LockoutTime!=0))throw new InvalidOperationException("Enabled/unlocked AD state is not verified.");
            Step(job,"AD account","Verified","Enabled state, OU and selected unlock read back.");
            if(!job.ResetPassword)Step(job,"Password","Not required","Operator elected to retain the existing password.");
            else if(job.Steps.GetValueOrDefault("Password")!="Verified")
            {
                Step(job,"Password","Running","Reset requested; password excluded from saved job and audit.");
                var reset=new PasswordResetService(ad,audit,actor);var target=reset.Resolve(current.Identity.Username);
                var result=reset.Reset(target,password,confirmation,true,job.Ticket);
                if(!result.Unlocked||!result.MustChangeApplied||result.Warning is not null)throw new InvalidOperationException("Password reset or change-at-next-logon was not fully verified. Check AD before retrying.");
                Step(job,"Password","Verified","Temporary password set; change at next sign-in verified.");
            }
            password=confirmation="";
            Step(job,"AD profile","Running",$"Restore reviewed description and address-list visibility where AD owns the attribute. Clear prior account expiration: {job.ClearExpiration}.");
            ad.SetUserDescription(current.Identity.Username,job.Access.Description);
            if(ad.GetUser(current.Identity.Username)?.Description!=job.Access.Description)throw new InvalidOperationException("The reviewed AD description was not verified.");
            if(job.ClearExpiration)ad.ClearReturningUserExpiration(current.Identity.Username,current.Identity.Sid);
            else if(current.AccountExpires is null || (current.AccountExpires is >0 and <long.MaxValue && DateTime.FromFileTimeUtc(current.AccountExpires.Value)<=DateTime.UtcNow))throw new InvalidOperationException("The retained account expiration is past or could not be verified. Review the end date in AD or select Clear old account expiration.");
            if(ad.SupportsExchangeSchema())ad.SetUserHiddenFromAddressLists(current.Identity.Username,false);
            Step(job,"AD profile","Verified",$"Description verified. Account expiration cleared and verified: {job.ClearExpiration}. Final address-list visibility is checked through Exchange.");
            Step(job,"AD groups","Running","Restore only reviewed memberships; existing memberships retained.");
            foreach(var selected in job.Groups)
            {
                service.CheckAccess(current.Identity.Username);
                if(!SameAccount(job.Before.Identity,ad.GetUserReactivationSnapshot(current.Identity.Username).Identity))throw new InvalidOperationException("AD identity changed during membership restoration.");
                var group=ad.GetGroupByDistinguishedName(selected.DistinguishedName)??throw new InvalidOperationException("AD group no longer available: "+selected.Name);
                if(group.Sid!=selected.Sid)throw new InvalidOperationException("The AD group identity changed: "+selected.Name);
                var guard=GroupGrantGuard.Evaluate(ad,group.SamAccountName,ad.GetDomainSid(),actor,current.Identity.Username,"Return to work",null,HoneytokenPolicy.Groups,audit);
                if(!guard.Allowed)throw new InvalidOperationException(guard.RefusalReason);
                var verifiedOn=ad.RestoreReturningUserGroup(current,selected);
                Record(SecurityEventType.ReturnToWorkStep,SecuritySeverity.Info,job,$"AD membership verified on {verifiedOn}: {group.Name} ({group.DistinguishedName}). Existing membership was retained or one addition was performed.");
            }
            Step(job,"AD groups","Verified",$"{job.Groups.Length} reviewed groups read back. Synced cloud memberships still require cloud verification.");
            Step(job,"Cloud","Running","Verify cloud identity, license, sign-in, regular mailbox, settings and distribution lists.");
            await cloud(job);
            Step(job,"Cloud","Verified","All selected cloud actions were independently verified.");
            if(!job.DeviceRequired)Step(job,"Device","Not required","Operator selected no device assignment in this workflow.");
            else if(device(job))Step(job,"Device","Verified","Current inventory assignment and enabled AD computer verified.");
            else throw new InvalidOperationException("Assign an enabled current device to the returning employee, then retry this queued job. Cloud steps have been saved.");
            if(!job.Complete)throw new InvalidOperationException("Some required return-to-work steps are not verified.");
            job.Status="Completed";job.CompletedUtc=DateTimeOffset.UtcNow;store.Save(job);
            Record(SecurityEventType.ReturnToWorkCompleted,SecuritySeverity.Info,job,$"Return-to-work job {job.Id} completed; all selected tasks verified; ticket {job.Ticket}.");return job;
        }
        catch(Exception ex)
        {
            foreach(var key in job.Steps.Where(p=>p.Value=="Running").Select(p=>p.Key).ToArray())job.Steps[key]="Incomplete";
            job.Status="Incomplete";job.Error=ex.Message;store.Save(job);
            Record(SecurityEventType.ReturnToWorkFailed,SecuritySeverity.Warning,job,$"Return-to-work job {job.Id} is incomplete; selected actions may have applied. Retry from the queue after review. Ticket: {job.Ticket}.");throw;
        }
    }
}

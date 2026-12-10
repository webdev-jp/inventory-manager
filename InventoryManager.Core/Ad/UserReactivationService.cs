using System.Text.Json;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Ad;

public sealed record UserReactivationSnapshot(UserNameSnapshot Identity, string ParentDn, bool Enabled, long? LockoutTime, long? AccountExpires=null);

public sealed class UserReactivationService(IAdService ad, ISecurityAudit audit, string actor)
{
    public void CheckAccess(string username)=>Check(username);
    private void Check(string username)
    {
        if (ad.Credentials is null) throw new UnauthorizedAccessException("Sign in with your SU account before re-enabling a user.");
        if (string.IsNullOrWhiteSpace(username)) throw new InvalidOperationException("Select a person linked to an AD account.");
        if (HoneytokenPolicy.IsHoneytokenUser(username))
        {
            audit.Record(SecurityEventType.HoneytokenTripped,SecuritySeverity.Critical,actor,username,"Re-enabling a monitored account was refused.");
            throw new InvalidOperationException("This monitored account cannot be re-enabled through Inventory Manager.");
        }
        if (ProtectedAccountPolicy.Load(ad, ad.GetDomainSid()).GetProtectionReason(username) is {} reason)
        {
            audit.Record(SecurityEventType.ProtectedAccountRefused,SecuritySeverity.Warning,actor,username,"Account re-enabling refused: "+reason);
            throw new InvalidOperationException("This protected account cannot be re-enabled through Inventory Manager.");
        }
    }

    public UserReactivationSnapshot Load(string username)
    {
        Check(username);
        var target=ad.GetUserReactivationSnapshot(username);
        if(target.Enabled)throw new InvalidOperationException("This AD account is already enabled. Use Unlock account or Reset AD password if needed.");
        return target;
    }

    public IReadOnlyList<AdOrganizationalUnitInfo> OrganizationalUnits()=>ad.ListOrganizationalUnits();

    public UserReactivationSnapshot Apply(UserReactivationSnapshot expected, string? destinationOu, bool unlock, string ticket)
    {
        Check(expected.Identity.Username);
        ticket=TicketRequirement.Validate(ticket);
        using var choice=TicketRequirement.Begin(ticket);
        destinationOu=destinationOu?.Trim()??"";
        if(expected.Enabled)throw new InvalidOperationException("Reload the disabled account before re-enabling it.");
        var before=ad.GetUserReactivationSnapshot(expected.Identity.Username);
        if(before.Enabled || !UserNameChangePolicy.SameIdentityAndEmail(expected.Identity,before.Identity) || before.ParentDn!=expected.ParentDn)
            throw new InvalidOperationException("The AD account changed since it was loaded. Close this form and reload the person.");
        if(destinationOu.Length>0 && !ad.ListOrganizationalUnits().Any(ou=>ou.DistinguishedName.Equals(destinationOu,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The selected destination OU is no longer available. Reload the OU list.");
        var payload=JsonSerializer.Serialize(new{Before=expected,DestinationOu=destinationOu,Unlock=unlock,Ticket=ticket});
        Record(SecurityEventType.UserReactivationRequested,SecuritySeverity.Warning,expected.Identity.Username,payload,true);
        try
        {
            var result=ad.ReactivateUser(expected,destinationOu,unlock);
            var identity=result.Identity with{DistinguishedName=expected.Identity.DistinguishedName};
            if(!UserNameChangePolicy.SameIdentityAndEmail(expected.Identity,identity) || !result.Enabled ||
                !result.ParentDn.Equals(destinationOu.Length>0?destinationOu:expected.ParentDn,StringComparison.OrdinalIgnoreCase) ||
                (unlock && result.LockoutTime!=0))
                throw new InvalidOperationException("AD did not confirm all selected actions. Some changes may already have applied. Reload the person before retrying.");
            Record(SecurityEventType.UserReactivationCompleted,SecuritySeverity.Info,expected.Identity.Username,
                $"AD account re-enabled and verified on {result.Identity.Server}; OU: {result.ParentDn}; unlock requested and verified: {unlock}; ticket {ticket}. Cloud services, licenses, memberships and devices were not restored.",true);
            return result;
        }
        catch
        {
            Record(SecurityEventType.UserReactivationFailed,SecuritySeverity.Warning,expected.Identity.Username,
                $"Re-enabling the account failed or could not be fully confirmed. Some selected changes may have applied; reload AD before retrying. Ticket: {ticket}.",false);
            throw;
        }
    }

    private void Record(SecurityEventType type,SecuritySeverity severity,string target,string detail,bool required)
    {
        if(required && audit is SecurityEventLog ledger)ledger.RecordRequired(type,severity,actor,target,detail);
        else audit.Record(type,severity,actor,target,detail);
    }
}

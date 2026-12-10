using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

public sealed record PasswordResetTarget(string Username, string Sid, string Name, string DistinguishedName, bool PasswordNeverExpires = false);
public sealed record PasswordResetResult(bool Unlocked, bool MustChangeApplied, string? Warning = null);

public sealed class PasswordResetService(IAdService ad, ISecurityAudit audit, string actor)
{
    private void CheckPermission(string username)
    {
        if (ad.Credentials is null) throw new InvalidOperationException("SU credentials are required. Sign out and sign in to Inventory Manager again.");
        if (HoneytokenPolicy.IsHoneytokenUser(username))
        {
            audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, actor, username, "Password reset refused for monitored account.");
            throw new InvalidOperationException("This account cannot be reset through Inventory Manager.");
        }
        var reason = ProtectedAccountPolicy.Load(ad, ad.GetDomainSid()).GetProtectionReason(username);
        if (reason is not null)
        {
            audit.Record(SecurityEventType.ProtectedAccountRefused, SecuritySeverity.Warning, actor, username, "Password reset refused: " + reason);
            throw new InvalidOperationException("This is a protected administrative account. Manage it directly in AD.");
        }
    }

    public PasswordResetTarget Resolve(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new InvalidOperationException("This person has no linked AD username.");
        CheckPermission(username);
        var user = ad.GetUser(username) ?? throw new InvalidOperationException("The linked user was not found in AD.");
        if (!user.Enabled) throw new InvalidOperationException("This AD account is disabled. Password reset does not enable an account.");
        var sid = ad.GetUserSid(user.SamAccountName);
        if (string.IsNullOrWhiteSpace(sid)) throw new InvalidOperationException("Could not verify the AD account identity.");
        return new(user.SamAccountName, sid, AdUserNaming.FormatName(user.Surname, user.GivenName), user.DistinguishedName, user.PasswordNeverExpires);
    }

    public PasswordResetResult Reset(PasswordResetTarget target, string password, string confirmation, bool mustChange, string ticket)
    {
        ticket = Tickets.TicketReference.Normalize(ticket);
        using var ticketScope=Tickets.TicketRequirement.Begin(ticket);ticket=Tickets.TicketRequirement.Current;
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Enter a new password.");
        if (password != confirmation) throw new ArgumentException("The passwords do not match.");
        if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentException("Enter a ticket number or reason.");
        CheckPermission(target.Username); // Fresh policy check at the time of the write.
        var current = ad.GetUser(target.Username);
        if (current is null || !current.Enabled || !string.Equals(ad.GetUserSid(target.Username), target.Sid, StringComparison.Ordinal))
            throw new InvalidOperationException("The AD account changed or is disabled. Close this dialog and reload the person.");
        audit.Record(SecurityEventType.PasswordResetRequested, SecuritySeverity.Warning, actor, target.Username,
            $"Password reset requested. Ticket/reason: {ticket.Trim().Replace('\r', ' ').Replace('\n', ' ')}. Change at next sign-in: {mustChange}. Clear Password never expires if needed: {mustChange}.");
        PasswordResetResult result;
        try { result = ad.ResetHelpdeskPassword(target.Username, target.Sid, password, mustChange); }
        catch
        {
            // Do not persist exception strings from a password API; they can contain supplied data.
            audit.Record(SecurityEventType.PasswordResetFailed, SecuritySeverity.Warning, actor, target.Username,
                $"AD did not confirm the reset. Check connectivity, reset permissions, and AD password policy. No automatic retry. Ticket/reason: {ticket.Trim().Replace('\r',' ').Replace('\n',' ')}.");
            throw new InvalidOperationException("AD did not confirm the reset. Check the new password against AD policy and confirm your SU account has reset permission. A connection failure can leave the outcome uncertain; no automatic retry was made.");
        }
        try
        {
            audit.Record(SecurityEventType.PasswordResetCompleted, result.Warning is null ? SecuritySeverity.Info : SecuritySeverity.Warning,
                actor, target.Username, $"Password reset confirmed. Unlock confirmed: {result.Unlocked}. Change at next sign-in applied: {result.MustChangeApplied}. Ticket/reason: {ticket.Trim().Replace('\r',' ').Replace('\n',' ')}. {result.Warning}");
        }
        catch { result = result with { Warning = (result.Warning + " Reset succeeded, but completion audit logging failed.").Trim() }; }
        return result;
    }
}

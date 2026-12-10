using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

public sealed class AccountUnlockService(IAdService ad, ISecurityAudit audit, string actor)
{
    public PasswordResetTarget Resolve(string username) => new PasswordResetService(ad, audit, actor).Resolve(username);

    private void Validate(PasswordResetTarget target, string ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentException("Enter a ticket number or reason.");
        var current = Resolve(target.Username); // Recheck enabled state and protected-account policy.
        if (current.Sid != target.Sid) throw new InvalidOperationException("The AD identity changed. Reload the person.");
    }

    private static string Clean(string text) => InventoryManager.Core.Tickets.TicketReference.Normalize(text).Replace('\r', ' ').Replace('\n', ' ');

    public string Unlock(PasswordResetTarget target, string ticket)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(ticket);ticket=InventoryManager.Core.Tickets.TicketRequirement.Current;
        Validate(target, ticket);
        audit.Record(SecurityEventType.AccountUnlockRequested, SecuritySeverity.Warning, actor, target.Username,
            $"Force unlock requested; ticket/reason: {Clean(ticket)}. Password and enabled state are unchanged.");
        try
        {
            var dc = ad.ForceUnlockUser(target.Username, target.Sid);
            audit.Record(SecurityEventType.AccountUnlockCompleted, SecuritySeverity.Info, actor, target.Username,
                $"Unlock write and readback confirmed on {dc}; ticket/reason: {Clean(ticket)}.");
            return dc;
        }
        catch (Exception ex)
        {
            audit.Record(SecurityEventType.AccountUnlockFailed, SecuritySeverity.Warning, actor, target.Username,
                $"Unlock not confirmed; ticket/reason: {Clean(ticket)}. {ex.Message}");
            throw;
        }
    }

    public string PowerShellCommand(PasswordResetTarget target, string ticket, string domain, string logFolder)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(ticket);ticket=InventoryManager.Core.Tickets.TicketRequirement.Current;
        Validate(target, ticket);
        static string Q(string value) => "'" + value.Replace("'", "''") + "'";
        var script = $$"""
            & {
                $ErrorActionPreference = 'Stop'
                $unlockSid = {{Q(target.Sid)}}
                $unlockLogFolder = {{Q(logFolder)}}
                $null = New-Item -ItemType Directory -Path $unlockLogFolder -Force
                $unlockLog = Join-Path $unlockLogFolder ('Unlock_' + [guid]::NewGuid().ToString('N') + '.log')
                Start-Transcript -LiteralPath $unlockLog -ErrorAction Stop
                try {
                    Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1') -ErrorAction Stop
                    $unlockCredential = Microsoft.PowerShell.Security\Get-Credential -Message 'Enter your delegated SU account for account unlock'
                    if (-not $unlockCredential) { throw 'Sign-in cancelled' }
                    Write-Output ('Unlock requested for SID ' + $unlockSid + '; operator: ' + $unlockCredential.UserName + '; ticket/reason: ' + {{Q(Clean(ticket))}})
                    if (-not (Get-Module -ListAvailable ActiveDirectory)) { throw 'The Active Directory PowerShell tools (RSAT) are not installed on this PC. Use the Inventory Manager Unlock account button or install the AD tools.' }
                    Import-Module ActiveDirectory -ErrorAction Stop
                    $unlockDc = [string](Get-ADDomainController -Discover -Writable -DomainName {{Q(domain)}}).HostName
                    $unlockUser = Get-ADUser -Identity $unlockSid -Server $unlockDc -Credential $unlockCredential
                    if (-not $unlockUser.Enabled -or $unlockUser.SamAccountName -ne {{Q(target.Username)}}) { throw 'Account changed or is disabled; reload the person' }
                    Unlock-ADAccount -Identity $unlockSid -Server $unlockDc -Credential $unlockCredential -Confirm:$false -ErrorAction Stop
                    $unlockResult = Get-ADUser -Identity $unlockSid -Server $unlockDc -Credential $unlockCredential -Properties lockoutTime
                    if ($null -eq $unlockResult.lockoutTime -or [long]$unlockResult.lockoutTime -ne 0) { throw 'Unlock sent but not confirmed; account may have relocked' }
                    Write-Output ('Unlock confirmed for ' + $unlockResult.SamAccountName + ' on ' + $unlockDc)
                } catch { Write-Output ('Unlock failed or unconfirmed: ' + $_.Exception.Message); throw }
                finally { Stop-Transcript; $unlockCredential = $null; Write-Host ('Log: ' + $unlockLog); $null = Read-Host 'Press Enter to close' }
            }
            """;
        // A single executable command survives terminal multiline-paste handling and starts
        // a clean Windows PowerShell session instead of inheriting Exchange module conflicts.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var command = $"& {Q(executable)} -NoProfile -EncodedCommand {encoded}";
        audit.Record(SecurityEventType.AccountUnlockCommandCopied, SecuritySeverity.Info, actor, target.Username,
            $"PowerShell unlock command prepared; ticket/reason: {Clean(ticket)}. Copying does not execute an unlock. External execution writes its own transcript to {logFolder}.");
        return command;
    }
}

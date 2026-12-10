<#
.SYNOPSIS
    Inventory Manager — Offboarding (GUI) - fuzzy user search + expandable step registry.

.DESCRIPTION
    Windows Forms offboarding tool for helpdesk staff.

    NEW IN V2:
      - Fuzzy user search: type a partial name/username/email, get a grid of
        matches from AD (uses ANR + wildcard matching), and pick the right one.
      - Step registry: every offboarding action is a self-contained entry in
        $Script:Steps. To add a NEW action, copy one block and edit it - the
        GUI (tabs + checkboxes), confirmation dialog, test mode, and logging
        all pick it up automatically. See "HOW TO ADD A STEP" below.
      - Presets dropdown (Full offboard / AD only / Mailbox only / Nothing).
      - Test mode, per-run transcript + CSV summary, DC-pinned AD operations,
        Exchange-schema detection, and target-OU validation carried over
        from v1 (including fixes from the mike1 test run).

    2026-09-30 review cleanup:
      - Steps run with ErrorAction Stop, so a failed EXO/AD call now fails its
        step instead of being logged as success.
      - Graph/SPO steps use the UPN; EXO steps use the mail address.
      - OneDrive URL and SPO admin URL come from Graph (no hand-built URLs).
      - License removal is blocked unless the mailbox is confirmed Shared and
        doesn't need a license (>50GB, archive, litigation hold). Group-based
        licenses are reported, not attempted.
      - OneDrive archive copies files and retains originals; source deletion is disabled.
        Test mode never grants OneDrive access.
      - Cloud steps reordered: revoke sessions -> archive -> OneDrive access ->
        licenses last. Revoke sessions is on by default.
      - User is re-read from AD at the start of every run; the run is wrapped in
        try/finally and the form is locked while it runs.

.NOTES
    Author: service-admin
    Requires: Windows PowerShell 5.1, ActiveDirectory (RSAT).
    Optional per step: ExchangeOnlineManagement, Microsoft.Graph.Authentication /
    Microsoft.Graph.Users, Microsoft.Online.SharePoint.PowerShell.
#>

#Requires -Version 5.1

param(
    # Optional - pre-fills and auto-runs the AD search box (e.g. a SamAccountName or full name)
    # so the operator lands straight on a candidate list instead of typing it themselves.
    # Passed by Inventory Manager's "Offboard User" action; harmless to omit for a standalone run.
    [string]$PrefillSearch,
    [string]$ExpectedSid,
    [string]$PrefillTicket,
    # Optional - name of Inventory Manager's current-user-only pipe for the shared cloud sign-in (Exchange/Graph access tokens kept in
    # protected app memory for a fixed 30 minutes). Lets this window reuse the last sign-in instead of asking again.
    [string]$CloudSessionPipe,
    # Optional - if set, a JSON session record is kept here for the caller (Inventory Manager):
    # written as soon as the tool starts (so "no file" means the script never ran at all - e.g.
    # blocked by the signature check), rewritten after EVERY Run (who, test mode, ticket, per-step
    # results, and an undo journal of the "before" state of everything a real run changed), and
    # stamped with ClosedAt when the window closes. In -UndoFrom mode it receives the undo report.
    [string]$ResultFile,
    # Optional - UNDO MODE. Path to a session record previously written via -ResultFile. Instead of
    # the normal tool, a small window opens and reverses every journaled change made to -UndoUser
    # by real runs in that session, newest first, then writes an undo report to -ResultFile.
    # Launched by Inventory Manager's "Undo offboarding" button; can also be run by hand.
    [string]$UndoFrom,
    # SamAccountName whose changes to undo (required with -UndoFrom).
    [string]$UndoUser,
    # Optional - path to a PSCredential exported via Export-Clixml (DPAPI-encrypted, readable
    # only by the same Windows user/machine that wrote it). If given, it's imported once, used
    # for every on-prem AD cmdlet call in this script (so offboarding runs as this account
    # rather than whoever is logged into Windows), and the file is deleted immediately after
    # loading - it's a one-time handoff, not something that should linger on disk.
    [string]$CredentialFile,
    [string]$LogDirectory,
    [string]$AccessReportDirectory,
    [switch]$UseBrowserSso
)
# Fail closed unless the helper inherits the authenticated app's actual SU Windows token.
$operatorHelper = Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
$operatorSignature = Get-AuthenticodeSignature -LiteralPath $operatorHelper
if ($operatorSignature.Status -ne 'Valid' -or $operatorSignature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9') { throw 'The SU identity helper signature is invalid. Update Inventory Manager.' }
. $operatorHelper


Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

#region ================= CONFIG =================
$Script:LogPath = if($LogDirectory){$LogDirectory}else{'\\fileserver.example.test\IT-Apps\InventoryAppData\Logs\Offboarding\Standalone'}
$Script:AccessReportPath = if($AccessReportDirectory){$AccessReportDirectory}else{'\\fileserver.example.test\IT-Apps\InventoryAppData\Logs\UserAccess'}
# Only used as a fallback / sanity check - the real SPO admin URL is derived from the
# user's OneDrive host (via Graph) at run time, and a mismatch is logged as a warning.
$Script:SPOAdminUrl       = "https://contoso-admin.sharepoint.com"
# IMPORTANT: this OU must stay INSIDE the Entra Connect sync scope (it is, as of 2026-09-30).
# If it's ever removed, the Move + Delta sync steps soft-delete the user in Entra ID, which
# takes the (shared) mailbox and OneDrive into deleted-retention along with it.
$Script:DefaultDisabledOU = "OU=Disabled users,OU=Domain Users,DC=contoso,DC=local"
$Script:ADSyncServer      = "SYNC-SERVER"
$Script:MaxSearchResults  = 25
$Script:SharedMbxMaxBytes = 50GB   # shared mailboxes over this size still need a license

# --- Credential handling ---
# The offboarding credential is stored in each operator's Windows Credential
# Manager (encrypted per-user by Windows DPAPI). It is NOT stored in this file.
# $Script:CredTarget is the "target name" the credential is saved under.
# On first run, if the credential isn't found, the operator is prompted once
# and it's saved for next time. Set $Script:UseStoredCred = $false to always
# fall back to interactive sign-in prompts instead.
# NOTE: a stored password only works for EXO while that account is NOT subject to
# MFA / Conditional Access. If it's rejected, the tool falls back to the interactive
# sign-in window automatically.
$Script:UseStoredCred = $true
$Script:CredTarget    = "Contoso-Offboarding"     # name in Credential Manager
$Script:Cred          = $null                  # populated at runtime (EXO sign-in)

# On-prem AD credential (separate from $Script:Cred above, which is for EXO only).
# Splat this into every Get-AD*/Set-AD*/Disable-AD*/Move-AD*/Remove-AD* call (and the remote
# ADSync call) so, when a caller supplies -CredentialFile, offboarding's AD actions run as that
# account instead of whoever is logged into Windows. Empty hashtable (no -Credential passed)
# when none was supplied, same pattern Inventory Manager itself uses for this.
$Script:AdCredParams = @{}
if ($CredentialFile) {
    if(-not (Test-Path -LiteralPath $CredentialFile)){throw 'The supplied AD credential file is missing. Windows-session fallback is refused.'}
    try {
        $adCred = Import-Clixml -Path $CredentialFile
        $Script:AdCredParams = @{ Credential = $adCred }
    }
    catch { throw 'Could not load the supplied AD credential file. Windows-session fallback is refused.' }
    finally { Remove-Item -Path $CredentialFile -Force -ErrorAction SilentlyContinue }
}
# Who the AD changes are actually made as - used in the Description stamp and summary.
$Script:OperatorName = if ($Script:AdCredParams.Credential) { $Script:AdCredParams.Credential.UserName } else { $env:USERNAME }
function Test-OwnerTicketBypass {
    return ($null -ne $Script:AdCredParams.Credential -and [string]$Script:AdCredParams.Credential.UserName -imatch '\A(?:Contoso\\)?suexampleowner(?:@contoso\.(?:local|org))?\z')
}

# --- OneDrive -> SharePoint archive target ---
# Departed users' OneDrive files are archived here. Set $Script:ArchiveFolderUrl
# to the destination FOLDER's normal URL (what you see in the browser address bar
# when you open the folder in SharePoint). The tool resolves it via Microsoft
# Graph, creates a per-user subfolder inside it named after the user's
# SamAccountName, and server-side-copies the OneDrive there.
# If path resolution ever fails, it falls back to $Script:ArchiveShareLink
# (a "Copy link" sharing URL to the same folder), so both are worth setting.
$Script:ArchiveFolderUrl = "https://contoso.sharepoint.com/Archived_H_Drives/Exec_IL/IT"
$Script:ArchiveShareLink = "https://contoso.sharepoint.com/:f:/g/Archived_H_Drives/IgDLBx3l6GBQTZKz5WqXX-K6AarcoAOEJanq0JIRJXbQWLA"

# Directory.Read.All: the "What they have access to" tab reads the user's groups, Teams and owned groups.
$Script:GraphScopes = @("User.ReadWrite.All", "Files.ReadWrite.All", "Sites.ReadWrite.All", "Directory.Read.All")
$Script:GraphClientId = '14d82eec-204b-4c2f-b7e8-296a70dab67e'
$Script:GraphAuth = $null
$Script:GraphTenantId = $null
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$Script:UserProps   = @('MemberOf', 'mail', 'Description', 'DistinguishedName', 'Enabled', 'Title', 'Department', 'UserPrincipalName', 'manager')
#endregion

#region ================= SHARED STATE / HELPERS =================
$Script:DC = $null
$Script:HasExchangeSchema = $null
$Script:TargetUser = $null
$Script:Transcripting = $false
$Script:Running = $false
$Script:SpoConnectedUrl = $null
$Script:SpToken = $null
$Script:content-adminConn = $null
$Script:SpSiteConns = @{}
$Script:SpTokenFailed = $false

function Write-GuiLog {
    param([string]$Message, [string]$Level = "INFO")
    $line = "[{0}] [{1}] {2}" -f (Get-Date -Format 'HH:mm:ss'), $Level, $Message
    $Script:LogBox.AppendText($line + [Environment]::NewLine)
    $Script:LogBox.ScrollToCaret()
    [System.Windows.Forms.Application]::DoEvents()
    if ($Script:Transcripting) { Write-Host $line }
    else {
        # No transcript yet (the log file only starts at Run): keep the line so Write-PreRunLogToTranscript can put it in the file.
        if ($null -eq $Script:PreRunLog) { $Script:PreRunLog = New-Object System.Collections.Generic.List[string] }
        if ($Script:PreRunLog.Count -lt 2000) { [void]$Script:PreRunLog.Add($line) }
    }
}

function Write-PreRunLogToTranscript {
    # Called right after a transcript starts: the messages the window showed BEFORE it (loading the person, the OneDrive check,
    # sign-ins reused or asked for, preset changes, ...) go into the saved run log too, so the file tells the whole story.
    if ($null -eq $Script:PreRunLog -or $Script:PreRunLog.Count -eq 0) { return }
    Write-Host '--- Messages shown in the window before this run started ---'
    foreach ($earlier in @($Script:PreRunLog)) { Write-Host $earlier }
    Write-Host '--- End of earlier messages ---'
    $Script:PreRunLog.Clear()
}

function Get-ErrorText {
    # Unwraps the "Exception calling "Invoke" with "2" argument(s)" wrapper that
    # ScriptBlock.Invoke() puts around errors thrown inside step work blocks.
    param($ErrorRecord)
    $ex = $ErrorRecord.Exception
    while ($ex -is [System.Management.Automation.MethodInvocationException] -and $ex.InnerException) { $ex = $ex.InnerException }
    return $ex.Message
}

function Test-ModuleAvailable { param([string]$Name) [bool](Get-Module -ListAvailable -Name $Name) }

function Assert-OffboardingTarget($User) {
    $sam=[string]$User.SamAccountName
    if($sam -match 'admin' -or [string]$User.SID -match '-(500|502)$'){throw 'Administrative/system accounts cannot be offboarded through this employee workflow.'}
    if($sam.Length -gt 2 -and $sam.StartsWith('su',[StringComparison]::OrdinalIgnoreCase)){
        $base=$sam.Substring(2).Replace('\','\5c').Replace('*','\2a').Replace('(','\28').Replace(')','\29').Replace([string][char]0,'\00')
        if(@(Get-ADUser -LDAPFilter "(sAMAccountName=$base)" -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Count){throw 'An SU administrative account cannot be offboarded through this employee workflow.'}
    }
    $domainSid=[string](Get-ADDomain -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).DomainSID
    $denied=@(512,518,519,520,526,527 | ForEach-Object {"$domainSid-$_"})+@(544,548,549,550,551 | ForEach-Object {"S-1-5-32-$_"})
    $names=@('DnsAdmins','Cert Publishers','Organization Management','Exchange Trusted Subsystem','Exchange Windows Permissions','Enterprise Read-only Domain Controllers')
    # ADAccountAuthorizationGroup fails with ADException on this DC for ordinary users.
    # Resolve memberships on the pinned DC using LDAP's transitive matching rule instead;
    # include the primary group and its parents (not represented by the user's memberOf).
    $fresh=Get-ADUser -Identity $User.ObjectGUID -Properties primaryGroupID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
    if([string]$fresh.SID -ne [string]$User.SID -or -not $fresh.primaryGroupID){throw 'Primary-group identity could not be verified; offboarding was refused.'}
    $primary=Get-ADGroup -Identity ($domainSid+'-'+[string]$fresh.primaryGroupID) -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
    if([string]$primary.SID -in $denied -or [string]$primary.Name -in $names){throw 'A privileged primary group protects this account. Employee offboarding was refused.'}
    function Escape-OffboardLdap([string]$Value){$Value.Replace('\','\5c').Replace('*','\2a').Replace('(','\28').Replace(')','\29').Replace([string][char]0,'\00')}
    $userDn=Escape-OffboardLdap ([string]$fresh.DistinguishedName)
    $primaryDn=Escape-OffboardLdap ([string]$primary.DistinguishedName)
    $filter="(&(objectClass=group)(|(member:1.2.840.113556.1.4.1941:=$userDn)(member:1.2.840.113556.1.4.1941:=$primaryDn)))"
    foreach($group in @(Get-ADGroup -LDAPFilter $filter -Server $Script:DC @Script:AdCredParams -ErrorAction Stop)){
        if([string]$group.SID -in $denied -or [string]$group.Name -in $names){throw 'A privileged AD group protects this account. Employee offboarding was refused.'}
    }
}

# Graph uses REST and browser PKCE; no Graph SDK assemblies are loaded beside Exchange.

function Get-OffboardCredential {
    # Returns a PSCredential from Windows Credential Manager, prompting once
    # and saving it if not already stored. Returns $null if disabled or the
    # operator cancels the prompt (callers then fall back to interactive auth).
    if (-not $Script:UseStoredCred) { return $null }
    if ($Script:Cred) { return $Script:Cred }

    $haveModule = Test-ModuleAvailable 'CredentialManager'
    if ($haveModule) {
        Import-Module CredentialManager -ErrorAction SilentlyContinue
        $stored = Get-StoredCredential -Target $Script:CredTarget -ErrorAction SilentlyContinue
        if ($stored -and $stored.UserName -notlike '*@*') {
            # e.g. "Contoso\someone" - an on-prem logon, which Exchange Online rejects ("User name is
            # malformed"). Found live 2026-09-30. Ignore it rather than failing every run.
            Write-GuiLog "Saved credential '$($Script:CredTarget)' is '$($stored.UserName)' - Exchange Online needs a Microsoft 365 sign-in (name@domain). Ignoring it; use 'Saved Credential...' to replace or clear it." "WARN"
            $stored = $null
        }
        if ($stored) {
            Write-GuiLog "Loaded offboarding credential '$($Script:CredTarget)' from Credential Manager ($($stored.UserName))."
            $Script:Cred = $stored
            return $stored
        }
    }

    # Not stored yet (or module missing) - prompt the operator once.
    $prompt = if ($haveModule) {
        "Enter the Microsoft 365 admin sign-in for Exchange Online (name@contoso.example - NOT DOMAIN\user). It's saved to YOUR Windows Credential Manager (encrypted per-user). Cancel to use the normal sign-in window instead."
    } else {
        "Enter the Microsoft 365 admin sign-in for Exchange Online (name@contoso.example - NOT DOMAIN\user), for this session only. Cancel to use the normal sign-in window instead."
    }
    $cred = Get-Credential -Message $prompt
    if (-not $cred) { Write-GuiLog "Credential prompt cancelled - falling back to interactive sign-in." "WARN"; return $null }
    if ($cred.UserName -notlike '*@*') {
        Write-GuiLog "'$($cred.UserName)' isn't a Microsoft 365 sign-in (name@domain) - not saving it; using the normal sign-in window instead." "WARN"
        return $null
    }

    if ($haveModule) {
        try {
            New-StoredCredential -Target $Script:CredTarget -UserName $cred.UserName `
                -Password $cred.GetNetworkCredential().Password -Persist LocalMachine -Type Generic -ErrorAction Stop | Out-Null
            Write-GuiLog "Credential saved to Credential Manager as '$($Script:CredTarget)'."
        }
        catch { Write-GuiLog "Could not save credential (using for this session only): $($_.Exception.Message)" "WARN" }
    }
    $Script:Cred = $cred
    return $cred
}

function Connect-EXOIfNeeded {
    Ensure-OperatorExchangeModule
    if(-not (Get-Module ExchangeOnlineManagement)){Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop}
    Publish-ExoCommands
    if (@(Get-ConnectionInformation | Where-Object State -eq 'Connected').Count -gt 0 -and (Get-Command Get-Recipient -ErrorAction SilentlyContinue)) { return }
    # -DisableWAM: the Windows sign-in broker never surfaced its window when called from this
    # tool, so the run just hung at "sign-in window may appear" (found live 2026-09-30). Without
    # WAM, EXO uses its own sign-in window / browser prompt, which does appear.
    if (Connect-ExchangeFromCloudSession) { Publish-ExoCommands -RequireRecipient; return }
    $cred = if($UseBrowserSso){$null}else{Get-OffboardCredential}
    if ($cred) {
        try {
            Write-GuiLog "Connecting to Exchange Online as $($cred.UserName)..."
            Connect-ExchangeOnline -Credential $cred -ShowBanner:$false -DisableWAM -ErrorAction Stop
            Publish-ExoCommands -RequireRecipient
            return
        }
        catch { Write-GuiLog "Stored-credential sign-in rejected (MFA/Conditional Access?): $($_.Exception.Message) - falling back to interactive sign-in." "WARN" }
    }
    Write-GuiLog "Connecting to Exchange Online - a Microsoft sign-in window will open (check the taskbar if you don't see it)..."
    $exchangeInfo = Connect-OperatorExchange -PassThru
    Publish-ExoCommands -RequireRecipient
    Save-ExchangeToCloudSession $exchangeInfo
}

# ---- Shared cloud sign-in with Inventory Manager (Maintainer, 2026-10-30) ----
# Inventory Manager keeps the last Exchange and Graph sign-in in protected memory - access token only, never a refresh token or a
# cookie - for a FIXED 30 minutes (using it never extends it) and offers it over a current-user-only pipe that only this window's
# process can use. Later windows reuse it instead of asking again; after 30 minutes, or if a token can't be used, the normal
# Microsoft sign-in (with MFA / Conditional Access) happens. Nothing here is stored on disk.
function Invoke-CloudSessionBridge([hashtable]$Request) {
    if (-not $CloudSessionPipe) { throw 'No shared cloud session is available in this window.' }
    $pipe = New-Object IO.Pipes.NamedPipeClientStream('.', $CloudSessionPipe, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $connect = $pipe.ConnectAsync(5000)
        while (-not $connect.IsCompleted) { [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 30 }
        $connect.GetAwaiter().GetResult()
        $encoding = New-Object Text.UTF8Encoding($false)
        $reader = New-Object IO.StreamReader($pipe, $encoding, $false, 4096, $true)
        $writer = New-Object IO.StreamWriter($pipe, $encoding, 4096, $true)
        try {
            $writer.AutoFlush = $true
            $writer.WriteLine(($Request | ConvertTo-Json -Compress))
            $read = $reader.ReadLineAsync(); $deadline = (Get-Date).AddSeconds(60)
            while (-not $read.IsCompleted) {
                if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for Inventory Manager.' }
                [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 30
            }
            $reply = $read.GetAwaiter().GetResult() | ConvertFrom-Json
            if (-not $reply.Allowed) { throw "$($reply.Error)" }
            return $reply
        } finally { $reader.Dispose(); $writer.Dispose() }
    } finally { $pipe.Dispose() }
}

function Connect-ExchangeFromCloudSession {
    if (-not $CloudSessionPipe) { return $false }
    try {
        $reply = Invoke-CloudSessionBridge @{ Kind = 'ExchangeGet'; Account = ''; TenantId = '' }
        if (-not $reply.Found) { return $false }
        $session = $reply.Session
        $expires = [DateTimeOffset]$session.TokenExpiresUtc
        if (($expires - [DateTimeOffset]::UtcNow).TotalMinutes -lt 10) { return $false }   # too close to expiry for a whole run
        Assert-OperatorIdentity
        $account = [string]$session.Account
        Connect-ExchangeOnline -AccessToken ([string]$session.AccessToken) -UserPrincipalName $account -ShowBanner:$false -ErrorAction Stop | Out-Null
        $connected = @(Get-ConnectionInformation -ErrorAction Stop | Where-Object { $_.State -eq 'Connected' -and [string]$_.UserPrincipalName -ieq $account })
        if (-not $connected.Count) { throw 'Exchange did not return a connected session for the remembered account.' }
        Publish-OperatorExchangeCommands $connected
        Write-GuiLog "Reusing your recent Exchange sign-in for $account (kept by Inventory Manager until $(([DateTimeOffset]$session.SessionUntilUtc).ToLocalTime().ToString('h:mm tt')))."
        return $true
    } catch {
        Write-GuiLog "The remembered Exchange sign-in could not be used ($(Get-ErrorText $_)) - signing in again." 'WARN'
        try { [void](Invoke-CloudSessionBridge @{ Kind = 'ExchangeClear' }) } catch { }
        return $false
    }
}

function Save-ExchangeToCloudSession($Info) {
    if (-not $CloudSessionPipe -or -not $Info) { return }
    try {
        [void](Invoke-CloudSessionBridge @{ Kind = 'ExchangeStore'; Account = [string]$Info.Account; TenantId = [string]$Info.TenantId; Token = [string]$Info.AccessToken; TokenExpiresUtc = $Info.ExpiresUtc.ToString('o') })
        Write-GuiLog 'Inventory Manager will remember this Exchange sign-in for up to 30 minutes so the next offboarding window does not ask again.'
    } catch { Write-GuiLog "Could not keep the Exchange sign-in for the next window ($(Get-ErrorText $_))." 'WARN' }
}

function Use-GraphFromCloudSession {
    if (-not $CloudSessionPipe) { return $false }
    try {
        $reply = Invoke-CloudSessionBridge @{ Kind = 'GraphGet'; Account = ''; TenantId = '' }
        if (-not $reply.Found) { return $false }
        $session = $reply.Session
        $secondsLeft = [int](([DateTimeOffset]$session.TokenExpiresUtc - [DateTimeOffset]::UtcNow).TotalSeconds)
        if ($secondsLeft -lt 600) { return $false }                                         # too close to expiry for a whole run
        $have = @("$($session.Scopes)".Split(' ') | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
        $missing = @($script:GraphScopes | Where-Object { $have -notcontains $_.ToLowerInvariant() })
        if ($missing.Count) { return $false }                                               # the remembered sign-in doesn't cover everything this tool needs
        Ob-Set-GraphToken ([pscustomobject]@{ access_token = [string]$session.AccessToken; refresh_token = $null; expires_in = $secondsLeft; scope = [string]$session.Scopes })
        Write-GuiLog "Reusing your recent Microsoft Graph sign-in for $($script:GraphAuth.Account) (kept by Inventory Manager until $(([DateTimeOffset]$session.SessionUntilUtc).ToLocalTime().ToString('h:mm tt')))."
        return $true
    } catch {
        Write-GuiLog "The remembered Graph sign-in could not be used ($(Get-ErrorText $_)) - signing in again." 'WARN'
        $script:GraphAuth = $null
        try { [void](Invoke-CloudSessionBridge @{ Kind = 'GraphClear' }) } catch { }
        return $false
    }
}

function Save-GraphToCloudSession {
    if (-not $CloudSessionPipe -or -not $script:GraphAuth -or -not $script:GraphAuth.AccessToken) { return }
    try {
        $expires = ([DateTimeOffset]$script:GraphAuth.ExpiresOn.AddSeconds(60)).ToUniversalTime()   # ExpiresOn was set a minute early
        [void](Invoke-CloudSessionBridge @{ Kind = 'GraphStore'; Account = [string]$script:GraphAuth.Account; TenantId = [string]$script:GraphAuth.TenantId; Token = [string]$script:GraphAuth.AccessToken; TokenExpiresUtc = $expires.ToString('o'); Scopes = (@($script:GraphAuth.Scopes) -join ' ') })
        Write-GuiLog 'Inventory Manager will remember this Microsoft Graph sign-in for up to 30 minutes so the next offboarding window does not ask again.'
    } catch { Write-GuiLog "Could not keep the Graph sign-in for the next window ($(Get-ErrorText $_))." 'WARN' }
}

# ---- Shared SharePoint sign-in (Maintainer, 2026-10-30) ----
# The SharePoint Online module (Connect-SPOService) can't take a token, so every offboarding window asked for its own MFA sign-in.
# Instead this window signs in once with the SharePoint Online Management Shell app, gets TWO access tokens (the tenant admin site and
# the OneDrive host - SharePoint tokens are audience-specific), hands them to PnP.PowerShell, and offers them to Inventory Manager's
# 30-minute shared session exactly like the Exchange and Graph sign-ins (access tokens only, memory only, never a refresh token).
# ANY problem on this path (PnP missing, sign-in refused, a call failing) logs a WARN and falls back to the original
# Connect-SPOService path for the rest of the window, so nothing is lost if it doesn't work on a given PC.
function Get-SharePointTenantName([string]$Url) {
    ([Uri]$Url).Host -replace '(-my|-admin)?\.sharepoint\.com$', ''
}

function Get-TokenClaims([string]$Jwt) {
    $payload = $Jwt.Split('.')[1].Replace('-', '+').Replace('_', '/')
    switch ($payload.Length % 4) { 2 { $payload += '==' } 3 { $payload += '=' } }
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload)) | ConvertFrom-Json
}

function Get-SharePointSignIn([string]$AdminUrl) {
    # One browser sign-in (Get-OperatorCloudToken, the same loopback flow Exchange uses) for the admin site, then the refresh token
    # - held only inside this function - is spent on the OneDrive-host token and dropped.
    $tenantName = Get-SharePointTenantName $AdminUrl
    $myUrl = "https://$tenantName-my.sharepoint.com"
    $clientId = '9bc3ab49-b65d-410a-85ad-de819febfddc'     # SharePoint Online Management Shell (the app Connect-SPOService uses)
    $first = Get-OperatorCloudToken $clientId "$AdminUrl/.default offline_access openid profile"
    $seconds = 0L
    if (-not [long]::TryParse([string]$first.expires_in, [ref]$seconds) -or $seconds -le 120) { throw 'Microsoft returned no usable SharePoint token lifetime.' }
    if (-not $first.refresh_token) { throw 'Microsoft returned no way to get the OneDrive-host token.' }
    $adminClaims = Get-TokenClaims ([string]$first.access_token)
    if ("$($adminClaims.aud)" -notlike "*$tenantName-admin.sharepoint.com*") { throw 'The SharePoint token is for a different site than the tenant admin site.' }
    $account = @($adminClaims.upn, $adminClaims.unique_name, $adminClaims.preferred_username) | Where-Object { $_ } | Select-Object -First 1
    if (-not $account -or -not $adminClaims.tid) { throw 'Could not identify the SharePoint account from the Microsoft token.' }
    $second = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$($adminClaims.tid)/oauth2/v2.0/token" -TimeoutSec 60 -ErrorAction Stop -Body @{
        client_id = $clientId; grant_type = 'refresh_token'; refresh_token = $first.refresh_token; scope = "$myUrl/.default" }
    $secondSeconds = 0L
    if (-not [long]::TryParse([string]$second.expires_in, [ref]$secondSeconds) -or $secondSeconds -le 120) { throw 'Microsoft returned no usable OneDrive-host token lifetime.' }
    $myClaims = Get-TokenClaims ([string]$second.access_token)
    if ("$($myClaims.aud)" -notlike "*$tenantName-my.sharepoint.com*") { throw 'The OneDrive-host token is for a different site than the tenant OneDrive host.' }
    $result = [pscustomobject]@{
        Account = [string]$account; TenantId = [string]$adminClaims.tid; AdminUrl = $AdminUrl.ToLowerInvariant(); MyUrl = $myUrl.ToLowerInvariant()
        AdminToken = [string]$first.access_token; MyToken = [string]$second.access_token
        ExpiresUtc = [DateTimeOffset]::UtcNow.AddSeconds([Math]::Min($seconds, $secondSeconds)) }
    $first = $null; $second = $null
    return $result
}

function Set-SharePointTokens($Info) {
    $Script:SpToken = $Info
    $Script:content-adminConn = $null
    $Script:SpSiteConns = @{}
}

function Use-SharePointFromCloudSession([string]$AdminUrl) {
    if (-not $CloudSessionPipe) { return $false }
    try {
        $reply = Invoke-CloudSessionBridge @{ Kind = 'SharePointGet'; Account = ''; TenantId = '' }
        if (-not $reply.Found) { return $false }
        $session = $reply.Session
        $expires = [DateTimeOffset]$session.TokenExpiresUtc
        if (($expires - [DateTimeOffset]::UtcNow).TotalMinutes -lt 10) { return $false }           # too close to expiry for a whole run
        if ([string]$session.AdminUrl -ine $AdminUrl) { return $false }                            # a different tenant than this tool is set up for
        Set-SharePointTokens ([pscustomobject]@{
            Account = [string]$session.Account; TenantId = [string]$session.TenantId; AdminUrl = $AdminUrl.ToLowerInvariant()
            MyUrl = ($AdminUrl -replace '-admin\.sharepoint\.com$', '-my.sharepoint.com').ToLowerInvariant()
            AdminToken = [string]$session.AdminToken; MyToken = [string]$session.MyToken; ExpiresUtc = $expires })
        Write-GuiLog "Reusing your recent SharePoint sign-in for $($session.Account) (kept by Inventory Manager until $(([DateTimeOffset]$session.SessionUntilUtc).ToLocalTime().ToString('h:mm tt')))."
        return $true
    } catch {
        Write-GuiLog "The remembered SharePoint sign-in could not be used ($(Get-ErrorText $_)) - signing in again." 'WARN'
        try { [void](Invoke-CloudSessionBridge @{ Kind = 'SharePointClear' }) } catch { }
        return $false
    }
}

function Save-SharePointToCloudSession {
    if (-not $CloudSessionPipe -or -not $Script:SpToken) { return }
    try {
        [void](Invoke-CloudSessionBridge @{ Kind = 'SharePointStore'; Account = $Script:SpToken.Account; TenantId = $Script:SpToken.TenantId; AdminUrl = $Script:SpToken.AdminUrl
            Token = $Script:SpToken.AdminToken; MyToken = $Script:SpToken.MyToken; TokenExpiresUtc = $Script:SpToken.ExpiresUtc.ToString('o') })
        Write-GuiLog 'Inventory Manager will remember this SharePoint sign-in for up to 30 minutes so the next offboarding window does not ask again.'
    } catch { Write-GuiLog "Could not keep the SharePoint sign-in for the next window ($(Get-ErrorText $_))." 'WARN' }
}

function Stop-SharePointTokenMode([string]$Why) {
    # One strike and PnP is off for the rest of this window: the original SharePoint Online module path takes over.
    Write-GuiLog "The shared SharePoint sign-in did not work ($Why) - using the SharePoint Online module sign-in instead." 'WARN'
    $Script:SpTokenFailed = $true
    $Script:SpToken = $null; $Script:content-adminConn = $null; $Script:SpSiteConns = @{}
    if ($CloudSessionPipe) { try { [void](Invoke-CloudSessionBridge @{ Kind = 'SharePointClear' }) } catch { } }
}

function Connect-SharePointTokenMode([string]$AdminUrl) {
    # $true when a PnP admin connection built from the shared/new tokens is ready; $false means "use Connect-SPOService".
    if ($Script:SpTokenFailed) { return $false }
    if ($Script:SpToken -and $Script:content-adminConn -and $Script:SpToken.AdminUrl -ieq $AdminUrl -and $Script:SpToken.ExpiresUtc -gt [DateTimeOffset]::UtcNow.AddMinutes(2)) { return $true }
    try {
        if (-not (Test-ModuleAvailable 'PnP.PowerShell')) { throw 'the PnP.PowerShell module is not installed' }
        Import-Module PnP.PowerShell -DisableNameChecking -ErrorAction Stop
        $Script:SpToken = $null
        if (-not (Use-SharePointFromCloudSession $AdminUrl)) {
            Write-GuiLog "Signing in to SharePoint $AdminUrl (browser sign-in; MFA applies)..."
            Set-SharePointTokens (Get-SharePointSignIn $AdminUrl)
            Save-SharePointToCloudSession
        }
        $Script:content-adminConn = Connect-PnPOnline -Url $AdminUrl -AccessToken $Script:SpToken.AdminToken -ReturnConnection -ErrorAction Stop
        $null = Get-PnPTenant -Connection $Script:content-adminConn -ErrorAction Stop       # proves the token really works for tenant administration
        return $true
    } catch {
        Stop-SharePointTokenMode (Get-ErrorText $_)
        return $false
    }
}

function Get-SharePointSiteConnection([string]$SiteUrl) {
    if (-not $Script:SpToken) { throw 'No SharePoint token is loaded.' }
    if (([Uri]$SiteUrl).Host -ine ([Uri]$Script:SpToken.MyUrl).Host) { throw 'This site is not on the tenant OneDrive host the token was issued for.' }
    if ($Script:SpToken.ExpiresUtc -le [DateTimeOffset]::UtcNow.AddMinutes(1)) { throw 'The SharePoint token has expired.' }
    if (-not $Script:SpSiteConns.ContainsKey($SiteUrl)) {
        $Script:SpSiteConns[$SiteUrl] = Connect-PnPOnline -Url $SiteUrl -AccessToken $Script:SpToken.MyToken -ReturnConnection -ErrorAction Stop
    }
    return $Script:SpSiteConns[$SiteUrl]
}

function Test-SharePointAccessDenied($ErrorRecord) {
    # A permission problem is a real answer (the operator needs site-admin on that OneDrive); a token/connection problem is not.
    "$(Get-ErrorText $ErrorRecord)" -match '(?i)access is denied|accessdenied|forbidden|\b403\b'
}

function Get-PersonalSitesByOwner([string]$Upn) {
    $owner = $Upn.Replace("'", "''")
    $adminUrl = "$Script:SPOAdminUrl".TrimEnd('/')
    if (Connect-SharePointTokenMode $adminUrl) {
        try { return @(Get-PnPTenantSite -IncludeOneDriveSites -Filter "Owner -eq '$owner'" -Connection $Script:content-adminConn -ErrorAction Stop) }
        catch { Stop-SharePointTokenMode (Get-ErrorText $_) }
    }
    Connect-SPOForSite -SiteUrl ($Script:SPOAdminUrl -replace '-admin\.sharepoint\.com', '-my.sharepoint.com')
    return @(Get-SPOSite -IncludePersonalSite $true -Limit All -Filter "Owner -eq '$owner'" -ErrorAction Stop)
}

function Get-PersonalSiteDetail([string]$Url) {
    if ($Script:SpToken -and $Script:content-adminConn -and -not $Script:SpTokenFailed) {
        try { return Get-PnPTenantSite -Identity $Url -Connection $Script:content-adminConn -ErrorAction Stop }
        catch { Stop-SharePointTokenMode (Get-ErrorText $_) }
    }
    Connect-SPOForSite -SiteUrl $Url
    return Get-SPOSite -Identity $Url -ErrorAction Stop
}

function Get-SiteCollectionAdmins([string]$Site) {
    # The people who are site collection administrators of the site (LoginName + Email). Throws if they can't be read.
    if (Connect-SharePointTokenMode ("$Script:SPOAdminUrl".TrimEnd('/'))) {
        try { return @(Get-PnPSiteCollectionAdmin -Connection (Get-SharePointSiteConnection $Site) -ErrorAction Stop | ForEach-Object { [pscustomobject]@{ LoginName = [string]$_.LoginName; Email = [string]$_.Email } }) }
        catch {
            if (Test-SharePointAccessDenied $_) { throw }                      # a real "no access" answer - don't pop a second sign-in to hear it again
            Stop-SharePointTokenMode (Get-ErrorText $_)
        }
    }
    Connect-SPOForSite -SiteUrl $Site
    return @(Get-SPOUser -Site $Site -Limit All -ErrorAction Stop | Where-Object IsSiteAdmin | ForEach-Object { [pscustomobject]@{ LoginName = [string]$_.LoginName; Email = [string]$_.Email } })
}

function Test-SiteCollectionAdmin([string]$Site, [string]$Upn) {
    $found = @(Get-SiteCollectionAdmins $Site | Where-Object { ($_.LoginName -replace '^i:0#\.f\|membership\|', '') -ieq $Upn -or ($_.Email -and $_.Email -ieq $Upn) })
    if ($found.Count -gt 1) { throw 'Blocked: ambiguous SharePoint permission baseline.' }
    return [bool]$found.Count
}

function Set-SiteCollectionAdminAccess([string]$Site, [string]$Upn, [bool]$Enable) {
    # Adds (or removes) one person as site collection administrator. Idempotent, so a PnP failure can safely be retried through the
    # SharePoint Online module; callers verify afterwards with Test-SiteCollectionAdmin.
    if (Connect-SharePointTokenMode ("$Script:SPOAdminUrl".TrimEnd('/'))) {
        try {
            $ConfirmPreference = 'None'
            if ($Enable) { Set-PnPTenantSite -Identity $Site -Owners $Upn -Connection $Script:content-adminConn -ErrorAction Stop | Out-Null }
            else { Remove-PnPSiteCollectionAdmin -Owners $Upn -Connection (Get-SharePointSiteConnection $Site) -ErrorAction Stop | Out-Null }
            return
        } catch {
            if ($Enable -and (Test-SharePointAccessDenied $_)) { throw }
            Stop-SharePointTokenMode (Get-ErrorText $_)
        }
    }
    Connect-SPOForSite -SiteUrl $Site
    Set-SPOUser -Site $Site -LoginName $Upn -IsSiteCollectionAdmin $Enable -ErrorAction Stop | Out-Null
}

function Publish-ExoCommands {
    param([switch]$RequireRecipient)
    # REST connections live at process scope; dynamically imported commands can be left in
    # a function scope. Publish those module instances, and verify commands instead of
    # treating connection metadata alone as proof that Exchange is usable.
    $connections=@(Get-ConnectionInformation -ErrorAction Stop | Where-Object {$_.State -eq 'Connected'})
    if($connections.Count){Publish-OperatorExchangeCommands $connections}
    if($RequireRecipient -and -not (Get-Command Get-Recipient -ErrorAction SilentlyContinue)){
        throw 'Exchange connected without Get-Recipient. Check the cloud admin Exchange role, command import, and connection status before retrying.'
    }
}

function Assert-OffboardingCloudReady($Selected,$Target,[string]$Manager) {
    if(@($Selected | Where-Object {$_.Id -eq 'OneDriveAccess'}).Count){throw 'Manager OneDrive access is temporarily disabled. Remove it from saved scheduled actions before running.'}
    if(@($Selected | Where-Object {$_.Id -eq 'ArchiveOneDrive'}).Count){throw 'OneDrive archiving is temporarily disabled. Edit the selected actions before running.'}
    $Script:PreflightBlocks=@{}
    $Script:RunGraphIdentity=$null
    $Script:RunExchangeRecipientGuid=$null
    if(@($Selected | Where-Object { $_.Tab -in @('Cloud','Mailbox') -or $_.Id -eq 'HideGAL_AD' }).Count){
        Connect-GraphIfNeeded
        if([string]::IsNullOrWhiteSpace($Target.UserPrincipalName)){throw 'Cloud preflight requires the selected user UPN.'}
        $cloudUser=Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/users/$([Uri]::EscapeDataString($Target.UserPrincipalName))?`$select=id,userPrincipalName,onPremisesSecurityIdentifier"
        if(-not $cloudUser.id -or [string]$cloudUser.userPrincipalName -ine [string]$Target.UserPrincipalName -or
            [string]$cloudUser.onPremisesSecurityIdentifier -ne [string]$Target.SID){throw 'Graph preflight could not match the selected AD SID and UPN. No account actions have run.'}
        $Script:RunGraphIdentity=[string]$cloudUser.id
    }
    $needed=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $commands=@{
        EnableCloudManagement=@('Get-Mailbox','Set-Mailbox')
        RemoveDistributionLists=@('Get-Recipient','Get-DistributionGroup','Remove-DistributionGroupMember')
        ExportMbxPerms=@('Get-MailboxPermission','Get-RecipientPermission')
        ConvertShared=@('Get-Mailbox','Set-Mailbox','Get-MailboxStatistics')
        ForwardMail=@('Get-Mailbox','Set-Mailbox')
        AutoReply=@('Get-MailboxAutoReplyConfiguration','Set-MailboxAutoReplyConfiguration')
        GrantMbxAccess=@('Get-MailboxPermission','Get-RecipientPermission','Add-MailboxPermission','Add-RecipientPermission')
        DisableProtocols=@('Get-CASMailbox','Set-CASMailbox')
        RemoveLicenses=@('Get-Mailbox','Get-MailboxStatistics')
    }
    $commands.HideGAL_AD=@('Get-Mailbox','Set-Mailbox')
    foreach($step in $Selected){foreach($command in @($commands[$step.Id])){if($command){[void]$needed.Add($command)}}}
    if($needed.Count){
        Connect-EXOIfNeeded
        Publish-ExoCommands
        $missing=@($needed | Where-Object { -not (Get-Command $_ -ErrorAction SilentlyContinue) })
        if($missing.Count){throw "Exchange preflight failed: required commands missing: $($missing -join ', '). Verify the selected cloud admin's Exchange role and reconnect. No account actions have run."}
        $identity=if($Target.mail){[string]$Target.mail}else{[string]$Target.UserPrincipalName}
        if([string]::IsNullOrWhiteSpace($identity)){throw 'Exchange preflight requires the selected recipient identity.'}
        $recipient=Get-Recipient -Identity $identity -ErrorAction Stop
        if(-not $recipient.DistinguishedName){throw 'Exchange preflight did not resolve the selected employee. No account actions have run.'}
        $recipientGuid=[guid]::Empty
        if(-not [guid]::TryParse([string]$recipient.Guid,[ref]$recipientGuid) -or $recipientGuid -eq [guid]::Empty){throw 'Exchange recipient has no valid GUID. No account actions have run.'}
        if($Script:RunGraphIdentity -and [string]$recipient.ExternalDirectoryObjectId -ine $Script:RunGraphIdentity){throw 'Exchange and Graph resolve to different employees. No account actions have run.'}
        $Script:RunExchangeRecipientGuid=$recipientGuid.ToString()
        if(@($Selected | Where-Object {$_.NeedsMgr -and $_.Tab -eq 'Mailbox'}).Count){
            $managerRecipient=Get-Recipient -Identity $Manager -ErrorAction Stop
            if(-not $managerRecipient.Guid -or [string]$managerRecipient.Guid -ieq $Script:RunExchangeRecipientGuid){throw 'The selected manager/access recipient is unresolved or is the departing employee. No account actions have run.'}
        }
    }
    if(@($Selected|Where-Object {$_.Id -eq 'EnableCloudManagement'}).Count){
        if(-not $Script:InteractiveOffboarding){throw 'Exchange attribute management transfer requires interactive user authentication; it cannot run on a scheduled certificate session.'}
        if([Windows.Forms.MessageBox]::Show('Transfer Exchange attribute management for '+$Target.UserPrincipalName+' to Exchange Online? Identity remains in AD. On-premises Exchange attribute updates will stop controlling this mailbox. Confirm Entra Connect is 2.5.190.0 or newer (or supported Cloud Sync), and any recent mailbox move/on-premises Exchange update has completed synchronization plus the required 24-hour wait. This setting will not be automatically undone.','Confirm Exchange management transfer','YesNo','Warning','Button2') -ne 'Yes'){throw 'Cloud management transfer was not confirmed; no account actions ran.'}
    }
    # Read permissions for each selected service before any account mutation. A file-access
    # denial blocks that operation, while independent security actions may still proceed.
    foreach($step in $Selected){
        try {
            switch($step.Id){
                'OneDriveAccess' {
                    $site=Get-UserOneDriveUrl -Upn $Target.UserPrincipalName
                    $null=Get-OneDriveAdminBaseline -Site $site -Manager $Manager
                }
                'ArchiveOneDrive' {
                    try {
                        $drive=Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/users/$([Uri]::EscapeDataString($Target.UserPrincipalName))/drive?`$select=id"
                        $null=Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/drives/$($drive.id)/root/children?`$top=1"
                        $null=Resolve-ArchiveTarget -Log {param($m,$l='INFO') Write-GuiLog $m $l}
                    } catch {throw "Archive access check failed. The Graph sign-in account needs file access to $($Target.UserPrincipalName)'s OneDrive AND the configured SharePoint archive. A Global Admin role alone does not grant file access. Grant the operator access to the specific source/destination sites in SharePoint admin center and retry. Service error: $(Get-ErrorText $_)"}
                }
                'GrantMbxAccess' {
                    $null=@(Get-MailboxPermission -Identity $Script:RunExchangeRecipientGuid -User $Manager -ErrorAction Stop)
                    $null=@(Get-RecipientPermission -Identity $Script:RunExchangeRecipientGuid -Trustee $Manager -ErrorAction Stop)
                }
                'RemoveDistributionLists' {
                    $recipient=Get-Recipient -Identity $Script:RunExchangeRecipientGuid -ErrorAction Stop
                    $dn=([string]$recipient.DistinguishedName).Replace("'","''")
                    foreach($g in @(Get-DistributionGroup -Filter "Members -eq '$dn'" -ResultSize Unlimited -ErrorAction Stop|Where-Object {$_.IsDirSynced -eq $true -and [string]$_.RecipientTypeDetails -in @('MailUniversalDistributionGroup','MailNonUniversalGroup')})){
                        try {$null=Resolve-OffboardSyncedDistribution $g}
                        catch {Write-GuiLog ("Distribution identity needs review: $($g.PrimarySmtpAddress): $(Get-ErrorText $_). Other lists will still be processed; this list will be reported incomplete.") 'WARN'}
                    }
                }
            }
        } catch {$Script:PreflightBlocks[$step.Id]=Get-ErrorText $_;Write-GuiLog ("Preflight blocked $($step.Id): "+$Script:PreflightBlocks[$step.Id]) 'WARN'}
    }
}

function Assert-MailboxLicenseSafety([string]$Identity,[switch]$SimulatedConversion) {
    # A failed/denied read must never be interpreted as "no mailbox" or zero size.
    $mailbox=Get-Mailbox -Identity $Identity -ErrorAction Stop
    if(-not $mailbox){throw 'Mailbox license requirements could not be read. Licenses/group memberships have been preserved.'}
    if($mailbox.RecipientTypeDetails -ne 'SharedMailbox' -and -not $SimulatedConversion){throw 'Mailbox is not verified Shared. Licenses/group memberships have been preserved.'}
    if($mailbox.LitigationHoldEnabled -or $mailbox.ArchiveStatus -eq 'Active' -or @($mailbox.InPlaceHolds).Count -gt 0 -or $mailbox.DelayHoldApplied -or $mailbox.DelayReleaseHoldApplied){throw 'Skipped: Mailbox archive or hold; licenses and licensing memberships are preserved. Offboarding can continue.'}
    $bytes=Get-MailboxBytes (Get-MailboxStatistics -Identity $Identity -ErrorAction Stop)
    if($null -eq $bytes){throw 'Mailbox size could not be verified. Licenses/group memberships have been preserved.'}
    if($bytes -gt $Script:SharedMbxMaxBytes){throw 'Mailbox is over 50 GB. Licenses/group memberships have been preserved.'}
}

function Write-GraphLog([string]$Text) { Write-GuiLog $Text }
function Test-GraphCancelled { return $false }

function Connect-GraphIfNeeded {
    if($script:GraphCertificate){ Update-GraphCertificateToken; return }
    if(-not $script:GraphAuth){
        if(-not (Use-GraphFromCloudSession)){
            Write-GuiLog 'Connecting to Microsoft Graph using browser sign-in (no Graph SDK modules)...'
            Ob-Connect-GraphBrowser $script:GraphScopes
            Save-GraphToCloudSession
        }
    } else { Ob-Update-GraphTokenIfNeeded }
}

function Update-GraphCertificateToken {
    if($script:GraphAuth -and (Get-Date) -lt $script:GraphAuth.ExpiresOn.AddMinutes(-2)){return}
    $c=$script:GraphAppConfig
    $endpoint="https://login.microsoftonline.com/$($c.TenantId)/oauth2/v2.0/token"
    $sha=[Security.Cryptography.SHA256]::Create()
    try{$thumb=Ob-ConvertTo-Base64Url ($sha.ComputeHash($script:GraphCertificate.RawData))}finally{$sha.Dispose()}
    $header=Ob-ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes((@{alg='PS256';typ='JWT';'x5t#S256'=$thumb}|ConvertTo-Json -Compress)))
    $now=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $claims=@{aud=$endpoint;iss=$c.ClientId;sub=$c.ClientId;jti=[guid]::NewGuid().ToString();nbf=$now-60;exp=$now+300}|ConvertTo-Json -Compress
    $payload=Ob-ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($claims))
    $unsigned="$header.$payload"
    $rsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($script:GraphCertificate)
    try{$sig=Ob-ConvertTo-Base64Url ($rsa.SignData([Text.Encoding]::UTF8.GetBytes($unsigned),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss))}finally{$rsa.Dispose()}
    $token=Invoke-RestMethod -Method Post -Uri $endpoint -TimeoutSec 90 -Body @{client_id=$c.ClientId;scope='https://graph.microsoft.com/.default';grant_type='client_credentials';client_assertion_type='urn:ietf:params:oauth:client-assertion-type:jwt-bearer';client_assertion="$unsigned.$sig"} -ErrorAction Stop
    Ob-Set-GraphToken $token
}

function New-OffboardingGraphRequestOptions {
    param([string]$Uri,[string]$Method='GET',$Body,[string]$ContentType='application/json')
    $parsed=[uri]$Uri
    if($parsed.Scheme -ne 'https' -or $parsed.Host -ne 'graph.microsoft.com'){throw 'Graph request destination refused.'}
    # Windows PowerShell otherwise sends bodyless POSTs as form data (Graph returns 415).
    $options=@{Uri=$Uri;Method=$Method;ContentType=($ContentType+'; charset=utf-8');Headers=@{Authorization="Bearer $($script:GraphAuth.AccessToken)"};UseBasicParsing=$true;TimeoutSec=120;MaximumRedirection=0;ErrorAction='Stop'}
    if($null -ne $Body){$json=if($Body -is [string]){$Body}else{$Body|ConvertTo-Json -Depth 20 -Compress};$options.Body=[Text.Encoding]::UTF8.GetBytes($json);$options.ContentType=$ContentType+'; charset=utf-8'}
    return $options
}

function Invoke-OffboardingGraph {
    [CmdletBinding()]
    param([string]$Uri,[string]$Method='GET',$Body,[string]$ContentType='application/json',[string]$ResponseHeadersVariable,[string]$StatusCodeVariable)
    Connect-GraphIfNeeded
    $options=New-OffboardingGraphRequestOptions -Uri $Uri -Method $Method -Body $Body -ContentType $ContentType
    try {
        # Network I/O runs on an MTA worker so the form can repaint while Graph responds.
        $worker=[powershell]::Create()
        [void]$worker.AddScript({param($Options)
            try {
                $r=Invoke-WebRequest @Options
                [pscustomobject]@{Content=$r.Content;StatusCode=[int]$r.StatusCode;Headers=$r.Headers}
            } catch {
                $code=if($_.Exception.Response){[int]$_.Exception.Response.StatusCode}else{0}
                $detail=''
                try{$raw=$_.ErrorDetails.Message;if(-not $raw -and $_.Exception.Response){$reader=New-Object IO.StreamReader($_.Exception.Response.GetResponseStream());try{$raw=$reader.ReadToEnd()}finally{$reader.Dispose()}};$j=$raw|ConvertFrom-Json;$detail="$($j.error.code): $($j.error.message)"}catch{}
                throw "Graph HTTP ${code}: $detail. Check connectivity and the selected cloud administrator's permissions."
            }
        }.ToString()).AddParameter('Options',$options)
        $handle=$worker.BeginInvoke()
        while(-not $handle.IsCompleted){[Windows.Forms.Application]::DoEvents();Start-Sleep -Milliseconds 100}
        try{$response=@($worker.EndInvoke($handle))[0]}finally{$worker.Dispose()}
        if($ResponseHeadersVariable){Set-Variable -Name $ResponseHeadersVariable -Scope 1 -Value $response.Headers}
        if($StatusCodeVariable){Set-Variable -Name $StatusCodeVariable -Scope 1 -Value ([int]$response.StatusCode)}
        if($response.Content){return ($response.Content|ConvertFrom-Json)}
    } catch {
        throw (Get-ErrorText $_)
    }
}

function Ob-ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Ob-Get-JwtClaims([string]$Token) {
    try {
        $part = $Token.Split('.')[1].Replace('-', '+').Replace('_', '/')
        switch ($part.Length % 4) { 2 { $part += '==' } 3 { $part += '=' } }
        return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($part)) | ConvertFrom-Json
    } catch { return $null }
}

function Ob-Get-AuthTenant {
    if ($script:GraphTenantId) { return $script:GraphTenantId }
    return "organizations"
}

function Ob-Invoke-TokenRequest([hashtable]$Body, [string]$ClientId = $script:GraphClientId) {
    $Body["client_id"] = $ClientId
    try {
        return Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$(Ob-Get-AuthTenant)/oauth2/v2.0/token" `
            -Body $Body -ContentType "application/x-www-form-urlencoded" -TimeoutSec 90 -ErrorAction Stop
    } catch {
        $err = $_
        $j = $null
        if ($err.ErrorDetails.Message) { try { $j = $err.ErrorDetails.Message | ConvertFrom-Json } catch {} }
        if ($j -and $j.error) { throw "Token request failed: $($j.error) - $($j.error_description)" }
        throw $err
    }
}

function Ob-Set-GraphToken($TokenResponse) {
    $claims = Ob-Get-JwtClaims $TokenResponse.access_token
    $account = if ($claims) { @($claims.upn, $claims.unique_name, $claims.preferred_username) | Where-Object { $_ } | Select-Object -First 1 } else { "" }
    $script:GraphAuth = [pscustomobject]@{
        AccessToken  = $TokenResponse.access_token
        RefreshToken = if ($TokenResponse.refresh_token) { $TokenResponse.refresh_token } elseif ($script:GraphAuth) { $script:GraphAuth.RefreshToken } else { $null }
        ExpiresOn    = (Get-Date).AddSeconds([int]$TokenResponse.expires_in - 60)
        Scopes       = @("$($TokenResponse.scope)".Split(' ') | ForEach-Object { $_ -replace '^https://graph\.microsoft\.com/', '' } | Where-Object { $_ })
        Account      = $account
        TenantId     = if ($claims) { $claims.tid } else { "" }
    }
}

function Ob-Invoke-BrowserSignIn([string]$ClientId, [string]$ScopeStr, [string]$LoginHint = "") {
    $scopeStr = $ScopeStr

    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $buf = New-Object byte[] 32; $rng.GetBytes($buf); $verifier = Ob-ConvertTo-Base64Url $buf
    $rng.GetBytes($buf); $state = Ob-ConvertTo-Base64Url $buf
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $challenge = Ob-ConvertTo-Base64Url ($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))

    $probe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
    $redirect = "http://localhost:$port/"

    $listener = New-Object System.Net.HttpListener
    $listener.Prefixes.Add($redirect)
    $listener.Start()
    try {
        $url = "https://login.microsoftonline.com/$(Ob-Get-AuthTenant)/oauth2/v2.0/authorize" +
            "?client_id=$ClientId&response_type=code&response_mode=query" +
            "&redirect_uri=$([Uri]::EscapeDataString($redirect))" +
            "&scope=$([Uri]::EscapeDataString($scopeStr))" +
            "&state=$state&code_challenge=$challenge&code_challenge_method=S256" +
            $(if(-not $UseBrowserSso){'&prompt=select_account'}else{''}) +
            $(if ($LoginHint) { "&login_hint=$([Uri]::EscapeDataString($LoginHint))" } else { "" })
        Write-GraphLog "Browser opened - finish signing in there (waiting up to 5 minutes)..."
        Open-OperatorBrowser $url

        $deadline = (Get-Date).AddMinutes(5)
        $code = $null
        while (-not $code) {
            $task = $listener.GetContextAsync()
            while (-not $task.IsCompleted) {
                if (Test-GraphCancelled) { throw "Sign-in cancelled." }
                if ((Get-Date) -gt $deadline) { throw "Sign-in timed out (no reply from the browser within 5 minutes)." }
                [System.Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 100
            }
            $ctx = $task.Result
            $q = $ctx.Request.QueryString
            $html = $null
            if ($q["error"]) {
                $html = "<h2>Sign-in failed</h2><p>$([System.Net.WebUtility]::HtmlEncode($q['error_description']))</p>"
            } elseif ($q["code"]) {
                $html = "<h2>Signed in to Inventory Manager</h2><p>You can close this tab and go back to the app.</p>"
            }
            if ($html) {
                $bytes = [Text.Encoding]::UTF8.GetBytes("<html><body style='font-family:Segoe UI;margin:40px'>$html</body></html>")
                $ctx.Response.ContentType = "text/html; charset=utf-8"
                $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            } else {
                $ctx.Response.StatusCode = 404
            }
            $ctx.Response.Close()

            if ($q["error"]) { throw "Sign-in failed: $($q['error']) - $($q['error_description'])" }
            if ($q["code"]) {
                if ($q["state"] -ne $state) { throw "Sign-in reply didn't match this request (state mismatch) - try again." }
                $code = $q["code"]
            }
        }
    } finally {
        $listener.Close()
    }

    $tok = Ob-Invoke-TokenRequest @{
        grant_type    = "authorization_code"
        code          = $code
        redirect_uri  = $redirect
        code_verifier = $verifier
        scope         = $scopeStr
    } $ClientId
    return $tok
}

function Ob-Connect-GraphBrowser([string[]]$Scopes, [string]$LoginHint = "") {
    $scopeStr = (@($Scopes | ForEach-Object { "https://graph.microsoft.com/$_" }) + @("offline_access", "openid", "profile")) -join ' '
    $tok = Ob-Invoke-BrowserSignIn $script:GraphClientId $scopeStr $LoginHint
    Ob-Set-GraphToken $tok
    if ($script:GraphAuth.TenantId) { $script:GraphTenantId = $script:GraphAuth.TenantId }
}

function Ob-Update-GraphTokenIfNeeded {
    if (-not $script:GraphAuth) { return }
    if (-not $script:GraphAuth.RefreshToken) {
        # A token reused from Inventory Manager's shared session has no refresh token: if it is about to run out, sign in again for real.
        if ($CloudSessionPipe -and -not $script:GraphCertificate -and (Get-Date) -ge $script:GraphAuth.ExpiresOn.AddMinutes(-2)) {
            Write-GraphLog 'The reused Microsoft Graph sign-in is ending - signing in again...'
            $script:GraphAuth = $null
            Ob-Connect-GraphBrowser $script:GraphScopes
            Save-GraphToCloudSession
        }
        return
    }
    if ((Get-Date) -lt $script:GraphAuth.ExpiresOn.AddMinutes(-5)) { return }
    Write-GraphLog "Refreshing Entra sign-in token..."
    $scopeStr = (@($script:GraphAuth.Scopes | Where-Object { $_ -notin @("openid", "profile", "email", "offline_access") } | ForEach-Object { "https://graph.microsoft.com/$_" }) + @("offline_access")) -join ' '
    $tok = Ob-Invoke-TokenRequest @{ grant_type = "refresh_token"; refresh_token = $script:GraphAuth.RefreshToken; scope = $scopeStr }
    Ob-Set-GraphToken $tok
}

function Get-UserOneDriveUrl {
    # Asks Graph for the user's real OneDrive site URL (handles renamed UPNs, collision
    # suffixes, and whichever tenant host this actually is) instead of building it by hand.
    param([string]$Upn)
    try {
        $drive = Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$([Uri]::EscapeDataString($Upn))/drive?`$select=webUrl"
        if (-not $drive.webUrl) { throw 'Graph returned no drive URL.' }
        $url = $drive.webUrl.TrimEnd('/') -replace '/[^/]+$', ''
        $uri=[uri]$url
        $expectedHost=([uri]$Script:SPOAdminUrl).Host -replace '-admin\.sharepoint\.com$','-my.sharepoint.com'
        if($uri.Scheme -ne 'https' -or $uri.Host -ine $expectedHost -or $uri.AbsolutePath -notlike '/personal/*'){throw 'Graph returned an unexpected personal-site URL or tenant.'}
        return $url
    } catch { Write-GuiLog ('Graph drive discovery unavailable; trying SharePoint administrative owner discovery. '+(Get-ErrorText $_)) 'WARN' }
    # An administrator may enumerate sites without having Graph access to the files.
    # Never fabricate a personal URL from a UPN: renamed accounts/collisions make that unsafe.
    $sites=@(Get-PersonalSitesByOwner -Upn $Upn |
        Where-Object { ([string]$_.Owner -replace '^i:0#\.f\|membership\|','') -ieq $Upn -and ([uri]$_.Url).AbsolutePath -like '/personal/*' })
    if($sites.Count -ne 1){throw 'Blocked: SharePoint did not resolve exactly one personal site with the selected employee as owner. No access changed.'}
    $site=Get-PersonalSiteDetail -Url $sites[0].Url
    if(([string]$site.Owner -replace '^i:0#\.f\|membership\|','') -ine $Upn){throw 'Blocked: personal-site owner verification failed.'}
    $expectedHost=([uri]$Script:SPOAdminUrl).Host -replace '-admin\.sharepoint\.com$','-my.sharepoint.com'
    if(([uri]$site.Url).Scheme -ne 'https' -or ([uri]$site.Url).Host -ine $expectedHost){throw 'Blocked: personal site is outside the configured tenant.'}
    return [string]$site.Url
}

function Connect-SPOForSite {
    # Connects to the SPO admin endpoint that matches the given OneDrive/SharePoint site's tenant.
    param([string]$SiteUrl)
    if (-not (Test-ModuleAvailable 'Microsoft.Online.SharePoint.PowerShell')) {
        throw "Microsoft.Online.SharePoint.PowerShell module not installed (needed to grant OneDrive access)."
    }
    Import-Module Microsoft.Online.SharePoint.PowerShell -DisableNameChecking -ErrorAction Stop
    $tenant   = ([Uri]$SiteUrl).Host -replace '(-my)?\.sharepoint\.com$', ''
    $adminUrl = "https://$tenant-admin.sharepoint.com"
    if ($adminUrl -ne $Script:SPOAdminUrl.TrimEnd('/')) {
        Write-GuiLog "Configured SPOAdminUrl ($($Script:SPOAdminUrl)) doesn't match this tenant - using $adminUrl. Update `$Script:SPOAdminUrl." "WARN"
    }
    if ($Script:SpoConnectedUrl -ne $adminUrl) {
        Write-GuiLog "Connecting to SharePoint admin $adminUrl (sign-in window may appear)..."
        Connect-OperatorSharePoint $adminUrl
        $Script:SpoConnectedUrl = $adminUrl
    }
}

function Grant-OneDriveAdmin {
    param([string]$SiteUrl, [string]$AdminUpn)
    Set-SiteCollectionAdminAccess -Site $SiteUrl -Upn $AdminUpn -Enable $true
    if(-not (Test-SiteCollectionAdmin -Site $SiteUrl -Upn $AdminUpn)){throw 'OneDrive site-admin grant was not confirmed.'}
}

function ConvertTo-GraphShareId {
    # Encodes a SharePoint/OneDrive sharing URL into the Graph "shares" id format.
    param([string]$Url)
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Url))
    return "u!" + ($b64.TrimEnd('=') -replace '/', '_' -replace '\+', '-')
}

function Resolve-ArchiveTarget {
    # Returns @{ DriveId; FolderId; Name } for the archive destination.
    # Strategy 1: resolve the plain folder URL by site -> drive (matched by
    #   webUrl prefix) -> folder-by-relative-path. Deterministic and precise.
    # Strategy 2 (fallback): resolve the sharing link via the Graph shares API.
    param([scriptblock]$Log)

    # ---- Strategy 1: folder URL ----
    if ($Script:ArchiveFolderUrl) {
        try {
            $u = [Uri]$Script:ArchiveFolderUrl
            $spHost = $u.Host
            # Root site of the host (folder URL has no /sites/ segment here).
            $site = Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/sites/$spHost"
            $siteId = $site.id
            $drives = (Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/sites/$siteId/drives").value
            # Pick the drive whose webUrl is a prefix of the target folder URL.
            $target = $Script:ArchiveFolderUrl.TrimEnd('/')
            $drive = $drives | Where-Object { $target -like ($_.webUrl.TrimEnd('/') + '*') } |
                     Sort-Object { $_.webUrl.Length } -Descending | Select-Object -First 1
            if (-not $drive) { throw "No document library on $spHost matched the folder URL." }
            $relPath = $target.Substring($drive.webUrl.TrimEnd('/').Length).Trim('/')
            $relPath = [Uri]::UnescapeDataString($relPath)
            $folder = if ($relPath) {
                Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/drives/$($drive.id)/root:/$($relPath):"
            } else {
                Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/drives/$($drive.id)/root"
            }
            & $Log "Archive target resolved by path: library '$($drive.name)', folder '$($folder.name)'."
            return @{ DriveId = $drive.id; FolderId = $folder.id; Name = $folder.name }
        }
        catch { & $Log "Path resolution failed ($($_.Exception.Message)); trying the sharing link..." "WARN" }
    }

    # ---- Strategy 2: sharing link ----
    if ($Script:ArchiveShareLink) {
        $shareId = ConvertTo-GraphShareId $Script:ArchiveShareLink
        $destItem = Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/shares/$shareId/driveItem"
        if (-not $destItem.parentReference.driveId -or -not $destItem.id) { throw "Sharing link did not resolve to a folder (is it a FOLDER share link?)." }
        & $Log "Archive target resolved by sharing link: folder '$($destItem.name)'."
        return @{ DriveId = $destItem.parentReference.driveId; FolderId = $destItem.id; Name = $destItem.name }
    }

    throw "No archive destination could be resolved. Set `$Script:ArchiveFolderUrl or `$Script:ArchiveShareLink."
}

function Wait-GraphCopy {
    # Polls a copy monitor URL until the async server-side copy finishes.
    # Only 'completed' or a 404 (monitor gone once the job is done) count as done; other
    # polling errors are treated as transient, and 5 in a row give up as "not confirmed".
    # Callers still verify the destination item before trusting the copy.
    param([string]$MonitorUrl, [int]$TimeoutSec = 300, [scriptblock]$Log)
    if (-not $MonitorUrl) { & $Log 'Copy monitor was not returned; completion is unconfirmed. Originals remain.' 'WARN'; return $false }
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $pollFailures = 0
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        try {
            $status = Invoke-RestMethod -Uri $MonitorUrl -Method GET -ErrorAction Stop
            $pollFailures = 0
        }
        catch {
            $code = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
            if ($code -eq 404) { & $Log 'Copy monitor disappeared; completion is unconfirmed. Originals remain.' 'WARN'; return $false }
            if (++$pollFailures -ge 5) { & $Log "  Copy status check kept failing ($($_.Exception.Message))." "WARN"; return $false }
            continue
        }
        switch ($status.status) {
            'completed'  { return $true }
            'failed'     { & $Log "  Copy failed: $($status.errorCode)$($status.error.message)" "WARN"; return $false }
            default      { }  # inProgress / notStarted - keep polling
        }
    }
    & $Log "  Copy timed out after ${TimeoutSec}s (may still complete server-side)." "WARN"
    return $false
}

function Test-ArchivedCopy {
    # Confirms the copied item exists in the archive subfolder and is at least as large as
    # the source. Folder sizes can lag a few seconds behind the copy, so this retries.
    param([string]$DriveId, [string]$ParentId, $SourceItem)
    $name = [Uri]::EscapeDataString($SourceItem.name)
    for ($i = 0; $i -lt 5; $i++) {
        try {
            $d = Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/drives/$DriveId/items/$($ParentId):/$($name)?`$select=id,size"
            if ([int64]$d.size -ge [int64]$SourceItem.size) { return $true }
        } catch { }
        Start-Sleep -Seconds 3
    }
    return $false
}

function Invoke-OneDriveArchive {
    # Resolves the archive destination via Graph, creates a per-user subfolder
    # inside it, and server-side-copies the user's OneDrive there (recursive,
    # no local staging). Original source items are always retained. Every
    # copy is verified at the destination. Returns a stats hashtable.
    param(
        [Parameter(Mandatory)] [string]$Upn,
        [Parameter(Mandatory)] [string]$UserFolderName,
        [switch]$Move,
        [switch]$DryRun,
        [scriptblock]$Log
    )
    if($Move){throw 'Blocked: automatic OneDrive source clearing is disabled. Use copy-only archiving; originals must be retained for independent verification.'}
    Connect-GraphIfNeeded   # needs Files.ReadWrite.All + Sites.ReadWrite.All
    # The account doing the Graph copy is the one that needs OneDrive access.
    $operator = $script:GraphAuth.Account

    # ---- Resolve the destination folder (by path, or sharing-link fallback) ----
    $dest = Resolve-ArchiveTarget -Log $Log
    $destDriveId  = $dest.DriveId
    $destFolderId = $dest.FolderId

    # Make sure the operator can read the source OneDrive (SPO site-admin grant).
    $odUrl = Get-UserOneDriveUrl -Upn $Upn
    # What this run actually did, kept up to date as it goes so the step can journal it for the
    # undo report even if the archive fails partway through.
    $Script:LastArchive = @{ Operator = $operator; OneDrive = $odUrl; Folder = $null; Copied = 0; Deleted = 0 }
    # Archive uses the operator's existing file access; never silently adds persistent site-admin rights.

    # ---- Enumerate the source OneDrive root (top-level items; copy is recursive) ----
    $items = @()
    try {
        $srcDrive = Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$Upn/drive"
        $srcDriveId = $srcDrive.id
        $uri = "https://graph.microsoft.com/v1.0/drives/$srcDriveId/root/children?`$top=200"
        do {
            $page = Invoke-OffboardingGraph -Method GET -Uri $uri
            $items += $page.value
            $uri = $page.'@odata.nextLink'
        } while ($uri)
    }
    catch {
        if ($DryRun) {
            & $Log "Can't list the OneDrive yet ($($_.Exception.Message)) - expected in test mode until the site-admin grant above is real." "WARN"
            return @{ Items = 0; Copied = 0; Deleted = 0; Cleared = $false; Simulated = $true }
        }
        throw
    }
    $count = @($items).Count
    & $Log "Found $count top-level item(s) in OneDrive."

    if ($DryRun) {
        & $Log "WOULD: create subfolder '$UserFolderName' in the archive and copy $count top-level item(s) there." "TEST"
        return @{ Items = $count; Copied = 0; Deleted = 0; Cleared = $false; Simulated = $true }
    }
    if ($count -eq 0) { & $Log "OneDrive is empty - nothing to archive."; return @{ Items = 0; Copied = 0; Deleted = 0; Cleared = $false; Simulated = $false } }

    # ---- Create the per-user subfolder in the destination ----
    $body = @{ name = $UserFolderName; folder = @{}; "@microsoft.graph.conflictBehavior" = "rename" } | ConvertTo-Json
    $subFolder = Invoke-OffboardingGraph -Method POST -Uri "https://graph.microsoft.com/v1.0/drives/$destDriveId/items/$destFolderId/children" -Body $body -ContentType "application/json"
    $subFolderId = $subFolder.id
    $Script:LastArchive.Folder = "$($dest.Name)/$($subFolder.name)"
    & $Log "Created archive subfolder '$($subFolder.name)'."

    # ---- Copy each top-level item (server-side, recursive), then verify it landed ----
    $copied = 0; $copyOk = @{}
    foreach ($it in $items) {
        $copyBody = @{ parentReference = @{ driveId = $destDriveId; id = $subFolderId }; name = $it.name } | ConvertTo-Json
        try {
            Invoke-OffboardingGraph -Method POST -Uri "https://graph.microsoft.com/v1.0/drives/$srcDriveId/items/$($it.id)/copy" `
                -Body $copyBody -ContentType "application/json" -ResponseHeadersVariable rh -StatusCodeVariable sc | Out-Null
            $monitor = if ($rh.Location) { [string]$rh.Location } elseif ($rh['Location']) { [string]$rh['Location'] } else { $null }
            if (-not (Wait-GraphCopy -MonitorUrl $monitor -Log $Log)) { & $Log "  Copy did not confirm complete: $($it.name)" "WARN"; continue }
            if (Test-ArchivedCopy -DriveId $destDriveId -ParentId $subFolderId -SourceItem $it) { $copied++; $copyOk[$it.id] = $true; & $Log "  Copy completion and destination size confirmed (not content/version verification): $($it.name)" }
            else { & $Log "  Copy reported done but the archive copy is missing or smaller than the source: $($it.name)" "WARN" }
        }
        catch { & $Log "  Copy failed ($($it.name)): $($_.Exception.Message)" "WARN" }
    }
    $Script:LastArchive.Copied = $copied
    & $Log "Copied $copied/$count item(s) to the archive."

    # Original files are always retained. Size/copy-monitor checks do not establish content,
    # version-history completeness, or freedom from concurrent edits; they cannot authorize deletion.
    $deleted = 0; $cleared = $false

    if ($copied -lt $count) { throw "Only $copied of $count OneDrive item(s) were archived - see warnings above." }
    return @{ Items = $count; Copied = $copied; Deleted = $deleted; Cleared = $cleared; Simulated = $false }
}

function Get-MailboxBytes {
    # EXO returns TotalItemSize as text like "1.2 GB (1,288,490,188 bytes)".
    param($Stats)
    if (-not $Stats) { return $null }
    $m = [regex]::Match([string]$Stats.TotalItemSize, '\(([\d,]+) bytes\)')
    if ($m.Success) { return [int64]($m.Groups[1].Value -replace ',', '') }
    return $null
}

function Initialize-AD {
    if (-not (Test-ModuleAvailable 'ActiveDirectory')) { throw "ActiveDirectory module not found. Install RSAT." }
    Import-Module ActiveDirectory -ErrorAction Stop
    if (-not $Script:DC) {
        $Script:DC = (Get-ADDomain @Script:AdCredParams).PDCEmulator
        Write-GuiLog "Using DC: $($Script:DC)"
    }
    if ($null -eq $Script:HasExchangeSchema) {
        $rootDSE = Get-ADRootDSE -Server $Script:DC @Script:AdCredParams
        $Script:HasExchangeSchema = [bool](Get-ADObject -Server $Script:DC -SearchBase $rootDSE.SchemaNamingContext -Filter "ldapDisplayName -eq 'msExchHideFromAddressLists'" @Script:AdCredParams -ErrorAction SilentlyContinue)
        if (-not $Script:HasExchangeSchema) { Write-GuiLog "AD schema has no Exchange attributes - GAL hiding will be EXO-only." "WARN" }
    }
}

function Invoke-DeltaSync {
    # Everything runs as the SU account handed over by Inventory Manager - never as the Windows
    # session (Maintainer, 2026-10-19: "everything is done as SU"). The SU account is not always
    # allowed to remote into the sync server ("Access is denied", found live 2026-09-30 and again
    # 2026-10-19); when that happens the operator can type in another administrator account right
    # here to push the sync through, or skip it - the change still syncs within about 30 minutes.
    $sync = { Import-Module ADSync; Start-ADSyncSyncCycle -PolicyType Delta }
    $lastError = $null
    if ($Script:AdCredParams.Credential) {
        try { Invoke-Command -ComputerName $Script:ADSyncServer -ScriptBlock $sync @Script:AdCredParams -ErrorAction Stop | Out-Null; return }
        catch {
            $lastError = $_.Exception.Message
            Write-GuiLog "Delta sync as $($Script:OperatorName) was refused ($lastError)." "WARN"
        }
    } else {
        $lastError = "No SU credentials were handed to this tool, so there is no account to run the delta sync as."
        Write-GuiLog $lastError "WARN"
    }
    $attempt = 0
    while ($attempt -lt 3) {
        $attempt++
        $cred = $null
        try {
            $cred = Get-Credential -UserName "$env:USERDOMAIN\" -Message "Delta sync on $($Script:ADSyncServer) was refused for $($Script:OperatorName). Enter an administrator account that can run it (Cancel to skip - the change still syncs within about 30 minutes)."
        } catch { }
        if (-not $cred) { Write-GuiLog "Delta sync skipped - no administrator credentials entered." "WARN"; break }
        try {
            Invoke-Command -ComputerName $Script:ADSyncServer -ScriptBlock $sync -Credential $cred -ErrorAction Stop | Out-Null
            Write-GuiLog "Delta sync started on $($Script:ADSyncServer) as $($cred.UserName)." "INFO"
            return
        } catch {
            $lastError = $_.Exception.Message
            Write-GuiLog "Delta sync as $($cred.UserName) was refused: $lastError" "WARN"
        }
    }
    throw "Couldn't start a delta sync on $($Script:ADSyncServer): $lastError The change still reaches the cloud on the next scheduled sync (normally within 30 minutes)."
}

# ---- Session record for the caller (-ResultFile) ----
$Script:Session = [ordered]@{
    SchemaVersion = 2
    Mode          = if ($UndoFrom) { 'Undo' } else { 'Offboard' }
    ExpectedUser  = $PrefillSearch
    MachineName   = $env:COMPUTERNAME
    WindowsUser   = "$env:USERDOMAIN\$env:USERNAME"
    AdActor       = $Script:OperatorName
    StartedAt     = (Get-Date).ToString('o')
    ClosedAt      = $null
    Runs          = New-Object System.Collections.ArrayList
}

function Save-SessionFile {
    # Rewrites the whole record each time (it's small). Never lets a write failure break the tool.
    if (-not $ResultFile) { return }
    # No UNC offboarding files for simply opening/closing the window. A run is journaled
    # before its first action; undo reports are created only by the explicit undo action.
    if ($Script:Session.Mode -in @('Offboard','Undo') -and $Script:Session.Runs.Count -eq 0) { return }
    try {
        $parent = Split-Path -Parent $ResultFile
        if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force -ErrorAction Stop | Out-Null }
        $tmp=$ResultFile+'.pending'
        ConvertTo-Json -InputObject $Script:Session -Depth 12 | Set-Content -LiteralPath $tmp -Encoding UTF8 -ErrorAction Stop
        Move-Item -LiteralPath $tmp -Destination $ResultFile -Force -ErrorAction Stop
    }
    catch { $Script:JournalWriteFailed=$true;throw "Could not save the shared offboarding session record. Check the UNC connection and folder permissions. Path: $ResultFile" }
}
#endregion

# Durable checkpoints contain identities/settings/status only, never passwords or tokens.
# One exclusive target lock prevents two windows/scheduled workers changing the same person.
function ConvertTo-OffboardCanonical($Value) {
    if($null -eq $Value){return $null}
    if($Value -is [System.Collections.IDictionary]){
        $ordered=[ordered]@{};foreach($key in @($Value.Keys|Sort-Object)){$ordered[[string]$key]=ConvertTo-OffboardCanonical $Value[$key]};return $ordered
    }
    if($Value -is [pscustomobject]){
        $ordered=[ordered]@{};foreach($p in @($Value.PSObject.Properties|Sort-Object Name)){$ordered[$p.Name]=ConvertTo-OffboardCanonical $p.Value};return $ordered
    }
    if($Value -is [System.Collections.IEnumerable] -and $Value -isnot [string]){return ,@($Value|ForEach-Object {ConvertTo-OffboardCanonical $_})}
    return $Value
}

function Get-OffboardHash($Value) {
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $canonical=ConvertTo-OffboardCanonical $Value;return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $canonical -Depth 20 -Compress))))).Replace('-','') }
    finally { $sha.Dispose() }
}

function Get-OffboardGalEvidence($Ctx) {
    if($Script:HasExchangeSchema){
        Connect-EXOIfNeeded
        $mailbox=Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop
        if($mailbox.IsExchangeCloudManaged -eq $true -or $mailbox.IsDirSynced -eq $false){return @{Hidden=[bool]$mailbox.HiddenFromAddressListsEnabled;Authority='Cloud'}}
        return @{Hidden=[bool](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties msExchHideFromAddressLists -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).msExchHideFromAddressLists;Authority='AD'}
    }
    Connect-EXOIfNeeded
    $mailbox=Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop
    if($Ctx.DryRun -and $Ctx.Results['EnableCloudManagement'] -eq 'Simulated'){return @{Hidden=[bool]$mailbox.HiddenFromAddressListsEnabled;Authority='Cloud'}}
    if($mailbox.IsExchangeCloudManaged -ne $true -and $mailbox.IsDirSynced -ne $false){throw 'Blocked: This synchronized mailbox is managed on-premises and AD lacks the Exchange attribute. Select Enable cloud management of Exchange attributes after verifying prerequisites, or configure on-premises Exchange management.'}
    return @{Hidden=[bool]$mailbox.HiddenFromAddressListsEnabled;Authority='Cloud'}
}

function Set-OffboardGalHidden($Ctx) {
    $before=Get-OffboardGalEvidence $Ctx
    if($before.Hidden){$Ctx.Log.Invoke('Already hidden from address lists ('+$before.Authority+').');return}
    $Ctx.Do.Invoke('Hidden from address lists ('+$before.Authority+').',{
        if($before.Authority -eq 'Cloud'){
            Set-Mailbox -Identity $Ctx.Mail -HiddenFromAddressListsEnabled $true -ErrorAction Stop
            $Ctx.Record.Invoke(@{NotUndoable='Cloud GAL hiding was set. Review current mailbox settings before manually unhiding.'})
        }else{
            Set-ADUser -Identity $Ctx.User.ObjectGUID -Replace @{msExchHideFromAddressLists=$true} -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
            $Ctx.Record.Invoke(@{OldValue=$false})
        }
        if(-not (Get-OffboardGalEvidence $Ctx).Hidden){throw 'Pending: Address-list hiding is not yet confirmed by readback.'}
    })
}

function Resolve-OffboardGalOutcome($Ctx,$RunSteps) {
    if($Ctx.DryRun -or -not $Ctx.Results.Contains('HideGAL_AD') -or $Ctx.Results['HideGAL_AD'] -eq 'Verified'){return}
    # A later read may show that an earlier hide warning was resolved independently.
    # Reconcile only from fresh authoritative evidence; otherwise retain the warning.
    try {$evidence=Get-OffboardGalEvidence $Ctx}catch{return}
    if(-not $evidence.Hidden){return}
    foreach($result in $RunSteps){if($result.Id -eq 'HideGAL_AD'){$result.Result='Verified';$result.Error=$null}}
    $Ctx.Results['HideGAL_AD']='Verified'
    $key=Get-StepCheckpointKey $Ctx 'HideGAL_AD'
    $entry=@($Script:Checkpoint.Entries|Where-Object {$_.Key -eq $key})|Select-Object -Last 1
    if($entry){$entry.State='Verified';$entry.Message=$null;$entry.Evidence=$evidence;Save-OffboardCheckpoint}
    $Ctx.Log.Invoke('Address-list hiding is now verified by a fresh read; the earlier transient GAL failure has been resolved.')
}

function Test-OffboardStepComplete($Result) {
    return ($Result.Result -in @('Verified','Simulated') -or ($Result.Id -eq 'HideGAL_AD' -and $Result.Result -eq 'Warning') -or ($Result.Id -in @('RemoveLicenses','RemoveGroups') -and $Result.Result -eq 'Skipped' -and $Result.Error -like 'Skipped: Mailbox archive or hold;*'))
}

function Save-OffboardCheckpoint {
    if(-not $Script:Checkpoint){return}
    try {
        $temp=$Script:CheckpointPath+'.pending'
        $json=$Script:Checkpoint | ConvertTo-Json -Depth 20
        $bytes=[Text.Encoding]::UTF8.GetBytes($json)
        $stream=[IO.File]::Open($temp,[IO.FileMode]::Create,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
        # Same-directory atomic replacement; if SMB does not support it, fail closed and
        # retain the previous checkpoint. Never delete the destination before renaming.
        if([IO.File]::Exists($Script:CheckpointPath)){[IO.File]::Replace($temp,$Script:CheckpointPath,($Script:CheckpointPath+'.previous'))}
        else{[IO.File]::Move($temp,$Script:CheckpointPath)}
    } catch { $Script:JournalWriteFailed=$true; throw 'Blocked: durable checkpoint could not be saved. No further changes are allowed.' }
}

function Open-OffboardCheckpoint($Ctx,$Selected,[string]$Ou) {
    $Script:Checkpoint=$null
    if($Ctx.DryRun){return}
    $root=if($Script:CheckpointRoot){$Script:CheckpointRoot}else{'\\fileserver.example.test\IT-Apps\InventoryAppData\Logs\Offboarding\Checkpoints'}
    [void](New-Item -ItemType Directory -Path $root -Force -ErrorAction Stop)
    $guid=([guid]$Ctx.User.ObjectGUID).ToString('D')
    $Script:CheckpointPath=Join-Path $root ($guid+'.json')
    try {$Script:CheckpointLock=[IO.File]::Open(($Script:CheckpointPath+'.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)}
    catch {throw 'Blocked: another offboarding run holds this employee checkpoint, or its shared folder is unavailable.'}
    $Script:Checkpoint=@{SchemaVersion=1;ObjectGuid=$guid;Sid=[string]$Ctx.User.SID;EpisodeTicket=[string]$Ctx.Ticket;EpisodeId=[guid]::NewGuid().ToString('D');Entries=@();Legacy=@();Plans=@()}
    if(Test-Path -LiteralPath $Script:CheckpointPath){
        $saved=Get-Content -LiteralPath $Script:CheckpointPath -Raw -ErrorAction Stop|ConvertFrom-Json
        if($saved.SchemaVersion -ne 1 -or [string]$saved.ObjectGuid -ne $guid -or [string]$saved.Sid -ne [string]$Ctx.User.SID){throw 'Blocked: checkpoint identity/schema mismatch.'}
        if(-not $saved.EpisodeTicket -or -not $saved.EpisodeId){throw 'Blocked: checkpoint episode metadata is missing. Preserve the checkpoint and ask IT to reconcile it.'}
        $requestedTicket=ConvertTo-InventoryTicketReference ([string]$Ctx.Ticket)
        $episodeTicket=ConvertTo-InventoryTicketReference ([string]$saved.EpisodeTicket)
        $ticketAliases=@($saved.TicketAliases | Where-Object {$_} | ForEach-Object {ConvertTo-InventoryTicketReference ([string]$_)})
        $sameEpisode=$requestedTicket -ieq $episodeTicket -or $ticketAliases -icontains $requestedTicket
        if(!$sameEpisode -and $Script:InteractiveOffboarding -and $episodeTicket -match '^NEW-[a-fA-F0-9]{32}$' -and
            $requestedTicket -match '^IT[0-9]+$' -and !@($ticketAliases|Where-Object {$_ -match '^IT[0-9]+$'}).Count -and
            (!$Ctx.User.Enabled -or !@($saved.Entries|Where-Object {$_.Id -eq 'DisableAD' -and $_.State -eq 'Verified'}).Count)){
            $ticketAliases+=@($requestedTicket);$sameEpisode=$true
        }
        if(!$sameEpisode){
            if(-not $Script:InteractiveOffboarding -or -not $Ctx.User.Enabled){throw "Blocked: this account has an existing episode for ticket '$($saved.EpisodeTicket)'. Use that ticket to resume. A new episode requires an enabled rehired account and confirmation in the interactive tool."}
            $answer=[Windows.Forms.MessageBox]::Show("This account has an earlier offboarding episode for ticket '$($saved.EpisodeTicket)'. It is now enabled. Start a NEW episode for '$($Ctx.Ticket)'?`n`nOnly continue for a new termination after rehire. Selected actions, including password reset, may run again. The old checkpoint will be retained.",'New offboarding episode','YesNo','Warning','Button2')
            if($answer -ne 'Yes'){throw 'Blocked: new offboarding episode was not authorized. Use the existing ticket to resume.'}
            Copy-Item -LiteralPath $Script:CheckpointPath -Destination ($Script:CheckpointPath+'.episode-'+[string]$saved.EpisodeId) -ErrorAction Stop
        } else {
            # Keep the original episode spelling for existing action fingerprints and evidence.
            $Ctx.Ticket=[string]$saved.EpisodeTicket
            $Script:Checkpoint.EpisodeTicket=[string]$saved.EpisodeTicket
            $Script:Checkpoint.EpisodeId=[string]$saved.EpisodeId
            $Script:Checkpoint.TicketAliases=$ticketAliases
            $Script:Checkpoint.Entries=@($saved.Entries);$Script:Checkpoint.Legacy=@($saved.Legacy);$Script:Checkpoint.Plans=@($saved.Plans)
            if($Ctx.User.Enabled -and @($saved.Entries|Where-Object {$_.Id -eq 'DisableAD' -and $_.State -eq 'Verified'}).Count){throw 'Blocked: this account was re-enabled after the recorded offboarding. Review that change; a genuine new termination needs a new ticket/episode.'}
        }
    } else {
        # Migrate only provable non-repeatable history. Legacy OK was not always verified.
        $historyRoot=Split-Path -Parent $root
        foreach($folder in @(Get-ChildItem -LiteralPath $historyRoot -Directory -ErrorAction Stop | Where-Object {$_.Name -like ('user-'+$Ctx.User.SamAccountName+'-*')})){
            foreach($file in @(Get-ChildItem -LiteralPath $folder.FullName -Filter 'invmgr-offboard-session-*.json' -File -Recurse -ErrorAction Stop)){
                $history=Get-Content -LiteralPath $file.FullName -Raw -ErrorAction Stop|ConvertFrom-Json
                if($history.SchemaVersion -ge 2){continue}
                foreach($old in @($history.Runs|Where-Object {-not $_.TestMode -and [string]$_.ObjectGuid -eq $guid})){
                    if((ConvertTo-InventoryTicketReference ([string]$old.Ticket)) -ine (ConvertTo-InventoryTicketReference ([string]$Ctx.Ticket)) -and @($old.Journal).Count){throw "Blocked: legacy changes exist under ticket '$($old.Ticket)'. Resume that ticket so prior actions can be reconciled safely."}
                    foreach($id in @('RandomPassword','ArchiveOneDrive','ConvertShared')){
                        $result=@($old.Steps|Where-Object {$_.Id -eq $id})|Select-Object -Last 1
                        $changes=@($old.Journal|Where-Object {$_.Step -eq $id})
                        if($changes.Count -or $result -or (-not $old.CompletedAt -and @($old.Steps).Count)){
                            $state=if($id -eq 'RandomPassword' -and ($changes.Count -or $result.Result -in @('OK','Verified'))){'Verified'}else{'Pending'}
                            $Script:Checkpoint.Legacy+=@{Id=$id;State=$state;Source=$file.FullName;StartedAt=$old.StartedAt;CompletedAt=$old.CompletedAt}
                        }
                    }
                }
            }
        }
    }
    $settings=[ordered]@{Target=$guid;Sid=[string]$Ctx.User.SID;Steps=@($Selected.Id);Manager=$Ctx.Mgr;Ticket=$Ctx.Ticket;Ou=$Ou;Archive=$Script:ArchiveFolderUrl;SourcePolicy='Keep'}
    $Ctx.PlanHash=Get-OffboardHash $settings
    $Ctx.PlannedOu=$Ou
    if(@($Script:Checkpoint.Plans|Where-Object {$_.Hash -eq $Ctx.PlanHash}).Count -eq 0){$Script:Checkpoint.Plans+=@{Hash=$Ctx.PlanHash;Settings=$settings}}
    Save-OffboardCheckpoint
}

function Close-OffboardCheckpoint {
    if($Script:CheckpointLock){$Script:CheckpointLock.Dispose();$Script:CheckpointLock=$null}
    $Script:Checkpoint=$null
}

function Get-StepCheckpointKey($Ctx,[string]$Id) {
    $settings=[ordered]@{Id=$Id;Target=[string]$Ctx.User.ObjectGUID;Episode=$Script:Checkpoint.EpisodeId}
    if($Id -in @('ForwardMail','GrantMbxAccess','OneDriveAccess','AutoReply')){$settings.Manager=[string]$Ctx.Mgr}
    if($Id -eq 'StampDescription'){$settings.Ticket=[string]$Ctx.Ticket}
    if($Id -eq 'MoveOU'){$settings.Ou=$Ctx.PlannedOu}
    if($Id -eq 'ArchiveOneDrive'){$settings.Destination=$Script:ArchiveFolderUrl;$settings.SourcePolicy='Keep'}
    return Get-OffboardHash $settings
}

function Start-OffboardMutation($Ctx) {
    if($Ctx.DryRun){return}
    if($Script:JournalWriteFailed){throw 'Blocked: shared journal failed.'}
    if(-not $Script:Checkpoint -or -not $Ctx.CheckpointEntry){throw 'Blocked: no durable operation checkpoint exists; mutation refused.'}
    $Ctx.CheckpointEntry.Attempted=$true;Save-OffboardCheckpoint
}

function Get-OffboardStepEvidence($Ctx,[string]$Id) {
    switch($Id){
        'EnableCloudManagement' {return @{CloudManaged=[bool](Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop).IsExchangeCloudManaged}}
        'DisableAD' {return @{Enabled=[bool](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties Enabled -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Enabled}}
        'RandomPassword' {return @{PasswordSet=[string](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties pwdLastSet -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).pwdLastSet}}
        'StampDescription' {return @{Description=[string](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties Description -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Description}}
        'HideGAL_AD' {return Get-OffboardGalEvidence $Ctx}
        'ConvertShared' {
            $m=Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop
            return @{Type=[string]$m.RecipientTypeDetails}
        }
        'ForwardMail' {
            $m=Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop
            $forward=if($m.ForwardingAddress){[string](Get-Recipient -Identity $m.ForwardingAddress -ErrorAction Stop).Guid}else{''}
            return @{Recipient=$forward;Deliver=[bool]$m.DeliverToMailboxAndForward;Smtp=[string]$m.ForwardingSmtpAddress}
        }
        'AutoReply' {
            $m=Get-MailboxAutoReplyConfiguration -Identity $Ctx.Mail -ErrorAction Stop
            return @{State=[string]$m.AutoReplyState;Internal=[string]$m.InternalMessage;External=[string]$m.ExternalMessage;Audience=[string]$m.ExternalAudience}
        }
        'GrantMbxAccess' {
            $full=@(Get-MailboxPermission -Identity $Ctx.Mail -User $Ctx.Mgr -ErrorAction Stop|Where-Object {$_.AccessRights -match 'FullAccess'})
            $send=@(Get-RecipientPermission -Identity $Ctx.Mail -Trustee $Ctx.Mgr -ErrorAction Stop|Where-Object {$_.AccessRights -match 'SendAs'})
            if(@($full|Where-Object Deny).Count -or @($send|Where-Object {$_.AccessControlType -eq 'Deny'}).Count){throw 'Blocked: an explicit deny applies to the selected mailbox permission recipient.'}
            return @{Full=[bool]$full.Count;SendAs=[bool]$send.Count}
        }
        'DisableProtocols' {
            $m=Get-CASMailbox -Identity $Ctx.Mail -ErrorAction Stop
            return @{ActiveSync=[bool]$m.ActiveSyncEnabled;OWA=[bool]$m.OWAEnabled;IMAP=[bool]$m.ImapEnabled;POP=[bool]$m.PopEnabled}
        }
        'OneDriveAccess' {
            $site=Get-UserOneDriveUrl -Upn $Ctx.Upn
            return @{Site=$site;Admin=(Get-OneDriveAdminBaseline -Site $site -Manager $Ctx.Mgr)}
        }
        'RemoveGroups' {return @{Groups=@((Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties MemberOf -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).MemberOf|Sort-Object)}}
        'RemoveDistributionLists' {
            $recipient=Get-Recipient -Identity $Ctx.Mail -ErrorAction Stop
            $dn=([string]$recipient.DistinguishedName).Replace("'","''")
            $adUser=Get-ADUser -Identity $Ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
            $remaining=@()
            foreach($g in @(Get-DistributionGroup -Filter "Members -eq '$dn'" -ResultSize Unlimited -ErrorAction Stop|Where-Object {[string]$_.RecipientTypeDetails -in @('MailUniversalDistributionGroup','MailNonUniversalGroup')})){
                if($g.IsDirSynced){$adGroup=Resolve-OffboardSyncedDistribution $g;if(@($adGroup.member) -contains $adUser.DistinguishedName){$remaining+=[string]$adGroup.ObjectGUID}}
                else{$remaining+=[string]$g.Guid}
            }
            return @{Groups=@($remaining|Sort-Object)}
        }
        'MoveOU' {return @{OU=([string](Get-ADUser -Identity $Ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).DistinguishedName -split '(?<!\\),',2)[1]}}
        'RemoveLicenses' {
            $states=(Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/users/$($Ctx.CloudUserId)?`$select=licenseAssignmentStates").licenseAssignmentStates
            return @{Direct=@($states|Where-Object {-not $_.assignedByGroup}|ForEach-Object {[string]$_.skuId}|Sort-Object -Unique)}
        }
        # These record completed requests/reports rather than a lasting account setting.
        default {return $null}
    }
}

function Test-OffboardDesiredEvidence($Ctx,[string]$Id,$Evidence) {
    switch($Id){
        'EnableCloudManagement' {return [bool]$Evidence.CloudManaged}
        'DisableAD' {return -not $Evidence.Enabled}
        'HideGAL_AD' {return [bool]$Evidence.Hidden}
        'ConvertShared' {return ([string]$Evidence.Type -eq 'SharedMailbox')}
        'GrantMbxAccess' {return ($Evidence.Full -and $Evidence.SendAs)}
        'OneDriveAccess' {return [bool]$Evidence.Admin}
        'DisableProtocols' {return (-not $Evidence.ActiveSync -and -not $Evidence.OWA -and -not $Evidence.IMAP -and -not $Evidence.POP)}
        'MoveOU' {return ([string]$Evidence.OU -ieq $Ctx.PlannedOu)}
        'ForwardMail' {return ($Evidence.Deliver -and [string]$Evidence.Recipient -ieq [string](Get-Recipient -Identity $Ctx.Mgr -ErrorAction Stop).Guid)}
        'RemoveLicenses' {return (@($Evidence.Direct).Count -eq 0)}
        # Password/source copies cannot be inferred merely from current remote state.
        default {return $false}
    }
}

function Invoke-OffboardingStep($Step,$Ctx) {
    $Ctx.CurrentStep=$Step.Id;$Ctx.StepState=$null;$Ctx.StepMessage=$null;$Ctx.CheckpointEntry=$null;$Ctx.ResumeConversion=$false
    $result=[ordered]@{Id=$Step.Id;Result='Pending';Error=$null;Resumed=$false;Evidence=$null}
    try {
        if($Step.Id -in @('ArchiveOneDrive','OneDriveAccess')){throw 'Blocked: This OneDrive action is temporarily disabled.'}
        if($Script:JournalWriteFailed){throw 'Blocked: shared journal failed.'}
        if($Script:PreflightBlocks -and $Script:PreflightBlocks.ContainsKey($Step.Id)){throw ('Blocked: '+$Script:PreflightBlocks[$Step.Id])}
        if($Step.Id -notin @('ExportGroups','ExportMbxPerms','DisableAD') -and $Ctx.Results.Contains('DisableAD') -and $Ctx.Results['DisableAD'] -notin @('Verified','Simulated')){throw 'Blocked: selected AD disable was not verified.'}
        if($Step.Id -in @('RemoveGroups','RemoveDistributionLists','RemoveLicenses')){
            foreach($dependency in @('ExportGroups','ExportMbxPerms')){if($Ctx.Results.Contains($dependency) -and $Ctx.Results[$dependency] -notin @('Verified','Simulated')){throw "Blocked: selected backup $dependency was not verified."}}
        }
        if($Step.Id -eq 'RemoveLicenses'){
            # Shared type, size and holds are freshly checked by RemoveLicenses itself.
            # Missing GAL schema is a separate unresolved outcome, not a licensing condition.
            foreach($dependency in @('ArchiveOneDrive')){if($Ctx.Results.Contains($dependency) -and $Ctx.Results[$dependency] -notin @('Verified','Simulated')){throw "Blocked: selected prerequisite $dependency was not verified. Licenses preserved."}}
        }
        if(-not $Ctx.DryRun){
            if(-not $Script:Checkpoint){throw 'Blocked: no durable checkpoint is open.'}
            $legacy=@($Script:Checkpoint.Legacy|Where-Object {$_.Id -eq $Step.Id})
            if($legacy.Count -and $Step.Id -eq 'RandomPassword'){
                $proof=@($legacy|Where-Object {$_.State -eq 'Verified' -and $_.StartedAt -and $_.CompletedAt}|Sort-Object CompletedAt)|Select-Object -Last 1
                if(-not $proof){throw 'Pending: the legacy password reset outcome is uncertain. It will not be repeated automatically.'}
                $evidence=Get-OffboardStepEvidence $Ctx 'RandomPassword'
                $setAt=[DateTime]::FromFileTimeUtc([long]$evidence.PasswordSet)
                if($setAt -lt ([DateTime]$proof.StartedAt).ToUniversalTime().AddMinutes(-2) -or $setAt -gt ([DateTime]$proof.CompletedAt).ToUniversalTime().AddMinutes(2)){throw 'Blocked: password metadata no longer agrees with the completed legacy reset. Review the subsequent change; no reset was repeated.'}
                $result.Result='Verified';$result.Resumed=$true;$Ctx.Log.Invoke('Legacy password reset and current password timestamp agree for this AD object; no reset repeated.');return $result
            }
            if($legacy.Count -and $Step.Id -eq 'ArchiveOneDrive'){throw 'Pending: a legacy archive may already exist. Review its destination before any new copy; automatic replay is disabled.'}
            if($legacy.Count -and $Step.Id -eq 'ConvertShared'){$Ctx.ResumeConversion=$true}
            $key=Get-StepCheckpointKey $Ctx $Step.Id
            $entry=@($Script:Checkpoint.Entries|Where-Object {$_.Key -eq $key})|Select-Object -Last 1
            if($entry -and $entry.State -eq 'Verified' -and $Step.Id -notin @('ExportGroups','ExportMbxPerms')){
                $current=Get-OffboardStepEvidence $Ctx $Step.Id
                if($current -and -not $entry.Evidence){throw 'Blocked: the checkpoint lacks the evidence needed to verify this setting. Review it before resuming.'}
                if($entry.Evidence){
                    $same=if($Step.Id -eq 'ConvertShared'){[string]$current.Type -eq [string]$entry.Evidence.Type}else{(Get-OffboardHash $current) -eq (Get-OffboardHash $entry.Evidence)}
                    if(-not $same){throw 'Blocked: the account setting changed after its verified checkpoint. Review the later change before continuing; it was not overwritten.'}
                }
                $result.Result='Verified';$result.Resumed=$true;$result.Evidence=$entry.Evidence;$Ctx.Log.Invoke("Resumed $($Step.Id): previously verified for this target and these settings; no change repeated.");return $result
            }
            if($entry -and $entry.Attempted -and $entry.State -ne 'Verified'){
                if($Step.Id -eq 'ConvertShared'){$Ctx.ResumeConversion=$true}
                elseif($Step.Id -notin @('RemoveGroups','RemoveDistributionLists','ExportGroups','ExportMbxPerms')){
                    $evidence=Get-OffboardStepEvidence $Ctx $Step.Id
                    if($evidence -and (Test-OffboardDesiredEvidence $Ctx $Step.Id $evidence)){
                        $entry.State='Verified';$entry.Evidence=$evidence;$entry.Message=$null;Save-OffboardCheckpoint
                        $result.Result='Verified';$result.Resumed=$true;$result.Evidence=$evidence;$Ctx.Log.Invoke('The previously uncertain write is now verified by a fresh read; no write repeated.');return $result
                    }
                    throw 'Pending: a prior write may have applied. Automatic replay is blocked; reconcile the recorded remote change first.'
                }
            }
            if(-not $entry){$entry=[pscustomobject]@{Key=$key;Id=$Step.Id;PlanHash=$Ctx.PlanHash;State='Pending';Attempted=$false;Message=$null;Evidence=$null};$Script:Checkpoint.Entries+=@($entry)}
            $Ctx.CheckpointEntry=$entry;$entry.State='Pending';Save-OffboardCheckpoint
        }
        $Ctx.User=Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties $Script:UserProps -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
        & $Step.Action $Ctx | Out-Null
        $result.Result=if($Ctx.StepState){$Ctx.StepState}elseif($Ctx.DryRun){'Simulated'}else{'Verified'}
        $result.Error=$Ctx.StepMessage
        if(-not $Ctx.DryRun -and $result.Result -eq 'Verified'){$Ctx.CheckpointEntry.Evidence=Get-OffboardStepEvidence $Ctx $Step.Id;$result.Evidence=$Ctx.CheckpointEntry.Evidence}
    } catch {
        $detail=Get-ErrorText $_
        $result.Result=if($Step.Id -eq 'HideGAL_AD' -and -not $Script:JournalWriteFailed){'Warning'}elseif($detail -match '^(Blocked|Pending|Skipped):'){$Matches[1]}else{'Failed'}
        $result.Error=$detail
        $level=if($result.Result -in @('Warning','Skipped')){'WARN'}else{'ERROR'}
        $Ctx.Log.Invoke("$($Step.Id): $detail",$level)
    }
    if($Ctx.CheckpointEntry){$Ctx.CheckpointEntry.State=$result.Result;$Ctx.CheckpointEntry.Message=$result.Error;Save-OffboardCheckpoint}
    return $result
}

function Wait-SharedMailbox([string]$Identity,[int]$Attempts=12,[int]$DelaySeconds=5) {
    for($i=0;$i -lt $Attempts;$i++){
        $check=Get-Mailbox -Identity $Identity -ErrorAction Stop
        if($check.RecipientTypeDetails -eq 'SharedMailbox'){return $check}
        if($i -lt $Attempts-1){[Windows.Forms.Application]::DoEvents();Start-Sleep -Seconds $DelaySeconds}
    }
    throw 'Pending: Exchange accepted the conversion request but Shared type is not yet visible. A retry will only poll; it will not submit conversion again. Licenses are preserved.'
}

function Get-OneDriveAdminBaseline([string]$Site,[string]$Manager) {
    # Enumerate successfully before interpreting absence. An inaccessible baseline is not false.
    try {$admins=@(Get-SiteCollectionAdmins -Site $Site)}
    catch {throw "Blocked: Cannot read site permissions for $Site. The SharePoint sign-in account needs SharePoint administrator AND site collection administrator access on this OneDrive. In SharePoint admin center, grant that operator site-admin access to this specific site, then reopen the tool and retry the original ticket. No manager permission was changed. Service error: $(Get-ErrorText $_)"}
    $match=@($admins|Where-Object {([string]$_.LoginName -replace '^i:0#\.f\|membership\|','') -ieq $Manager -or ($_.Email -and [string]$_.Email -ieq $Manager)})
    if($match.Count -gt 1){throw 'Blocked: ambiguous SharePoint permission baseline.'}
    return [bool]$match.Count
}

function Resolve-OffboardSyncedDistribution($Group) {
    $cloudId=[guid]::Empty
    if(-not [guid]::TryParse([string]$Group.ExternalDirectoryObjectId,[ref]$cloudId) -or $cloudId -eq [guid]::Empty){throw 'Synced list has no immutable cloud object ID; removal refused.'}
    $synced=Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/groups/$cloudId`?`$select=id,onPremisesSyncEnabled,onPremisesSecurityIdentifier,securityEnabled"
    $sid=[string]$synced.onPremisesSecurityIdentifier
    if([string]$synced.id -ine $cloudId.ToString() -or $synced.onPremisesSyncEnabled -ne $true -or $sid -notmatch '^S-1-5-21-\d+-\d+-\d+-\d+$' -or $synced.securityEnabled -ne $false){throw 'Immutable synchronized distribution identity could not be verified; removal refused.'}
    # Query both current SID and migration SID history with binary LDAP assertions.
    # A display-name or SMTP match is never enough to authorize a membership write.
    $adGroup=Resolve-OffboardDistributionSid $sid
    return $adGroup
}

function Resolve-OffboardDistributionSid([string]$Sid) {
    $identity=New-Object System.Security.Principal.SecurityIdentifier($Sid)
    $bytes=New-Object byte[] $identity.BinaryLength
    $identity.GetBinaryForm($bytes,0)
    $escaped=($bytes|ForEach-Object {'\'+$_.ToString('X2')}) -join ''
    $matches=@(Get-ADGroup -LDAPFilter "(|(objectSid=$escaped)(sIDHistory=$escaped))" -Properties member,GroupCategory,SIDHistory -Server $Script:DC @Script:AdCredParams -ErrorAction Stop)
    if($matches.Count -ne 1){throw "Cloud SID $Sid did not resolve to exactly one current/migrated AD group; removal refused."}
    $group=$matches[0]
    $history=@($group.SIDHistory|ForEach-Object {[string]$_})
    if(([string]$group.SID -ne $Sid -and $history -notcontains $Sid) -or [string]$group.GroupCategory -ne 'Distribution'){
        throw 'The immutable SID/current SID history did not match a distribution group; removal refused.'
    }
    return $group
}

function Get-OffboardingLicenseProtection($Ctx) {
    try {
        Connect-EXOIfNeeded
        Assert-MailboxLicenseSafety -Identity $Ctx.Mail
        return @{All=$false;Sids=@();Reason='Mailbox license independence verified.'}
    } catch {$reason=Get-ErrorText $_}
    try {
        $user=Invoke-OffboardingGraph -Uri "https://graph.microsoft.com/v1.0/users/$([Uri]::EscapeDataString($Ctx.Upn))?`$select=id,onPremisesSecurityIdentifier,licenseAssignmentStates"
        if(-not $user.id -or [string]$user.onPremisesSecurityIdentifier -ne [string]$Ctx.User.SID){throw 'Cloud/AD identity mismatch.'}
        $groups=@();$next="https://graph.microsoft.com/v1.0/users/$($user.id)/memberOf/microsoft.graph.group?`$select=id,assignedLicenses,onPremisesSecurityIdentifier,onPremisesSyncEnabled&`$top=999"
        do {$page=Invoke-OffboardingGraph -Uri $next;$groups+=@($page.value);$next=$page.'@odata.nextLink'}while($next)
        $sids=@()
        foreach($group in $groups){
            if($group.PSObject.Properties.Name -notcontains 'assignedLicenses'){throw 'Graph returned limited membership properties; license sources cannot be established.'}
            if(@($group.assignedLicenses).Count -and $group.onPremisesSyncEnabled -eq $true){
                if(-not $group.onPremisesSecurityIdentifier){throw 'A synchronized licensing group has no immutable SID.'}
                $sids+=[string]$group.onPremisesSecurityIdentifier
            }
        }
        foreach($state in @($user.licenseAssignmentStates|Where-Object assignedByGroup)){
            if(@($groups|Where-Object {$_.id -eq $state.assignedByGroup}).Count -ne 1){throw 'A license assignment source is not in the complete direct membership snapshot.'}
        }
        return @{All=$false;Sids=@($sids|Select-Object -Unique);Reason=$reason}
    } catch {
        return @{All=$true;Sids=@();Reason=("$reason Mailbox license independence is unconfirmed. Licensing group identities could not be established ($(Get-ErrorText $_)); all AD groups are conservatively preserved.")}
    }
}

function Set-OffboardTicketInformation($Context,$Run) {
    $info=[ordered]@{DisplayName=[string]$Context.User.DisplayName;Email=[string]$Context.Upn;MailboxVerified=$false;
        MailboxType=$null;ForwardingEnabled=$null;ForwardingTo=$null;DeliverToMailboxAndForward=$null}
    if(!$Context.DryRun -and (Get-Command Get-Mailbox -ErrorAction SilentlyContinue)){
        try{
            $mailbox=Get-Mailbox -Identity $Context.Mail -ErrorAction Stop
            if(!$mailbox -or !$mailbox.RecipientTypeDetails){throw 'Mailbox state was not returned.'}
            if($mailbox.PrimarySmtpAddress){$info.Email=[string]$mailbox.PrimarySmtpAddress}
            $target=[string]$mailbox.ForwardingSmtpAddress
            if(!$target -and $mailbox.ForwardingAddress){
                try{$target=[string](Get-Recipient -Identity $mailbox.ForwardingAddress -ErrorAction Stop).PrimarySmtpAddress}catch{}
            }
            $info.MailboxVerified=$true;$info.MailboxType=[string]$mailbox.RecipientTypeDetails
            $info.ForwardingEnabled=[bool]($mailbox.ForwardingSmtpAddress -or $mailbox.ForwardingAddress)
            $info.ForwardingTo=$target -replace '^smtp:',''
            $info.DeliverToMailboxAndForward=[bool]$mailbox.DeliverToMailboxAndForward
        }catch{ }
    }
    $Run['AccountInformation']=$info
}

#region ================= ACCESS REPORT (read-only) =================
# "What they have access to" tab (added 2026-10-15). Lists what the loaded user is attached to
# beyond their direct AD groups: cloud-only Teams / M365 groups / DLs / security groups, and
# Full Access / Send As / Send on Behalf on OTHER mailboxes (direct or through a group), plus who
# has access to THEIR mailbox. READ-ONLY - it never changes anything; Maintainer chose "list only"
# for now. Same matching logic as the standalone User Access Viewer (UserAccessViewer-GUI.ps1).
#
# Why the mailbox part is slow: Exchange stores permissions on the MAILBOX, not the user, so
# "which mailboxes can this user open" means reading every mailbox's permissions once.
$Script:AccessRunning = $false
$Script:AccessCancel  = $false

# Normalises an identity for matching: trims, drops a "DOMAIN\" prefix, lowercases.
function Get-AccessKey([string]$s) {
    if (-not $s) { return "" }
    $s = $s.Trim()
    if ($s -match '^[^\\@\s]+\\(.+)$') { $s = $Matches[1] }
    return $s.ToLowerInvariant()
}

function Add-AccessKey($Set, $Value, [string]$Label = "1") {
    $k = Get-AccessKey "$Value"
    if ($k -and -not $Set.ContainsKey($k)) { $Set[$k] = $Label }
}

function Get-CloudGroupKind($G) {
    $types = @($G.groupTypes)
    if ($types -contains "Unified") {
        $k = if (@($G.resourceProvisioningOptions) -contains "Team") { "Team" } else { "M365 group" }
    } elseif ($G.mailEnabled -and -not $G.securityEnabled) { $k = "Distribution list" }
    elseif ($G.mailEnabled -and $G.securityEnabled) { $k = "Mail-enabled security" }
    else { $k = "Security group" }
    if ($types -contains "DynamicMembership") { $k += " (dynamic)" }
    return $k
}

function Invoke-GraphPaged([string]$Uri) {
    $items = New-Object System.Collections.Generic.List[object]
    $pages = 0
    while ($Uri -and $pages -lt 50) {
        $r = Invoke-OffboardingGraph -Method GET -Uri $Uri -ErrorAction Stop
        foreach ($v in @($r.value)) { if ($v) { $items.Add($v) } }
        $Uri = $r.'@odata.nextLink'
        $pages++
    }
    return ,$items
}

function Resolve-AccessTrustee([string]$Trustee, $UserKeys, $GroupKeys) {
    $k = Get-AccessKey $Trustee
    if (-not $k) { return $null }
    if ($UserKeys.ContainsKey($k)) { return "Direct" }
    if ($GroupKeys.ContainsKey($k)) { return "Via group: $($GroupKeys[$k])" }
    return $null
}

# Returns rows: Category, Name, Type, Permission, How, Email, Note.
# $Progress is called with a status string; set $Script:AccessCancel to stop the mailbox loop.
function Get-UserAccessReport {
    param($User, [bool]$IncludeMailboxes, [scriptblock]$Progress = { param($m) })
    $rows = New-Object System.Collections.Generic.List[object]
    $addRow = {
        param($Cat, $Name, $Type, $Perm, $How, $Mail, $Note)
        $rows.Add([pscustomobject]@{ Category = $Cat; Name = "$Name"; Type = "$Type"; Permission = "$Perm"; How = "$How"; Email = "$Mail"; Note = "$Note" })
    }
    $userKeys = @{}
    $groupKeys = @{}
    foreach ($v in @($User.SamAccountName, $User.UserPrincipalName, $User.mail, $User.Name)) { Add-AccessKey $userKeys $v }

    # 1. On-prem AD groups (direct) - what "Remove all group memberships" takes away.
    foreach ($dn in @($User.MemberOf)) {
        $cn = if ($dn -match '^CN=((?:\\,|[^,])+)') { $Matches[1] -replace '\\,', ',' } else { $dn }
        & $addRow "AD group" $cn "On-prem AD" "" "Direct" "" "Removed by 'Remove all group memberships'"
        Add-AccessKey $groupKeys $cn $cn
    }

    # 2. Cloud groups / Teams (Graph). Groups synced from AD are skipped here - they are the AD
    #    groups above - so this list is exactly what the AD steps do NOT remove.
    & $Progress "Reading Teams and cloud groups from Microsoft Graph..."
    Connect-GraphIfNeeded
    $base = "https://graph.microsoft.com/v1.0/users/" + [Uri]::EscapeDataString($User.UserPrincipalName)
    $me = Invoke-OffboardingGraph -Method GET -Uri ($base + '?$select=id,displayName,mail,mailNickname') -ErrorAction Stop
    foreach ($v in @($me.id, $me.displayName, $me.mail, $me.mailNickname)) { Add-AccessKey $userKeys $v }
    $trans = Invoke-GraphPaged ($base + '/transitiveMemberOf?$top=999')
    $direct = @{}
    foreach ($d in (Invoke-GraphPaged ($base + '/memberOf?$select=id&$top=999'))) { $direct["$($d.id)"] = $true }
    $owned = @{}
    foreach ($o in (Invoke-GraphPaged ($base + '/ownedObjects?$top=999'))) { if ("$($o.'@odata.type')" -eq '#microsoft.graph.group') { $owned["$($o.id)"] = $o } }
    $member = @{}
    foreach ($t in $trans) { $member["$($t.id)"] = $true }
    $groups = New-Object System.Collections.Generic.List[object]
    foreach ($t in $trans) { $groups.Add($t) }
    foreach ($o in $owned.Values) { if (-not $member.ContainsKey("$($o.id)")) { $groups.Add($o) } }
    foreach ($g in $groups) {
        if ("$($g.'@odata.type')" -ne '#microsoft.graph.group') { continue }   # admin roles / admin units aren't offboarding items
        $id = "$($g.id)"
        if ($member.ContainsKey($id)) { foreach ($v in @($g.displayName, $g.mail, $g.mailNickname, $id)) { Add-AccessKey $groupKeys $v "$($g.displayName)" } }
        if ($g.onPremisesSyncEnabled -and $direct.ContainsKey($id)) { continue }
        $how = if (-not $member.ContainsKey($id)) { "Owner (not a member)" } elseif ($direct.ContainsKey($id)) { "Direct" } else { "Nested (via another group)" }
        if ($member.ContainsKey($id) -and $owned.ContainsKey($id)) { $how += " + Owner" }
        $kind = Get-CloudGroupKind $g
        $cat = if ($kind -like "Team*" -or $kind -like "M365 group*") { "Team / M365 group" } else { "Cloud group" }
        $note = if ($how -like "Nested*") { "Goes away when the parent group membership is removed" }
                elseif ($g.onPremisesSyncEnabled) { "Synced from AD" }
                else { "Cloud-only - NOT removed by this tool" }
        & $addRow $cat $g.displayName $kind "" $how $g.mail $note
    }

    if (-not $IncludeMailboxes) { return ,$rows }

    # 3. Mailbox permissions (Exchange Online).
    & $Progress "Listing mailboxes in Exchange Online..."
    Connect-EXOIfNeeded
    $mbxs = @(Get-EXOMailbox -ResultSize Unlimited -RecipientTypeDetails UserMailbox, SharedMailbox, RoomMailbox, EquipmentMailbox -Properties GrantSendOnBehalfTo -ErrorAction Stop)
    $byKey = @{}
    $own = $null
    foreach ($m in $mbxs) {
        foreach ($v in @($m.Name, $m.Alias, $m.DisplayName, $m.PrimarySmtpAddress, $m.UserPrincipalName, $m.ExternalDirectoryObjectId, $m.Guid)) {
            $k = Get-AccessKey "$v"
            if ($k -and -not $byKey.ContainsKey($k)) { $byKey[$k] = $m }
        }
        if (-not $own -and ($userKeys.ContainsKey((Get-AccessKey "$($m.UserPrincipalName)")) -or $userKeys.ContainsKey((Get-AccessKey "$($m.PrimarySmtpAddress)")))) { $own = $m }
    }
    if ($own) { foreach ($v in @($own.Name, $own.Alias, $own.DisplayName, $own.PrimarySmtpAddress, $own.ExternalDirectoryObjectId, $own.Guid)) { Add-AccessKey $userKeys $v } }
    $ownKey = if ($own) { Get-AccessKey "$($own.PrimarySmtpAddress)" } else { "" }
    $typeLabel = @{ SharedMailbox = "Shared mailbox"; UserMailbox = "User mailbox"; RoomMailbox = "Room"; EquipmentMailbox = "Equipment" }

    $handle = {
        param($Mbx, [string]$MbxText, [string]$Trustee, [string]$Perm, [bool]$Deny)
        $denyNote = if ($Deny) { " (DENY entry)" } else { "" }
        $isOwn = ($Mbx -and $ownKey -and (Get-AccessKey "$($Mbx.PrimarySmtpAddress)") -eq $ownKey)
        if ($isOwn) {
            if ((Resolve-AccessTrustee $Trustee $userKeys $groupKeys) -eq "Direct") { return }
            & $addRow "Access TO their mailbox" $Trustee "" $Perm "" "" ("Someone else's access to this user's mailbox" + $denyNote)
            return
        }
        $how = Resolve-AccessTrustee $Trustee $userKeys $groupKeys
        if (-not $how) { return }
        $note = if ($how -like "Via group*") { "Goes away if they leave that group" } else { "NOT removed by this tool - remove by hand" }
        if ($Mbx) { & $addRow "Mailbox access" $Mbx.DisplayName $typeLabel["$($Mbx.RecipientTypeDetails)"] $Perm $how $Mbx.PrimarySmtpAddress ($note + $denyNote) }
        else { & $addRow "Mailbox access" $MbxText "Other recipient" $Perm $how "" ($note + $denyNote) }
    }

    # Send As: one org-wide call when the tenant allows it, otherwise per mailbox below.
    $sendAsPerMailbox = $false
    try {
        & $Progress "Reading Send As permissions..."
        foreach ($p in @(Get-EXORecipientPermission -ResultSize Unlimited -AccessRights SendAs -ErrorAction Stop)) {
            if ("$($p.Trustee)" -match '^(NT AUTHORITY\\|S-1-5-)') { continue }
            $m = $byKey[(Get-AccessKey "$($p.Identity)")]
            & $handle $m "$($p.Identity)" "$($p.Trustee)" "Send As" ("$($p.AccessControlType)" -eq "Deny")
        }
    } catch {
        Write-GuiLog "Org-wide Send As read failed ($(Get-ErrorText $_)) - reading it per mailbox instead." "WARN"
        $sendAsPerMailbox = $true
    }

    $failed = 0
    $i = 0
    $started = Get-Date
    foreach ($m in $mbxs) {
        if ($Script:AccessCancel) { throw "Stopped by operator - nothing listed. Check Access again, or untick mailbox access for a quick list." }
        $i++
        if ($i -eq 1 -or $i % 10 -eq 0) {
            $left = if ($i -gt 10) { " - about $([math]::Ceiling(((Get-Date) - $started).TotalSeconds / $i * ($mbxs.Count - $i) / 60)) min left" } else { "" }
            & $Progress "Reading mailbox permissions: $i of $($mbxs.Count)$left (click Stop to cancel)"
        }
        foreach ($t in @($m.GrantSendOnBehalfTo)) { if ($t) { & $handle $m "" "$t" "Send on Behalf" $false } }
        try {
            foreach ($p in @(Get-EXOMailboxPermission -Identity "$($m.PrimarySmtpAddress)" -ErrorAction Stop)) {
                if ($p.IsInherited -or "$($p.User)" -match '^(NT AUTHORITY\\|S-1-5-)') { continue }
                $rights = (@($p.AccessRights) -join ",") -replace '^FullAccess$', 'Full Access'
                & $handle $m "" "$($p.User)" $rights ([bool]$p.Deny)
            }
            if ($sendAsPerMailbox) {
                foreach ($p in @(Get-EXORecipientPermission -Identity "$($m.PrimarySmtpAddress)" -AccessRights SendAs -ErrorAction Stop)) {
                    if ("$($p.Trustee)" -match '^(NT AUTHORITY\\|S-1-5-)') { continue }
                    & $handle $m "" "$($p.Trustee)" "Send As" ("$($p.AccessControlType)" -eq "Deny")
                }
            }
        } catch { $failed++ }
    }
    if ($failed) { Write-GuiLog "$failed mailbox(es) couldn't be read - their permissions are missing from the list." "WARN" }
    return ,$rows
}
#endregion

#region ================= STEP REGISTRY =================
<#  HOW TO ADD A STEP
    Copy any block below into the $Script:Steps array and edit:
      Id       - unique short name (used in logs/summary)
      Tab      - which GUI tab it appears on ("Active Directory", "Mailbox",
                 "Cloud", or any NEW name - a new tab is created automatically)
      Text     - checkbox label
      Default  - $true = pre-checked
      NeedsMgr - $true = requires the Manager field to be filled in
      Action   - scriptblock that does the work. It receives $ctx with:
                   $ctx.User    (AD user object, freshly re-read at run start)
                   $ctx.Upn     (UserPrincipalName - use for Graph / SharePoint)
                   $ctx.Mail    (mail, else UPN   - use for Exchange Online)
                   $ctx.Mgr     (manager field)   $ctx.Ticket
                   $ctx.DryRun  (test mode bool)  $ctx.Timestamp
                   $ctx.Results (results of steps that already ran, by Id:
                                 "OK" / "Simulated" / "FAILED")
                   $ctx.Log     "message"[, "LEVEL"]      - write to log
                   $ctx.Do      "did X" { real work }     - runs the block,
                                or logs "WOULD: did X" in test mode.
                   $ctx.Record  @{ ... }  - UNDO JOURNAL. Call it INSIDE the Do block,
                                right after the change succeeds, with whatever
                                "before" state undo needs; then add a matching
                                case to Invoke-UndoEntry. For a change that can't
                                be reversed, record @{ NotUndoable = "what to do" }.
                 Steps run in the order listed here, with ErrorAction Stop in
                 effect - but EXO cmdlets live in a module that ignores the
                 caller's preference, so pass -ErrorAction Stop to them explicitly.
                 Throw on fatal problems; the runner catches and records it.
#>
$Script:Steps = @(
    # ---------------- ACTIVE DIRECTORY ----------------
    @{ Id = 'DisableAD'; Tab = 'Active Directory'; Text = 'Disable AD account'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           if (-not $ctx.User.Enabled) { $ctx.Log.Invoke("AD account is already disabled."); return }
           $ctx.Do.Invoke("AD account disabled.", {
               try {
                   Disable-ADAccount -Identity $ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
               } catch {
                   throw "Disable AD failed for $($ctx.User.SamAccountName), using $($Script:OperatorName) on $($Script:DC): $(Get-ErrorText $_). An open AD console does not supply credentials to this tool; confirm this account has permission to disable the user."
               }
               $ctx.Record.Invoke(@{ WasEnabled = $true })
               $verified = Get-ADUser -Identity $ctx.User.ObjectGUID -Properties Enabled -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
               if ($verified.Enabled) { throw "Disable AD verification failed: $($ctx.User.SamAccountName) is still enabled on $($Script:DC)." }
               $ctx.Log.Invoke("Verified: AD account $($ctx.User.SamAccountName) is disabled on $($Script:DC), using $($Script:OperatorName). Refresh ADUC and confirm it is connected to this DC if it shows an older state.")
           })
       } },

    @{ Id = 'RandomPassword'; Tab = 'Active Directory'; Text = 'Randomize password'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           $ctx.Do.Invoke("Password randomized.", {
               $bytes = New-Object byte[] 24
               $rng=[System.Security.Cryptography.RandomNumberGenerator]::Create()
               try{$rng.GetBytes($bytes)}finally{$rng.Dispose()}
               $pw = ConvertTo-SecureString ([Convert]::ToBase64String($bytes) + "!Aa1") -AsPlainText -Force
               try{Set-ADAccountPassword -Identity $ctx.User.ObjectGUID -NewPassword $pw -Reset -Server $Script:DC @Script:AdCredParams -ErrorAction Stop}
               finally{$pw.Dispose();[Array]::Clear($bytes,0,$bytes.Length)}
               $ctx.Record.Invoke(@{ NotUndoable = "Password was randomized - the old one can't be restored. Reset it and give the user the new one." })
           })
       } },

    @{ Id = 'StampDescription'; Tab = 'Active Directory'; Text = 'Stamp description with offboard date + ticket (keeps the old one)'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           $note = "Offboarded $(Get-Date -Format 'yyyy-MM-dd') by $($Script:OperatorName) - Ticket: $($ctx.Ticket)"
           $old = [string]$ctx.User.Description
           # Keep whatever was there (Inventory Manager reads the Description) unless this is a re-run.
           if ($old -and $old -notlike 'Offboarded *') { $note = "$note | Was: $old" }
           if ($note.Length -gt 1024) { $note = $note.Substring(0, 1024) }
           $ctx.Do.Invoke("Description stamped: $note", {
               Set-ADUser -Identity $ctx.User -Server $Script:DC -Description $note @Script:AdCredParams
               $ctx.Record.Invoke(@{ OldDescription = $old })
               if([string](Get-ADUser -Identity $ctx.User.ObjectGUID -Properties Description -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Description -cne $note){throw 'Offboarding description readback was not confirmed.'}
           })
       } },

    @{ Id = 'EnableCloudManagement'; Tab = 'Mailbox'; Text = 'Enable cloud management of Exchange attributes (requires confirmation)'; Default = $false; NeedsMgr = $false
       Action = {
           param($ctx)
           if(-not $Script:InteractiveOffboarding){throw 'Blocked: Cloud management transfer requires interactive user authentication.'}
           $mbx=Get-Mailbox -Identity $ctx.Mail -ErrorAction Stop
           if($mbx.IsDirSynced -ne $true){$ctx.Log.Invoke('Mailbox is not directory-synchronized; attribute transfer is unnecessary.');return}
           if($mbx.IsExchangeCloudManaged -eq $true){$ctx.Log.Invoke('Exchange attributes are already cloud managed.');return}
           $ctx.Do.Invoke('Exchange attribute management transferred to cloud.',{
               Set-Mailbox -Identity $ctx.Mail -IsExchangeCloudManaged $true -ErrorAction Stop
               $ctx.Record.Invoke(@{NotUndoable='Exchange attribute management transferred to cloud. Do not restore on-premises authority without reviewing cloud attribute changes.'})
               if((Get-Mailbox -Identity $ctx.Mail -ErrorAction Stop).IsExchangeCloudManaged -ne $true){throw 'Pending: Cloud management transfer is not yet visible. Retry will verify its state.'}
           })
       } },
    @{ Id = 'HideGAL_AD'; Tab = 'Active Directory'; Text = 'Hide from address lists (best effort; does not block completion)'; Default = $true; NeedsMgr = $false
       Action = { param($ctx) Set-OffboardGalHidden $ctx } },
    @{ Id = 'ExportGroups'; Tab = 'Active Directory'; Text = 'Export group memberships to CSV (before removal)'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           $path = Join-Path $Script:LogPath "Groups_$($ctx.User.SamAccountName)_$($ctx.Timestamp).csv"
           # Read-only: runs even in test mode so the export can be verified
           if (-not $ctx.User.MemberOf) { $ctx.Log.Invoke("User has no group memberships (besides the primary group) - nothing to export."); return }
           $ctx.User.MemberOf | ForEach-Object { [PSCustomObject]@{ User = $ctx.User.SamAccountName; GroupDN = $_ } } |
               Export-Csv -Path $path -NoTypeInformation
           $ctx.Log.Invoke("Group memberships exported to $path")
       } },

    @{ Id = 'RemoveGroups'; Tab = 'Active Directory'; Text = 'Remove all group memberships'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           $protection=Get-OffboardingLicenseProtection $ctx
           if($protection.All){if($protection.Reason -like 'Skipped: Mailbox archive or hold;*'){throw $protection.Reason};throw ('Blocked: '+$protection.Reason)}
           if ($ctx.DryRun) {
               foreach($g in $ctx.User.MemberOf){
                   $group=Get-ADGroup -Identity $g -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                   if([string]$group.SID -in $protection.Sids){$ctx.Log.Invoke("WOULD PRESERVE licensing group: $g",'WARN');$ctx.StepState=if($protection.Reason -like 'Skipped: Mailbox archive or hold;*'){'Skipped'}else{'Blocked'};$ctx.StepMessage=if($ctx.StepState -eq 'Skipped'){$protection.Reason}else{'Licensing memberships require a license-independent mailbox.'}}
                   else{$ctx.Log.Invoke("WOULD: remove membership in $g",'TEST')}
               }
               return
           }
           $removed = New-Object System.Collections.ArrayList; $failed = 0
           $preserved=0
           $failures=New-Object 'System.Collections.Generic.List[string]'
           foreach ($g in $ctx.User.MemberOf) {
               if($Script:JournalWriteFailed){throw 'Shared journal failed; no further group changes will be attempted.'}
               try {
                   $group=Get-ADGroup -Identity $g -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                   if([string]$group.SID -in $protection.Sids){$preserved++;$ctx.Log.Invoke("Preserved licensing membership: $g. $($protection.Reason)",'WARN');continue}
                   Start-OffboardMutation $ctx
                   Remove-ADGroupMember -Identity $g -Members $ctx.User -Confirm:$false -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                   [void]$removed.Add([string]$g)
                   $ctx.Record.Invoke(@{Groups=@([string]$g)})
                   $check=Get-ADUser -Identity $ctx.User.ObjectGUID -Properties MemberOf -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                   if(@($check.MemberOf) -contains $g){throw 'AD still reports direct group membership after removal.'}
               }
               catch {
                   $failed++
                   $reason=Get-ErrorText $_
                   $failures.Add("${g}: $reason")
                   $ctx.Log.Invoke("Group removal failed ($g), actor $($Script:OperatorName), DC $($Script:DC): $reason. Verify delegated Write member permission on this group; the account was not switched or elevated.", "ERROR")
               }
           }
           $ctx.Log.Invoke("Removed from $($removed.Count) group(s).")
           if ($failed) { throw "$failed group removal(s) failed: $($failures -join '; '). See shared log for actor/DC details." }
           if($preserved){if($protection.Reason -like 'Skipped: Mailbox archive or hold;*'){throw ($protection.Reason+" $preserved licensing membership(s) retained; other non-licensing memberships removed.")};throw "Blocked: $preserved licensing membership(s) were preserved; other verified non-licensing memberships were removed."}
       } },

    @{ Id = 'MoveOU'; Tab = 'Active Directory'; Text = 'Move to Disabled Users OU (path set below)'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           $targetOU = $Script:TxtOU.Text.Trim()
           try { $null = Get-ADOrganizationalUnit -Identity $targetOU -Server $Script:DC @Script:AdCredParams -ErrorAction Stop }
           catch { throw "Target OU does not exist: $targetOU - fix the path on the Active Directory tab." }
           $originalOU = ($ctx.User.DistinguishedName -split '(?<!\\),', 2)[1]
           if ($originalOU -eq $targetOU) { $ctx.Log.Invoke("Already in $targetOU."); return }
           $ctx.Do.Invoke("Moved to $targetOU.", {
               Move-ADObject -Identity $ctx.User.ObjectGUID -TargetPath $targetOU -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
               $ctx.Record.Invoke(@{ OriginalOU = $originalOU })
               $moved=Get-ADUser -Identity $ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
               if(($moved.DistinguishedName -split '(?<!\\),',2)[1] -ine $targetOU){throw 'Disabled OU move readback was not confirmed.'}
           })
       } },

    @{ Id = 'DeltaSync'; Tab = 'Active Directory'; Text = "Trigger ADSync delta sync ($($Script:ADSyncServer))"; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           # Not journaled: undo always triggers its own delta sync after reversing any AD change.
           $ctx.Do.Invoke("Delta sync triggered.", { Invoke-DeltaSync })
       } },

    # ---------------- MAILBOX (EXO) ----------------
    @{ Id = 'RemoveDistributionLists'; Tab = 'Mailbox'; Text = 'Remove from all distribution lists'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           if([string]::IsNullOrWhiteSpace($ctx.Upn)){throw 'Selected user has no UPN; no distribution query was sent.'}
           $recipient=Get-Recipient -Identity $ctx.Mail -ErrorAction Stop
           if(-not $recipient.DistinguishedName){throw 'Selected Exchange recipient has no distinguished name.'}
           $recipientDn=[string]$recipient.DistinguishedName
           $escaped=$recipientDn.Replace("'","''")
           $filter="Members -eq '$escaped'"
           # This is a server-filtered selected-user query, not enumeration of all group members.
           $direct=@(Get-DistributionGroup -Filter $filter -ResultSize Unlimited -ErrorAction Stop)
           $distribution=@($direct | Where-Object { [string]$_.RecipientTypeDetails -in @('MailUniversalDistributionGroup','MailNonUniversalGroup') })
           $path=Join-Path $Script:LogPath "DistributionLists_$($ctx.User.SamAccountName)_$($ctx.Timestamp).csv"
           @($distribution | Select-Object @{n='User';e={$ctx.Upn}},DisplayName,PrimarySmtpAddress,DistinguishedName,IsDirSynced) |
               Export-Csv -LiteralPath $path -NoTypeInformation -Encoding UTF8
           $ctx.Log.Invoke("Distribution membership snapshot exported to $path")
           $failed=0
           foreach($g in $distribution){
               if($Script:JournalWriteFailed){throw 'Shared journal failed; no further distribution changes will be attempted.'}
               $smtp=[string]$g.PrimarySmtpAddress
               if($g.IsDirSynced -eq $true){
                   try {
                       $adGroup=Resolve-OffboardSyncedDistribution $g
                       $adUser=Get-ADUser -Identity $ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                       if(@($adGroup.member) -notcontains $adUser.DistinguishedName){
                           $ctx.Log.Invoke("AD distribution membership already absent for ${smtp}; Exchange may be waiting for synchronization.", 'WARN')
                       } elseif($ctx.DryRun){
                           $ctx.Log.Invoke("WOULD: Remove $($ctx.Upn) from AD-synchronized distribution list $smtp", 'TEST')
                       } else {
                           Start-OffboardMutation $ctx
                           Remove-ADGroupMember -Identity $adGroup.ObjectGUID -Members $adUser.ObjectGUID -Confirm:$false -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                           $ctx.Record.Invoke(@{ GroupSmtp=$smtp; AdGroupGuid=[string]$adGroup.ObjectGUID; AdSynced=$true })
                           Save-SessionFile
                           $check=Get-ADGroup -Identity $adGroup.ObjectGUID -Properties member -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                           if(@($check.member) -contains $adUser.DistinguishedName){throw 'AD still reports direct distribution membership.'}
                           $ctx.Log.Invoke("Removed and verified AD distribution membership: $smtp. Cloud results will update after directory synchronization.")
                       }
                   } catch {$failed++;$ctx.Log.Invoke("Synced distribution removal failed ($smtp): $($_.Exception.Message)", 'ERROR')}
                   continue
               }
               if(-not $smtp){$failed++;$ctx.Log.Invoke('Distribution list has no SMTP identity; removal refused.', 'ERROR');continue}
               if($ctx.DryRun){$ctx.Log.Invoke("WOULD: Remove $($ctx.Upn) from cloud distribution list $smtp", 'TEST');continue}
               try {
                   Start-OffboardMutation $ctx
                   Remove-DistributionGroupMember -Identity $g.Identity -Member $recipientDn -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop
                   # Journal immediately after mutation, before verification can fail.
                   $ctx.Record.Invoke(@{ GroupSmtp=$smtp; GroupGuid=[string]$g.Guid; RecipientDn=$recipientDn })
                   Save-SessionFile
                   $remaining=@(Get-DistributionGroup -Filter "PrimarySmtpAddress -eq '$($smtp.Replace("'","''"))' -and Members -eq '$escaped'" -ErrorAction Stop)
                   if($remaining.Count){throw 'Exchange still reports direct membership; verify synchronization/replication before retrying.'}
                   $ctx.Log.Invoke("Removed and verified distribution membership: $smtp")
               } catch {$failed++;$ctx.Log.Invoke("Distribution removal failed ($smtp): $($_.Exception.Message)", 'ERROR')}
           }
           # Discover remaining indirect distribution memberships without changing shared groups
           # or removing mail-enabled security memberships through this action.
           $queue=New-Object 'System.Collections.Generic.Queue[object]'
           $seen=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
           foreach($g in @(Get-DistributionGroup -Filter $filter -ResultSize Unlimited -ErrorAction Stop)){
               if($g.DistinguishedName){$queue.Enqueue($g)}
           }
           while($queue.Count){
               $g=$queue.Dequeue()
               if(-not $seen.Add([string]$g.DistinguishedName)){continue}
               if(-not $ctx.DryRun -and $g.IsDirSynced -ne $true -and [string]$g.RecipientTypeDetails -in @('MailUniversalDistributionGroup','MailNonUniversalGroup')){
                   $failed++
                   $ctx.Log.Invoke("Remaining distribution membership: $($g.PrimarySmtpAddress). It may be nested through another group. Review the user's membership path; shared groups were not changed.", 'ERROR')
               }
               $parentDn=([string]$g.DistinguishedName).Replace("'","''")
               foreach($parent in @(Get-DistributionGroup -Filter "Members -eq '$parentDn'" -ResultSize Unlimited -ErrorAction Stop)){
                   if(-not $parent.DistinguishedName){throw 'A parent distribution group has no distinguished name; coverage is incomplete.'}
                   $queue.Enqueue($parent)
               }
           }
           $ctx.Log.Invoke('Distribution check excludes rule-based dynamic distribution lists and does not remove security group memberships. Synced distribution changes appear in Exchange after directory synchronization.', 'WARN')
           if($failed){throw "$failed distribution removal/remaining membership issue(s); see log and exported snapshot."}
       } },

    @{ Id = 'ExportMbxPerms'; Tab = 'Mailbox'; Text = 'Export mailbox permissions to CSV (before changes)'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           $path = Join-Path $Script:LogPath "Permissions_$($ctx.User.SamAccountName)_$($ctx.Timestamp).csv"
           $mp = Get-MailboxPermission -Identity $ctx.Mail -ErrorAction Stop | Where-Object { $_.User -notlike "NT AUTHORITY\SELF" -and -not $_.IsInherited }
           $rp = Get-RecipientPermission -Identity $ctx.Mail -ErrorAction Stop | Where-Object { $_.Trustee -notlike "NT AUTHORITY\SELF" }
           @($mp) + @($rp) | Export-Csv -Path $path -NoTypeInformation
           $ctx.Log.Invoke("Mailbox permissions exported to $path")
       } },

    @{ Id = 'ConvertShared'; Tab = 'Mailbox'; Text = 'Convert mailbox to Shared'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           $mbx = Get-Mailbox -Identity $ctx.Mail -ErrorAction Stop
           if ($mbx.RecipientTypeDetails -eq 'SharedMailbox') { $ctx.Log.Invoke("Mailbox is already Shared.") }
           else {
               if($ctx.ResumeConversion){$ctx.Log.Invoke('A prior conversion request is recorded; checking its result without resubmitting.');$mbx=Wait-SharedMailbox -Identity $ctx.Mail}
               else {
                   $ctx.Do.Invoke("Mailbox Shared conversion verified.", {
                       Set-Mailbox -Identity $ctx.Mail -Type Shared -ErrorAction Stop
                       $ctx.Record.Invoke(@{ OldType = [string]$mbx.RecipientTypeDetails; NotUndoable='Mailbox type changed. Review current licensing and later changes before manually restoring its prior type.' })
                       $null=Wait-SharedMailbox -Identity $ctx.Mail
                   })
               }
           }

           $bytes = Get-MailboxBytes (Get-MailboxStatistics -Identity $ctx.Mail -ErrorAction SilentlyContinue)
           if ($null -ne $bytes) {
               $gb = [Math]::Round($bytes / 1GB, 2)
               $lvl = if ($bytes -gt $Script:SharedMbxMaxBytes) { "WARN" } else { "INFO" }
               $ctx.Log.Invoke("Mailbox size: $gb GB (over 50 GB requires a retained license).", $lvl)
           }
       } },

    @{ Id = 'ForwardMail'; Tab = 'Mailbox'; Text = 'Forward mail to manager (deliver + forward)'; Default = $false; NeedsMgr = $true
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           $before = Get-Mailbox -Identity $ctx.Mail -ErrorAction Stop
           $ctx.Do.Invoke("Mail forwarding to $($ctx.Mgr) enabled (deliver + forward).", {
               Set-Mailbox -Identity $ctx.Mail -ForwardingAddress $ctx.Mgr -DeliverToMailboxAndForward $true -ErrorAction Stop
               $ctx.Record.Invoke(@{ OldForwardingAddress = [string]$before.ForwardingAddress; OldDeliverAndForward = [bool]$before.DeliverToMailboxAndForward })
               $forwarded=Get-Mailbox -Identity $ctx.Mail -ErrorAction Stop
               if(-not $forwarded.DeliverToMailboxAndForward -or -not $forwarded.ForwardingAddress){throw 'Forwarding settings were not confirmed.'}
               $actualRecipient=Get-Recipient -Identity $forwarded.ForwardingAddress -ErrorAction Stop
               $wantedRecipient=Get-Recipient -Identity $ctx.Mgr -ErrorAction Stop
               if([string]$actualRecipient.Guid -ine [string]$wantedRecipient.Guid){throw 'Forwarding recipient readback did not match the selected manager.'}
           })
       } },

    @{ Id = 'AutoReply'; Tab = 'Mailbox'; Text = 'Enable auto-reply (references manager if set)'; Default = $false; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           $msg = if ($ctx.Mgr) { "$($ctx.User.Name) is no longer with Example Organization. Please contact $($ctx.Mgr) for assistance." }
                  else { "$($ctx.User.Name) is no longer with Example Organization." }
           $before = Get-MailboxAutoReplyConfiguration -Identity $ctx.Mail -ErrorAction Stop
           $ctx.Do.Invoke("Auto-reply enabled: `"$msg`"", {
               Set-MailboxAutoReplyConfiguration -Identity $ctx.Mail -AutoReplyState Enabled -InternalMessage $msg -ExternalMessage $msg -ExternalAudience All -ErrorAction Stop
               $ctx.Record.Invoke(@{ OldState = [string]$before.AutoReplyState; OldInternal = [string]$before.InternalMessage
                                     OldExternal = [string]$before.ExternalMessage; OldAudience = [string]$before.ExternalAudience })
               $reply=Get-MailboxAutoReplyConfiguration -Identity $ctx.Mail -ErrorAction Stop
               if([string]$reply.AutoReplyState -ne 'Enabled' -or [string]$reply.ExternalAudience -ne 'All'){throw 'Auto-reply settings were not confirmed.'}
           })
       } },

    @{ Id = 'GrantMbxAccess'; Tab = 'Mailbox'; Text = 'Grant manager Full Access + SendAs'; Default = $false; NeedsMgr = $true
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           # Only permissions the manager didn't already have get journaled, so undo never strips
           # access they had before this offboarding.
           $hadFull   = [bool](Get-MailboxPermission -Identity $ctx.Mail -User $ctx.Mgr -ErrorAction Stop | Where-Object { $_.AccessRights -match 'FullAccess' -and -not $_.Deny })
           $hadSendAs = [bool](Get-RecipientPermission -Identity $ctx.Mail -Trustee $ctx.Mgr -ErrorAction Stop | Where-Object { $_.AccessRights -match 'SendAs' -and $_.AccessControlType -ne 'Deny' })
           $ctx.Do.Invoke("$($ctx.Mgr) granted Full Access + SendAs.", {
               if (-not $hadFull) {
                   Add-MailboxPermission -Identity $ctx.Mail -User $ctx.Mgr -AccessRights FullAccess -InheritanceType All -AutoMapping $true -ErrorAction Stop | Out-Null
                   $ctx.Record.Invoke(@{ Manager = $ctx.Mgr; Right = 'FullAccess'; BaselineAbsent=$true; NotUndoable='FullAccess was added from a readable absent baseline. Review later grants before manual removal; automatic permission undo is disabled.' })
               }
               if (-not $hadSendAs) {
                   Add-RecipientPermission -Identity $ctx.Mail -Trustee $ctx.Mgr -AccessRights SendAs -Confirm:$false -ErrorAction Stop | Out-Null
                   $ctx.Record.Invoke(@{ Manager = $ctx.Mgr; Right = 'SendAs'; BaselineAbsent=$true; NotUndoable='SendAs was added from a readable absent baseline. Review later grants before manual removal; automatic permission undo is disabled.' })
               }
               if(-not @(Get-MailboxPermission -Identity $ctx.Mail -User $ctx.Mgr -ErrorAction Stop|Where-Object {$_.AccessRights -match 'FullAccess' -and -not $_.Deny}).Count){throw 'Pending: FullAccess addition is not yet confirmed.'}
               if(-not @(Get-RecipientPermission -Identity $ctx.Mail -Trustee $ctx.Mgr -ErrorAction Stop|Where-Object {$_.AccessRights -match 'SendAs' -and $_.AccessControlType -ne 'Deny'}).Count){throw 'Pending: SendAs addition is not yet confirmed.'}
           })
       } },

    @{ Id = 'DisableProtocols'; Tab = 'Mailbox'; Text = 'Disable ActiveSync / OWA / IMAP / POP on the mailbox'; Default = $false; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-EXOIfNeeded
           $before = Get-CASMailbox -Identity $ctx.Mail -ErrorAction Stop
           $ctx.Do.Invoke("ActiveSync/OWA/IMAP/POP disabled.", {
               Set-CASMailbox -Identity $ctx.Mail -ActiveSyncEnabled $false -OWAEnabled $false -ImapEnabled $false -PopEnabled $false -ErrorAction Stop
               $ctx.Record.Invoke(@{ ActiveSync = [bool]$before.ActiveSyncEnabled; OWA = [bool]$before.OWAEnabled
                                     Imap = [bool]$before.ImapEnabled; Pop = [bool]$before.PopEnabled })
               $protocols=Get-CASMailbox -Identity $ctx.Mail -ErrorAction Stop
               if($protocols.ActiveSyncEnabled -ne $false -or $protocols.OWAEnabled -ne $false -or $protocols.ImapEnabled -ne $false -or $protocols.PopEnabled -ne $false){throw 'One or more selected mailbox protocols are still enabled or unconfirmed.'}
           })
       } },

    # ---------------- CLOUD ----------------
    # Order matters: revoke first (security), archive while the OneDrive is still licensed,
    # and remove licenses LAST, only once the mailbox is confirmed not to need one.
    @{ Id = 'RevokeSessions'; Tab = 'Cloud'; Text = 'Revoke all Entra sign-in sessions / refresh tokens'; Default = $true; NeedsMgr = $false
       Action = {
           param($ctx)
           Connect-GraphIfNeeded
           $ctx.Do.Invoke("All sign-in sessions revoked.", {
               $revoked=Invoke-OffboardingGraph -Method POST -Uri "https://graph.microsoft.com/v1.0/users/$($ctx.CloudUserId)/revokeSignInSessions"
               $ctx.Record.Invoke(@{ NotUndoable = "Sign-in sessions were revoked - harmless, the user just signs in again." })
               if($revoked.value -ne $true){throw 'Microsoft did not confirm the session-revocation request.'}
           })
       } },

    @{ Id = 'ArchiveOneDrive'; Tab = 'Cloud'; Text = "Copy OneDrive files to SharePoint (temporarily disabled)"; Default = $false; NeedsMgr = $false
       Action = {
           param($ctx)
           $Script:LastArchive = $null
           try {
               Start-OffboardMutation $ctx
               $stats = Invoke-OneDriveArchive -Upn $ctx.Upn -UserFolderName $ctx.User.SamAccountName `
                            -Move:$ctx.ClearOneDrive -DryRun:$ctx.DryRun -Log $ctx.Log
               $ctx.Log.Invoke("Archive result: found=$($stats.Items) copied=$($stats.Copied) deleted=$($stats.Deleted) cleared=$($stats.Cleared)")
           }
           finally {
               # Journal what really happened (even on a partial failure) - undo can't move files
               # back, so this goes in the undo report as a manual follow-up.
               $a = $Script:LastArchive
               if (-not $ctx.DryRun -and $a -and ($a.Folder -or $a.Deleted)) {
                   $ctx.Record.Invoke(@{ NotUndoable = "OneDrive copy destination '$($a.Folder)': $($a.Copied) top-level copies confirmed. Originals retained. Content/version history needs independent review. No operator site-admin grant was made." })
               }
           }
       } },

    @{ Id = 'OneDriveAccess'; Tab = 'Cloud'; Text = "Grant manager access to OneDrive (temporarily disabled)"; Default = $false; NeedsMgr = $true
       Action = {
           param($ctx)
           $odUrl = Get-UserOneDriveUrl -Upn $ctx.Upn
           $wasAdmin = Get-OneDriveAdminBaseline -Site $odUrl -Manager $ctx.Mgr
           if ($wasAdmin) { $ctx.Log.Invoke("$($ctx.Mgr) is already a site admin on $odUrl."); return }
           $ctx.Do.Invoke("$($ctx.Mgr) added as OneDrive site admin: $odUrl", {
               Set-SiteCollectionAdminAccess -Site $odUrl -Upn $ctx.Mgr -Enable $true
               $ctx.Record.Invoke(@{ Manager = $ctx.Mgr; Site = $odUrl; BaselineAbsent=$true; NotUndoable='Site-admin access was added from a readable absent baseline. Review subsequent access changes before manual removal; automatic permission undo is disabled.' })
               if(-not (Test-SiteCollectionAdmin -Site $odUrl -Upn $ctx.Mgr)){throw 'Pending: OneDrive site-admin grant was not confirmed.'}
           })
       } },

    @{ Id = 'RemoveLicenses'; Tab = 'Cloud'; Text = 'Remove directly-assigned M365 licenses (only if mailbox is safely Shared)'; Default = $false; NeedsMgr = $false
       Action = {
           param($ctx)
           # ---- Safety gate: an unconverted or license-dependent mailbox gets deleted after 30 days ----
           Connect-EXOIfNeeded
           Assert-MailboxLicenseSafety -Identity $ctx.Mail -SimulatedConversion:($ctx.DryRun -and $ctx.Results['ConvertShared'] -eq 'Simulated')
           # ---- Only direct assignments can be removed; group-based ones come from group membership ----
           Connect-GraphIfNeeded
           $lic = @((Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$($ctx.CloudUserId)/licenseDetails").value)
           if (-not $lic) { $ctx.Log.Invoke("No licenses assigned."); return }
           $states = (Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$($ctx.CloudUserId)?`$select=licenseAssignmentStates").licenseAssignmentStates
           $directIds = @($states | Where-Object { -not $_.assignedByGroup } | ForEach-Object { $_.skuId } | Select-Object -Unique)
           $groupOnly = $lic | Where-Object { $directIds -notcontains $_.SkuId }
           if ($groupOnly) {
               $ctx.Log.Invoke("Group-assigned license(s) left alone: $($groupOnly.SkuPartNumber -join ', ') - removing the user from the licensing group(s) handles these.", "WARN")
           }
           $direct = $lic | Where-Object { $directIds -contains $_.SkuId }
           if (-not $direct) { $ctx.Log.Invoke("No directly-assigned licenses to remove."); return }
           $ctx.Do.Invoke("Removed license(s): $($direct.SkuPartNumber -join ', ').", {
               Invoke-OffboardingGraph -Method POST -Uri "https://graph.microsoft.com/v1.0/users/$($ctx.CloudUserId)/assignLicense" -Body @{removeLicenses=@($direct.SkuId);addLicenses=@()} | Out-Null
               $ctx.Record.Invoke(@{ SkuIds = @($direct.SkuId); SkuNames = @($direct.SkuPartNumber) })
               $remaining=(Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$($ctx.CloudUserId)?`$select=licenseAssignmentStates").licenseAssignmentStates
               $stillDirect=@($remaining | Where-Object {-not $_.assignedByGroup -and @($direct.SkuId) -contains $_.skuId})
               if($stillDirect.Count){throw 'Direct license removal was not confirmed. Refresh licensing before retrying.'}
           })
       } }
)

# Presets: map preset name -> list of step Ids to check (everything else unchecked)
$Script:Presets = [ordered]@{
    'Full offboard'   = $Script:Steps.Id
    'Standard (defaults)' = ($Script:Steps | Where-Object { $_.Default }).Id
    'AD only'         = ($Script:Steps | Where-Object { $_.Tab -eq 'Active Directory' }).Id
    'Mailbox only'    = ($Script:Steps | Where-Object { $_.Tab -eq 'Mailbox' }).Id
    'Uncheck everything' = @()
}
#endregion

#region ================= UNDO MODE (-UndoFrom) =================
function ConvertTo-MailboxTypeParam {
    # RecipientTypeDetails (what Get-Mailbox reports) -> the value Set-Mailbox -Type accepts.
    param([string]$RecipientTypeDetails)
    switch ($RecipientTypeDetails) {
        'RoomMailbox'      { 'Room' }
        'EquipmentMailbox' { 'Equipment' }
        default            { 'Regular' }
    }
}

function Test-UndoAlreadyRestored($Entry,$Ctx) {
    $d=$Entry.Data
    switch($Entry.Step){
        'DisableAD' {return [bool](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties Enabled -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Enabled}
        'StampDescription' {return [string](Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties Description -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).Description -ceq [string]$d.OldDescription}
        'MoveOU' {$dn=[string](Get-ADUser -Identity $Ctx.User.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).DistinguishedName;return ($dn -split '(?<!\\),',2)[1] -ieq [string]$d.OriginalOU}
        'RemoveGroups' {$current=@((Get-ADUser -Identity $Ctx.User.ObjectGUID -Properties MemberOf -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).MemberOf);return @($d.Groups|Where-Object {$current -notcontains $_}).Count -eq 0}
        'ConvertShared' {return $d.OldType -and [string](Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop).RecipientTypeDetails -eq [string]$d.OldType}
        'HideGAL_AD' {if($d.Authority -eq 'Cloud' -or [string]$d.NotUndoable -like 'Cloud GAL hiding was set.*'){return -not [bool](Get-Mailbox -Identity $Ctx.Mail -ErrorAction Stop).HiddenFromAddressListsEnabled}}
        'GrantMbxAccess' {if($d.BaselineAbsent){$state=Get-OffboardStepEvidence $Ctx 'GrantMbxAccess';if($d.Right -eq 'FullAccess'){return -not $state.Full};if($d.Right -eq 'SendAs'){return -not $state.SendAs}}}
        'DisableProtocols' {$v=Get-OffboardStepEvidence $Ctx 'DisableProtocols';return [bool]$v.ActiveSync -eq [bool]$d.ActiveSync -and [bool]$v.OWA -eq [bool]$d.OWA -and [bool]$v.IMAP -eq [bool]$d.Imap -and [bool]$v.POP -eq [bool]$d.Pop}
        'ForwardMail' {$v=Get-OffboardStepEvidence $Ctx 'ForwardMail';return [string]$v.Recipient -eq [string]$d.OldForwardingAddress -and [string]$v.Smtp -eq [string]$d.OldForwardingSmtpAddress -and [bool]$v.Deliver -eq [bool]$d.OldDeliverAndForward}
        'AutoReply' {$v=Get-OffboardStepEvidence $Ctx 'AutoReply';return [string]$v.State -eq [string]$d.OldState -and [string]$v.Internal -ceq [string]$d.OldInternal -and [string]$v.External -ceq [string]$d.OldExternal -and [string]$v.Audience -eq [string]$d.OldAudience}
    }
    return $false
}
function Invoke-UndoEntry {
    # Reverses ONE journal entry and returns a line describing what was restored; throws on failure.
    # Every step that calls $ctx.Record needs a matching case here.
    param($Entry, $Run, $AdUser, [switch]$ReviewedCloud)
    $d    = $Entry.Data
    $mail = if ($Run.Mail) { $Run.Mail } else { $Run.UserPrincipalName }
    $upn  = $Run.UserPrincipalName
    if(($Entry.Step -eq 'OneDriveAccess') -or ($Entry.Step -eq 'GrantMbxAccess' -and (-not $ReviewedCloud -or -not $d.BaselineAbsent))){throw 'Automatic permission removal is disabled: legacy baselines may be unknown and a later regrant cannot be distinguished. Review the current permission and audit history before manual removal.'}
    $evidence=@($Run.Steps|Where-Object {$_.Id -eq $Entry.Step -and $_.Evidence})|Select-Object -Last 1
    if(-not $evidence -and $Entry.Step -ne 'RemoveDistributionLists'){throw 'No verified post-change snapshot exists for this entry. Restore it manually after reviewing current state; automatic overwrite was refused.'}
    $undoCtx=@{User=(Get-ADUser -Identity $AdUser -Properties $Script:UserProps -Server $Script:DC @Script:AdCredParams -ErrorAction Stop);Mail=$mail;Upn=$upn;Mgr=[string]$d.Manager;CloudUserId=$Run.CloudUserId}
    if($Entry.Step -in @('ConvertShared','ForwardMail','AutoReply','DisableProtocols','RemoveDistributionLists','GrantMbxAccess','HideGAL_AD')){
        Connect-EXOIfNeeded
        if(-not $Run.ExchangeRecipientGuid){throw 'Recorded immutable Exchange identity is missing; automatic restore refused.'}
        $undoCtx.Mail=[string]$Run.ExchangeRecipientGuid;$mail=$undoCtx.Mail
    }
    if(Test-UndoAlreadyRestored $Entry $undoCtx){return 'Already restored to the saved baseline; no change needed.'}
    $expected=if($Script:UndoEvidence.ContainsKey($Entry.Step)){$Script:UndoEvidence[$Entry.Step]}else{$evidence.Evidence}
    if($Entry.Step -ne 'RemoveDistributionLists' -and (Get-OffboardHash (Get-OffboardStepEvidence $undoCtx $Entry.Step)) -ne (Get-OffboardHash $expected)){throw 'The setting changed after offboarding. Automatic undo refused to overwrite the later change.'}
    switch ($Entry.Step) {
        'DisableAD' {
            Enable-ADAccount -Identity $AdUser -Server $Script:DC @Script:AdCredParams
            return "AD account re-enabled."
        }
        'StampDescription' {
            if ($d.OldDescription) {
                Set-ADUser -Identity $AdUser -Server $Script:DC -Description $d.OldDescription @Script:AdCredParams
                return "AD Description restored to: $($d.OldDescription)"
            }
            Set-ADUser -Identity $AdUser -Server $Script:DC -Clear description @Script:AdCredParams
            return "AD Description cleared (it was empty before)."
        }
        'HideGAL_AD' {
            if($d.Authority -eq 'Cloud' -or [string]$d.NotUndoable -like 'Cloud GAL hiding was set.*'){
                if(-not $ReviewedCloud -and $null -eq $d.OldValue){throw 'Cloud address-list baseline requires reviewed restore.'}
                $oldHidden=if($null -ne $d.OldValue){[bool]$d.OldValue}else{$false}
                Set-Mailbox -Identity $mail -HiddenFromAddressListsEnabled $oldHidden -ErrorAction Stop
                if([bool](Get-Mailbox -Identity $mail -ErrorAction Stop).HiddenFromAddressListsEnabled -ne $oldHidden){throw 'Address-list restoration is not yet verified.'}
                return 'Cloud address-list visibility restored.'
            }
            if ($null -eq $d.OldValue) { Set-ADUser -Identity $AdUser -Server $Script:DC -Clear msExchHideFromAddressLists @Script:AdCredParams }
            else { Set-ADUser -Identity $AdUser -Server $Script:DC -Replace @{ msExchHideFromAddressLists = [bool]$d.OldValue } @Script:AdCredParams }
            return "Address book visibility (AD attribute) restored."
        }
        'RemoveDistributionLists' {
            if($d.AdSynced){
                $group=Get-ADGroup -Identity $d.AdGroupGuid -Properties member,GroupCategory -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                if([string]$group.GroupCategory -ne 'Distribution'){throw 'AD group is no longer a distribution group; restore refused.'}
                $user=Get-ADUser -Identity $AdUser -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                if(@($group.member) -notcontains $user.DistinguishedName){Add-ADGroupMember -Identity $group.ObjectGUID -Members $user.ObjectGUID -Server $Script:DC @Script:AdCredParams -ErrorAction Stop}
                $check=Get-ADGroup -Identity $group.ObjectGUID -Properties member -Server $Script:DC @Script:AdCredParams -ErrorAction Stop
                if(@($check.member) -notcontains $user.DistinguishedName){throw 'AD distribution restore was not verified.'}
                return "Restored AD distribution membership: $($d.GroupSmtp); cloud synchronization pending."
            }
            Connect-EXOIfNeeded
            $group=Get-DistributionGroup -Identity $d.GroupSmtp -ErrorAction Stop
            if($group.IsDirSynced -eq $true){throw 'Distribution list is now AD-synchronized; restore through AD.'}
            if($d.GroupGuid -and [string]$group.Guid -ne [string]$d.GroupGuid){throw 'Distribution list identity has changed; automatic restore refused.'}
            $recipientIdentity=if($mail){$mail}else{$d.RecipientDn}
            if([string]::IsNullOrWhiteSpace($recipientIdentity)){throw 'Recorded Exchange recipient identity is missing; restore refused.'}
            $recipient=Get-Recipient -Identity $recipientIdentity -ErrorAction Stop
            if(-not $recipient.DistinguishedName){throw 'Exchange recipient has no distinguished name.'}
            $escaped=([string]$recipient.DistinguishedName).Replace("'","''")
            $smtp=([string]$group.PrimarySmtpAddress).Replace("'","''")
            $filter="PrimarySmtpAddress -eq '$smtp' -and Members -eq '$escaped'"
            if(-not @(Get-DistributionGroup -Filter $filter -ErrorAction Stop).Count){
                Add-DistributionGroupMember -Identity $group.Identity -Member $recipient.DistinguishedName -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop
            }
            if(-not @(Get-DistributionGroup -Filter $filter -ErrorAction Stop).Count){throw 'Membership restore was not verified; check Exchange before retrying.'}
            return "Restored distribution membership: $($d.GroupSmtp)."
        }
        'RemoveGroups' {
            $groups = @($d.Groups); $failed = @()
            foreach ($g in $groups) {
                try { Add-ADGroupMember -Identity $g -Members $AdUser -Server $Script:DC @Script:AdCredParams -ErrorAction Stop }
                catch { $failed += "$g ($($_.Exception.Message))" }
            }
            if ($failed) { throw "Re-added $($groups.Count - $failed.Count) of $($groups.Count) group(s). Failed: $($failed -join '; ')" }
            return "Re-added to $($groups.Count) group(s)."
        }
        'MoveOU' {
            Move-ADObject -Identity $AdUser -TargetPath $d.OriginalOU -Server $Script:DC @Script:AdCredParams
            return "Moved back to $($d.OriginalOU)."
        }
        'ConvertShared' {
            Connect-EXOIfNeeded
            if ($d.OldType) {
                if([string]$d.OldType -eq 'UserMailbox'){
                    Connect-GraphIfNeeded
                    if(-not $Run.CloudUserId){throw 'The immutable cloud user identity was not recorded; verify licensing manually.'}
                    $licenseDetails=@((Invoke-OffboardingGraph -Method GET -Uri "https://graph.microsoft.com/v1.0/users/$($Run.CloudUserId)/licenseDetails").value)
                    $exchangePlans=@($licenseDetails|ForEach-Object {$_.servicePlans}|Where-Object {$_.servicePlanName -like 'EXCHANGE_*' -and $_.provisioningStatus -eq 'Success'})
                    if(-not $exchangePlans.Count){throw 'An active Exchange license is required before restoring a user mailbox. Restore its license and retry.'}
                }
                Set-Mailbox -Identity $mail -Type (ConvertTo-MailboxTypeParam $d.OldType) -ErrorAction Stop
                if([string](Get-Mailbox -Identity $mail -ErrorAction Stop).RecipientTypeDetails -ne [string]$d.OldType){throw 'Mailbox type restore is not yet visible; retry verification.'}
                return "Mailbox converted back to $($d.OldType)."
            }
            Set-Mailbox -Identity $mail -HiddenFromAddressListsEnabled $false -ErrorAction Stop
            return "Mailbox shown in address lists again."
        }
        'ForwardMail' {
            Connect-EXOIfNeeded
            if ($d.OldForwardingAddress) {
                Set-Mailbox -Identity $mail -ForwardingAddress $d.OldForwardingAddress -DeliverToMailboxAndForward ([bool]$d.OldDeliverAndForward) -ErrorAction Stop
                return "Mail forwarding restored to $($d.OldForwardingAddress)."
            }
            Set-Mailbox -Identity $mail -ForwardingAddress $null -DeliverToMailboxAndForward $false -ErrorAction Stop
            return "Mail forwarding removed."
        }
        'AutoReply' {
            Connect-EXOIfNeeded
            Set-MailboxAutoReplyConfiguration -Identity $mail -AutoReplyState $d.OldState -InternalMessage $d.OldInternal `
                -ExternalMessage $d.OldExternal -ExternalAudience $d.OldAudience -ErrorAction Stop
            return "Auto-reply restored (state: $($d.OldState))."
        }
        'GrantMbxAccess' {
            Connect-EXOIfNeeded
            if ($d.Right -eq 'FullAccess') {
                Remove-MailboxPermission -Identity $mail -User $d.Manager -AccessRights FullAccess -InheritanceType All -Confirm:$false -ErrorAction Stop
            }
            else {
                Remove-RecipientPermission -Identity $mail -Trustee $d.Manager -AccessRights SendAs -Confirm:$false -ErrorAction Stop
            }
            $restored=Get-OffboardStepEvidence $undoCtx 'GrantMbxAccess'
            if(($d.Right -eq 'FullAccess' -and $restored.Full) -or ($d.Right -eq 'SendAs' -and $restored.SendAs)){throw 'Mailbox permission removal was not verified.'}
            return "Removed $($d.Right) for $($d.Manager)."
        }
        'DisableProtocols' {
            Connect-EXOIfNeeded
            Set-CASMailbox -Identity $mail -ActiveSyncEnabled ([bool]$d.ActiveSync) -OWAEnabled ([bool]$d.OWA) `
                -ImapEnabled ([bool]$d.Imap) -PopEnabled ([bool]$d.Pop) -ErrorAction Stop
            return "ActiveSync/OWA/IMAP/POP settings restored."
        }
        'OneDriveAccess' {
            Set-SiteCollectionAdminAccess -Site $d.Site -Upn $d.Manager -Enable $false
            return "Removed $($d.Manager)'s site-admin access to the OneDrive."
        }
        'RemoveLicenses' {
            Connect-GraphIfNeeded
            $add = @(@($d.SkuIds) | ForEach-Object { @{ SkuId = $_ } })
            Invoke-OffboardingGraph -Method POST -Uri "https://graph.microsoft.com/v1.0/users/$([Uri]::EscapeDataString($upn))/assignLicense" -Body @{addLicenses=@($add);removeLicenses=@()} | Out-Null
            return "License(s) re-assigned: $(@($d.SkuNames) -join ', ')."
        }
        default { throw "No undo action is defined for step '$($Entry.Step)'." }
    }
}

function Invoke-OffboardUndo {
    # Reverses every journaled change made to $User by REAL runs in the session record, newest
    # change first (so a second run's changes unwind back to the first run's state before the
    # first run's own changes are reversed). Writes the undo report to -ResultFile as it goes.
    param([string]$From, [string]$User)
    $Script:Session = [ordered]@{
        SchemaVersion  = 1
        Mode           = 'UndoReport'
        SamAccountName = $User
        StartedAt      = (Get-Date).ToString('o')
        CompletedAt    = $null
        Undone         = New-Object System.Collections.ArrayList
        Failed         = New-Object System.Collections.ArrayList
        NotUndoable    = New-Object System.Collections.ArrayList
    }
    Save-SessionFile
    $report = $Script:Session

    if (-not $User) { throw "-UndoUser is required with -UndoFrom." }
    if (-not (Test-Path $From)) { throw "Session record not found: $From" }
    $record = Get-Content -Path $From -Raw | ConvertFrom-Json
    $runs = @($record.Runs | Where-Object { -not $_.TestMode -and $_.SamAccountName -eq $User })
    $entryCount = @($runs | ForEach-Object { @($_.Journal) }).Count
    if (-not $runs -or $entryCount -eq 0) {
        Write-GuiLog "No real changes were recorded for $User in that session - nothing to undo."
        $report.CompletedAt = (Get-Date).ToString('o'); Save-SessionFile
        return
    }
    Write-GuiLog "Undoing $entryCount recorded change(s) for $User from $($runs.Count) run(s)..."

    Initialize-AD
    # Identify the account by GUID string, not by an ADUser object: undoing MoveOU changes its DN,
    # and a cached object would keep pointing at the old one for every later entry.
    $adUser = [string](Get-ADUser -Identity $runs[0].ObjectGuid -Server $Script:DC @Script:AdCredParams -ErrorAction Stop).ObjectGUID
    if(@($runs|Where-Object {[string]$_.ObjectGuid -ine $adUser}).Count){throw 'The undo history contains different AD identities. No automatic restore is allowed.'}
    $adSteps = 'DisableAD', 'StampDescription', 'HideGAL_AD', 'RemoveGroups', 'RemoveDistributionLists', 'MoveOU'
    $adTouched = $false

    $ErrorActionPreference = 'Stop'
    try {
        for ($r = $runs.Count - 1; $r -ge 0; $r--) {
            $run = $runs[$r]
            $Script:UndoEvidence=@{}
            $entries = @($run.Journal)
            for ($i = $entries.Count - 1; $i -ge 0; $i--) {
                $e = $entries[$i]
                $reviewedCloudEntry=$Script:ReviewedCloudRestore -and (($e.Step -eq 'ConvertShared' -and $e.Data.OldType) -or ($e.Step -eq 'HideGAL_AD' -and [string]$e.Data.NotUndoable -like 'Cloud GAL hiding was set.*') -or ($e.Step -eq 'GrantMbxAccess' -and $e.Data.BaselineAbsent))
                if ($e.Data.NotUndoable -and -not $reviewedCloudEntry) {
                    [void]$report.NotUndoable.Add("$($e.Step): $($e.Data.NotUndoable)")
                    Write-GuiLog "$($e.Step): can't be undone - $($e.Data.NotUndoable)" "WARN"
                    continue
                }
                try {
                    $msg = Invoke-UndoEntry -Entry $e -Run $run -AdUser $adUser -ReviewedCloud:([bool]$reviewedCloudEntry)
                    $snapshotCtx=@{User=(Get-ADUser -Identity $adUser -Server $Script:DC @Script:AdCredParams -ErrorAction Stop);Mail=$(if($run.ExchangeRecipientGuid){$run.ExchangeRecipientGuid}else{$run.Mail});Upn=$run.UserPrincipalName;Mgr=[string]$e.Data.Manager;CloudUserId=$run.CloudUserId}
                    if($e.Step -ne 'RemoveDistributionLists'){$Script:UndoEvidence[$e.Step]=Get-OffboardStepEvidence $snapshotCtx $e.Step}
                    [void]$report.Undone.Add("$($e.Step): $msg")
                    Write-GuiLog "$($e.Step): $msg"
                    if ($adSteps -contains $e.Step) { $adTouched = $true }
                }
                catch {
                    $err = Get-ErrorText $_
                    [void]$report.Failed.Add("$($e.Step): $err")
                    Write-GuiLog "$($e.Step) undo FAILED: $err" "ERROR"
                }
                Save-SessionFile
            }
        }
        if ($adTouched) {
            try { Invoke-DeltaSync; [void]$report.Undone.Add("DeltaSync: delta sync triggered so the cloud picks up the restored AD account."); Write-GuiLog "Delta sync triggered." }
            catch { [void]$report.Failed.Add("DeltaSync: $(Get-ErrorText $_)"); Write-GuiLog "Delta sync failed: $(Get-ErrorText $_)" "ERROR" }
        }
    }
    finally {
        $ErrorActionPreference = 'Continue'
        $report.CompletedAt = (Get-Date).ToString('o')
        Save-SessionFile
    }
}

if ($UndoFrom) {
    $undoForm = New-Object System.Windows.Forms.Form
    $undoForm.Text = "Inventory Manager - Undo ($UndoUser)"
    $undoForm.Size = New-Object System.Drawing.Size(760, 520)
    $undoForm.StartPosition = "CenterScreen"
    $undoForm.Font = New-Object System.Drawing.Font("Segoe UI", 9)

    $lblUndo = New-Object System.Windows.Forms.Label
    $lblUndo.Text = "Reversing the offboarding changes recorded for $UndoUser. Sign-in windows may appear for Exchange / Microsoft Graph / SharePoint."
    $lblUndo.Location = New-Object System.Drawing.Point(15, 12); $lblUndo.Size = New-Object System.Drawing.Size(715, 36)

    $Script:LogBox            = New-Object System.Windows.Forms.TextBox
    $Script:LogBox.Multiline  = $true
    $Script:LogBox.ScrollBars = "Vertical"
    $Script:LogBox.ReadOnly   = $true
    $Script:LogBox.Font       = New-Object System.Drawing.Font("Consolas", 9)
    $Script:LogBox.Location   = New-Object System.Drawing.Point(15, 52)
    $Script:LogBox.Size       = New-Object System.Drawing.Size(715, 370)
    $Script:LogBox.Anchor     = 'Top, Bottom, Left, Right'

    $btnUndoClose = New-Object System.Windows.Forms.Button
    $btnUndoClose.Text = "Close"; $btnUndoClose.Enabled = $false
    $btnUndoClose.Location = New-Object System.Drawing.Point(630, 432); $btnUndoClose.Size = New-Object System.Drawing.Size(100, 30)
    $btnUndoClose.Anchor = 'Bottom, Right'
    $btnUndoClose.Add_Click({ $undoForm.Close() })

    $undoForm.Controls.AddRange(@($lblUndo, $Script:LogBox, $btnUndoClose))
    $undoForm.Add_FormClosing({ if ($Script:Running) { $_.Cancel = $true } })
    $undoForm.Add_Shown({
        $Script:Running = $true
        if (-not (Test-Path $Script:LogPath)) { New-Item -Path $Script:LogPath -ItemType Directory -Force | Out-Null }
        $undoLog = Join-Path $Script:LogPath "Undo_$($UndoUser)_$(Get-Date -Format 'yyyyMMdd_HHmmss').log"
        try { Start-Transcript -Path $undoLog -Append | Out-Null; $Script:Transcripting = $true; Write-PreRunLogToTranscript } catch { }
        try {
            $Script:ReviewedCloudRestore=([System.Windows.Forms.MessageBox]::Show("Restore the recorded cloud mailbox changes for $UndoUser as well?`r`n`r`nThis restores the prior mailbox type (after license verification), restores address-list visibility, and removes only manager permissions recorded as absent before this offboarding. Current settings must still match the saved post-change evidence. Review any later access grants before choosing Yes.`r`n`r`nThe old password and revoked sessions cannot be restored. Exchange management authority still requires separate review.",'Review cloud mailbox restore','YesNo','Warning','Button2') -eq 'Yes')
            Invoke-OffboardUndo -From $UndoFrom -User $UndoUser
            $s = $Script:Session
            Write-GuiLog "=== UNDO FINISHED: $($s.Undone.Count) restored, $($s.Failed.Count) failed, $($s.NotUndoable.Count) can't be undone ==="
        }
        catch { Write-GuiLog "Undo stopped: $(Get-ErrorText $_)" "ERROR"; [void]$Script:Session.Failed.Add("Undo: $(Get-ErrorText $_)"); Save-SessionFile }
        finally {
            if ($Script:Transcripting) { try { Stop-Transcript | Out-Null } catch { } }
            $Script:Transcripting = $false
            $Script:Running = $false
            $btnUndoClose.Enabled = $true
        }
    })
    [void]$undoForm.ShowDialog()
    return
}
#endregion

#region ================= BUILD FORM =================
$form                 = New-Object System.Windows.Forms.Form
$form.Text            = "Inventory Manager — Offboarding"
$form.Size            = New-Object System.Drawing.Size(860, 1010)
$form.MinimumSize     = New-Object System.Drawing.Size(700, 600)
$form.StartPosition   = "CenterScreen"
$form.FormBorderStyle = "Sizable"
$form.MaximizeBox     = $true
$form.AutoScaleMode   = [System.Windows.Forms.AutoScaleMode]::Dpi
$form.AutoScroll      = $true
$font  = New-Object System.Drawing.Font("Segoe UI", 9)
$fontB = New-Object System.Drawing.Font("Segoe UI", 9, [System.Drawing.FontStyle]::Bold)
$form.Font = $font

# ---- Search group ----
$grpSearch          = New-Object System.Windows.Forms.GroupBox
$grpSearch.Text     = "1. Find the user (partial names OK - e.g. 'mike', 'smi', 'j.smith@')"
$grpSearch.Location = New-Object System.Drawing.Point(15, 10)
$grpSearch.Size     = New-Object System.Drawing.Size(775, 215)
$grpSearch.Anchor   = 'Top, Left, Right'

$txtSearch          = New-Object System.Windows.Forms.TextBox
$txtSearch.Location = New-Object System.Drawing.Point(15, 25)
$txtSearch.Size     = New-Object System.Drawing.Size(280, 24)

$btnSearch          = New-Object System.Windows.Forms.Button
$btnSearch.Text     = "Search AD"
$btnSearch.Location = New-Object System.Drawing.Point(305, 23)
$btnSearch.Size     = New-Object System.Drawing.Size(90, 27)

$btnLoad          = New-Object System.Windows.Forms.Button
$btnLoad.Text     = "Load Selected User"
$btnLoad.Location = New-Object System.Drawing.Point(405, 23)
$btnLoad.Size     = New-Object System.Drawing.Size(140, 27)
$btnLoad.Enabled  = $false

$lstResults               = New-Object System.Windows.Forms.ListView
$lstResults.View          = 'Details'
$lstResults.FullRowSelect = $true
$lstResults.MultiSelect   = $false
$lstResults.Location      = New-Object System.Drawing.Point(15, 58)
$lstResults.Size          = New-Object System.Drawing.Size(745, 115)
$lstResults.Anchor        = 'Top, Left, Right'
[void]$lstResults.Columns.Add("Name", 170)
[void]$lstResults.Columns.Add("Username", 110)
[void]$lstResults.Columns.Add("Email", 220)
[void]$lstResults.Columns.Add("Enabled", 60)
[void]$lstResults.Columns.Add("OU", 175)

$lblSelected           = New-Object System.Windows.Forms.Label
$lblSelected.Text      = "No user selected. Search, then double-click a result to load it."
$lblSelected.Location  = New-Object System.Drawing.Point(15, 180)
$lblSelected.Size      = New-Object System.Drawing.Size(745, 25)
$lblSelected.ForeColor = [System.Drawing.Color]::DimGray

$grpSearch.Controls.AddRange(@($txtSearch, $btnSearch, $btnLoad, $lstResults, $lblSelected))

# ---- Tabs of steps (auto-built from registry) ----
$tabs          = New-Object System.Windows.Forms.TabControl
$tabs.Location = New-Object System.Drawing.Point(15, 235)
$tabs.Size     = New-Object System.Drawing.Size(775, 330)
$tabs.Anchor   = 'Top, Left, Right'

$Script:StepCheckboxes = @{}
foreach ($tabName in ($Script:Steps.Tab | Select-Object -Unique)) {
    $page = New-Object System.Windows.Forms.TabPage
    $page.Text = $tabName
    $page.AutoScroll = $true
    $y = 15
    foreach ($step in ($Script:Steps | Where-Object { $_.Tab -eq $tabName })) {
        $chk = New-Object System.Windows.Forms.CheckBox
        $chk.Text     = $step.Text + $(if ($step.NeedsMgr) { "  [needs manager]" } else { "" })
        $chk.Location = New-Object System.Drawing.Point(15, $y)
        $chk.AutoSize = $true
        $chk.Checked  = [bool]$step.Default
        if($step.Id -in @('ArchiveOneDrive','OneDriveAccess')){$chk.Checked=$false;$chk.Enabled=$false}
        $page.Controls.Add($chk)
        $Script:StepCheckboxes[$step.Id] = $chk
        if ($step.Id -eq 'OneDriveAccess') {
            # Ticking this step by ANY route (preset, the box itself, a check-all button) checks that the person has a OneDrive.
            $chk.Add_CheckedChanged({ if ($this.Checked -and $Script:TargetUser -and -not $Script:OneDriveUpdating) { try { Update-OneDriveStepForUser } catch { Write-GuiLog "Could not check whether they have a OneDrive: $(Get-ErrorText $_)" 'WARN' } } })
        }
        $y += 26
    }
    # Extra controls that belong on specific tabs - placed below the last checkbox so
    # adding steps to the registry never overlaps them.
    if ($tabName -eq 'Active Directory') {
        $y += 12
        $lblOU = New-Object System.Windows.Forms.Label
        $lblOU.Text = "Disabled Users OU path:"
        $lblOU.Location = New-Object System.Drawing.Point(15, ($y + 3)); $lblOU.AutoSize = $true
        $Script:TxtOU = New-Object System.Windows.Forms.TextBox
        $Script:TxtOU.Location = New-Object System.Drawing.Point(160, $y)
        $Script:TxtOU.Size = New-Object System.Drawing.Size(560, 24)
        $Script:TxtOU.Text = $Script:DefaultDisabledOU
        $page.Controls.AddRange(@($lblOU, $Script:TxtOU))
    }
    if($tabName -eq 'Cloud'){
        $Script:ClearArchivedOneDrive=New-Object Windows.Forms.CheckBox
        $Script:ClearArchivedOneDrive.Text='Original OneDrive files are always kept; automatic clearing is disabled'
        $Script:ClearArchivedOneDrive.AutoSize=$true
        $Script:ClearArchivedOneDrive.Location=New-Object Drawing.Point(15,($y+12))
        $Script:ClearArchivedOneDrive.Checked=$false
        $Script:ClearArchivedOneDrive.Enabled=$false
        $page.Controls.Add($Script:ClearArchivedOneDrive)
    }
    $tabs.TabPages.Add($page)
}

# Independent cloud discovery/removal window: never locks the offboarding workflow.
$cloudPage=New-Object System.Windows.Forms.TabPage
$cloudPage.Text='Teams / SharePoint queue'
$cloudHelp=New-Object System.Windows.Forms.Label
$cloudHelp.Text='Queue Teams/M365 and tenant SharePoint discovery for the loaded user. Continue offboarding while it runs in a separate window. Results are saved; selected cloud access can be removed there. AD security groups are excluded from that window. The separate AD group-removal step still follows your offboarding selections.'
$cloudHelp.SetBounds(15,15,720,85)
$btnCloudQueue=New-Object System.Windows.Forms.Button
$btnCloudQueue.Text='Queue cloud discovery'
$btnCloudQueue.SetBounds(15,110,200,32)
$cloudPage.Controls.AddRange(@($cloudHelp,$btnCloudQueue))
# Teams/SharePoint queue is not exposed in the offboarding window.
$btnCloudQueue.Add_Click({
    if(-not $Script:TargetUser -or -not $Script:TargetUser.UserPrincipalName){Write-GuiLog 'Load a user with a UPN before queuing cloud discovery.' 'WARN';return}
    try {
        $path=Join-Path $PSScriptRoot 'CloudAccessQueue.ps1'
        $sig=Get-AuthenticodeSignature -LiteralPath $path
        if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Cloud queue script signature is invalid. Install the current Inventory Manager update.'}
        $upn=[string]$Script:TargetUser.UserPrincipalName
        $folder=Join-Path $Script:AccessReportPath 'CloudAccess'
        $command="& '"+$path.Replace("'","''")+"' -UserPrincipalName '"+$upn.Replace("'","''")+"' -AdminUrl '"+$Script:SPOAdminUrl.Replace("'","''")+"' -ReportDirectory '"+$folder.Replace("'","''")+"'"
        $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
        [void](Start-OperatorProcess "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" @('-NoProfile','-STA','-ExecutionPolicy','AllSigned','-EncodedCommand',$encoded))
        Write-GuiLog "Cloud discovery queued for $upn. Continue offboarding; the separate cloud access window will notify you when results are ready. Reports: $folder"
    } catch {Write-GuiLog "Could not queue cloud discovery: $($_.Exception.Message)" 'ERROR'}
})
# ---- "What they have access to" tab (read-only report, not a step) ----
$pageAccess = New-Object System.Windows.Forms.TabPage
$pageAccess.Text = "What they have access to"
$Script:LblAccess = New-Object System.Windows.Forms.Label
$Script:LblAccess.Location = New-Object System.Drawing.Point(10, 6)
$Script:LblAccess.Size = New-Object System.Drawing.Size(745, 34)
$Script:LblAccess.Text = "Read-only - changes nothing. Load a user, then Check Access to list their Teams, cloud groups and mailbox access, including what the AD steps DON'T remove."
$btnAccess = New-Object System.Windows.Forms.Button
$btnAccess.Text = "Check Access"
$btnAccess.Location = New-Object System.Drawing.Point(10, 44)
$btnAccess.Size = New-Object System.Drawing.Size(120, 27)
$btnAccess.Enabled = $false; if ($btnAccessRefresh) { $btnAccessRefresh.Enabled = $false }
$chkAccessMbx = New-Object System.Windows.Forms.CheckBox
$chkAccessMbx.Text = "Include mailbox access"
$chkAccessMbx.Location = New-Object System.Drawing.Point(140, 48)
$chkAccessMbx.AutoSize = $true
$chkAccessMbx.Checked = $true
$btnAccessFolder = New-Object System.Windows.Forms.Button
$btnAccessFolder.Text = "Open CSV Folder"
$btnAccessFolder.Location = New-Object System.Drawing.Point(635, 44)
$btnAccessFolder.Size = New-Object System.Drawing.Size(120, 27)
$Script:LstAccess = New-Object System.Windows.Forms.ListView
$Script:LstAccess.View = 'Details'
$Script:LstAccess.FullRowSelect = $true
$Script:LstAccess.Location = New-Object System.Drawing.Point(10, 78)
$Script:LstAccess.Size = New-Object System.Drawing.Size(745, 220)
foreach ($c in @(@("Category", 125), @("Name", 190), @("Type", 125), @("Permission", 90), @("Granted", 150), @("Email", 170), @("Note", 260))) {
    [void]$Script:LstAccess.Columns.Add($c[0], $c[1])
}
$btnAccessRefresh = New-Object System.Windows.Forms.Button
$btnAccessRefresh.Text = "Scan all mailboxes"
$btnAccessRefresh.Location = New-Object System.Drawing.Point(310, 44)
$btnAccessRefresh.Size = New-Object System.Drawing.Size(155, 27)
$btnAccessRefresh.Enabled = $false
$pageAccess.Controls.Add($btnAccessRefresh)
$btnAccessExport = New-Object System.Windows.Forms.Button
$btnAccessExport.Text = 'Export CSV'
$btnAccessExport.Location = New-Object System.Drawing.Point(480, 44)
$btnAccessExport.Size = New-Object System.Drawing.Size(140, 27)
$pageAccess.Controls.Add($btnAccessExport)
$pageAccess.Controls.AddRange(@($Script:LblAccess, $btnAccess, $chkAccessMbx, $btnAccessFolder, $Script:LstAccess))
# Access discovery is available separately to authorized operators; this tab is not exposed here.

# ---- Options row: preset, manager, ticket, test mode ----
$lblPreset          = New-Object System.Windows.Forms.Label
$lblPreset.Text     = "Preset:"
$lblPreset.Location = New-Object System.Drawing.Point(15, 578); $lblPreset.AutoSize = $true

$cboPreset               = New-Object System.Windows.Forms.ComboBox
$cboPreset.DropDownStyle = 'DropDownList'
$cboPreset.Location      = New-Object System.Drawing.Point(65, 575)
$cboPreset.Size          = New-Object System.Drawing.Size(170, 24)
$Script:Presets.Keys | ForEach-Object { [void]$cboPreset.Items.Add($_) }

$lblMgr          = New-Object System.Windows.Forms.Label
$lblMgr.Text     = "Manager UPN/email:"
$lblMgr.Location = New-Object System.Drawing.Point(255, 578); $lblMgr.AutoSize = $true

$txtMgr          = New-Object System.Windows.Forms.TextBox
$txtMgr.Location = New-Object System.Drawing.Point(380, 575)
$txtMgr.Size     = New-Object System.Drawing.Size(220, 24)

$lblTicket          = New-Object System.Windows.Forms.Label
$lblTicket.Text     = "Ticket #:"
$lblTicket.Location = New-Object System.Drawing.Point(615, 578); $lblTicket.AutoSize = $true

$txtTicket          = New-Object System.Windows.Forms.TextBox
$txtTicket.Text = $PrefillTicket
$txtTicket.Location = New-Object System.Drawing.Point(672, 575)
$txtTicket.Size     = New-Object System.Drawing.Size(115, 24)

$chkCreateTicket = New-Object System.Windows.Forms.CheckBox
$chkCreateTicket.Text = 'Create ticket'
$chkCreateTicket.Location = New-Object System.Drawing.Point(660, 612)
$chkCreateTicket.Anchor = 'Top, Right'
$chkCreateTicket.AutoSize = $true
$chkSkipTicket = New-Object System.Windows.Forms.CheckBox
$chkSkipTicket.Text = 'Skip ticket'
$chkSkipTicket.AutoSize = $true
$chkSkipTicket.Visible = Test-OwnerTicketBypass
$chkSkipTicket.Margin = New-Object System.Windows.Forms.Padding(10, 6, 0, 0)
$Script:TicketBypassReference = $null
$chkCreateTicket.Add_CheckedChanged({ if($chkCreateTicket.Checked){$chkSkipTicket.Checked=$false};$txtTicket.Enabled = $chkCreateTicket.Enabled -and -not $chkCreateTicket.Checked -and -not $chkSkipTicket.Checked })
$chkSkipTicket.Add_CheckedChanged({ if($chkSkipTicket.Checked){$chkCreateTicket.Checked=$false};$txtTicket.Enabled = $chkSkipTicket.Enabled -and -not $chkCreateTicket.Checked -and -not $chkSkipTicket.Checked })
$Script:NewTicketReference = $null
if($PrefillTicket -match '\ANEW-[A-Fa-f0-9]{32}\z'){$Script:NewTicketReference=$PrefillTicket;$txtTicket.Text='';$chkCreateTicket.Checked=$true}
if($PrefillTicket -match '\ABYPASS-[A-Fa-f0-9]{32}\z'){
    if(-not (Test-OwnerTicketBypass)){throw 'Only the authenticated suexampleowner SU account can use Skip ticket.'}
    $Script:TicketBypassReference=$PrefillTicket;$txtTicket.Text='';$chkSkipTicket.Checked=$true
}
$chkTestMode           = New-Object System.Windows.Forms.CheckBox
$chkTestMode.Text      = "TEST MODE - log what would happen, change nothing"
$chkTestMode.Location  = New-Object System.Drawing.Point(15, 610)
$chkTestMode.AutoSize  = $true
$chkTestMode.ForeColor = [System.Drawing.Color]::FromArgb(230, 81, 0)
$chkTestMode.Font      = $fontB
$chkTestMode.Checked   = $true   # default ON: staff must consciously turn it off

$btnRun           = New-Object System.Windows.Forms.Button
$btnRun.Text      = "Run"
$btnRun.Location  = New-Object System.Drawing.Point(400, 605)
$btnRun.Size      = New-Object System.Drawing.Size(140, 32)
$btnRun.Font      = $fontB
$btnRun.BackColor = [System.Drawing.Color]::FromArgb(198, 40, 40)
$btnRun.ForeColor = [System.Drawing.Color]::White
$btnRun.Enabled   = $false
$btnRun.Anchor    = 'Top, Right'

$btnClose          = New-Object System.Windows.Forms.Button
$btnClose.Text     = "Close"
$btnClose.Location = New-Object System.Drawing.Point(550, 605)
$btnClose.Size     = New-Object System.Drawing.Size(100, 32)
$btnClose.Anchor   = 'Top, Right'

$btnCred          = New-Object System.Windows.Forms.Button
$btnCred.Text     = "Saved Credential..."
$btnCred.Location = New-Object System.Drawing.Point(15, 640)
$btnCred.Size     = New-Object System.Drawing.Size(150, 26)
$btnCred.Anchor   = 'Top, Left'

# ---- Log ----
$Script:LogBox            = New-Object System.Windows.Forms.TextBox
$Script:LogBox.Multiline  = $true
$Script:LogBox.ScrollBars = "Vertical"
$Script:LogBox.ReadOnly   = $true
$Script:LogBox.Font       = New-Object System.Drawing.Font("Consolas", 9)
$Script:LogBox.Location   = New-Object System.Drawing.Point(15, 675)
$Script:LogBox.Size       = New-Object System.Drawing.Size(775, 220)
$Script:LogBox.Anchor     = 'Top, Bottom, Left, Right'

# Keep the three actions together; size the row from the actual checkbox/font width.
$actionRow = New-Object System.Windows.Forms.FlowLayoutPanel
$actionRow.AutoSize = $true
$actionRow.AutoSizeMode = 'GrowAndShrink'
$actionRow.WrapContents = $false
$actionRow.Margin = New-Object System.Windows.Forms.Padding(0)
$actionRow.Padding = New-Object System.Windows.Forms.Padding(0)
$btnRun.Margin = New-Object System.Windows.Forms.Padding(0, 0, 10, 0)
$btnClose.Margin = New-Object System.Windows.Forms.Padding(0, 0, 10, 0)
$chkCreateTicket.Margin = New-Object System.Windows.Forms.Padding(0, 6, 0, 0)
$actionRow.Controls.AddRange(@($btnRun, $btnClose, $chkCreateTicket, $chkSkipTicket))
$form.Controls.AddRange(@($grpSearch, $tabs, $lblPreset, $cboPreset, $lblMgr, $txtMgr, $lblTicket, $txtTicket, $chkTestMode, $actionRow, $btnCred, $Script:LogBox))
$positionActionRow = {
    $rowWidth = $actionRow.PreferredSize.Width
    $left = [Math]::Max($chkTestMode.Right + 12, $form.ClientSize.Width - 54 - $rowWidth)
    $actionRow.Location = New-Object System.Drawing.Point($left, 605)
}
$form.Add_Shown($positionActionRow)
$form.Add_ClientSizeChanged($positionActionRow)

# Everything the operator could change mid-run (DoEvents keeps the UI live while steps run).
$Script:RunLockedControls = @($grpSearch, $tabs, $cboPreset, $txtMgr, $txtTicket, $chkCreateTicket, $chkSkipTicket, $chkTestMode, $btnRun, $btnClose, $btnCred)
#endregion

#region ================= SEARCH / SELECT HANDLERS =================
$btnSearch.Add_Click({
    $lstResults.Items.Clear()
    $Script:TargetUser = $null
    $btnRun.Enabled = $false
    $btnAccess.Enabled = $false; if ($btnAccessRefresh) { $btnAccessRefresh.Enabled = $false }
    $Script:LstAccess.Items.Clear()
    $term = $txtSearch.Text.Trim()
    if ($term.Length -lt 2) {
        [System.Windows.Forms.MessageBox]::Show("Type at least 2 characters to search.", "Search", 'OK', 'Warning') | Out-Null
        return
    }
    try {
        Initialize-AD
        # Escape LDAP special chars in the term
        $safe = $term -replace '\\', '\5c' -replace '\*', '\2a' -replace '\(', '\28' -replace '\)', '\29'
        # ANR (ambiguous name resolution) covers first/last/display/sam prefix matching;
        # the OR-filter adds substring matching on name, sam, and mail.
        $ldap = "(&(objectCategory=person)(objectClass=user)(|(anr=$safe)(cn=*$safe*)(sAMAccountName=*$safe*)(mail=*$safe*)))"
        $all = @(Get-ADUser -LDAPFilter $ldap -Server $Script:DC -Properties mail, Enabled, DistinguishedName, DisplayName @Script:AdCredParams)
        if (-not $all) {
            $lblSelected.Text = "No matches for '$term'. Try fewer letters or a different fragment."
            $lblSelected.ForeColor = [System.Drawing.Color]::Firebrick
            return
        }
        $found = $all | Sort-Object Name | Select-Object -First $Script:MaxSearchResults
        foreach ($f in $found) {
            $ou = ($f.DistinguishedName -split ',', 2)[1]
            $item = New-Object System.Windows.Forms.ListViewItem($f.Name)
            [void]$item.SubItems.Add($f.SamAccountName)
            [void]$item.SubItems.Add([string]$f.mail)
            [void]$item.SubItems.Add($(if ($f.Enabled) { "Yes" } else { "No" }))
            [void]$item.SubItems.Add($ou)
            $item.Tag = $f.SamAccountName
            if (-not $f.Enabled) { $item.ForeColor = [System.Drawing.Color]::Gray }
            [void]$lstResults.Items.Add($item)
        }
        $shown = @($found).Count
        $lblSelected.Text = if ($all.Count -gt $shown) {
            "Showing the first $shown of $($all.Count) matches - type more to narrow it down. Double-click the right one to load it."
        } else { "$shown match(es) shown. Double-click the right one to load it." }
        $lblSelected.ForeColor = [System.Drawing.Color]::DimGray
        Write-GuiLog "Search '$term' returned $($all.Count) result(s)."
    }
    catch {
        $lblSelected.Text = "Search failed: $($_.Exception.Message)"
        $lblSelected.ForeColor = [System.Drawing.Color]::Firebrick
    }
})

# Enter key in the search box triggers search
$txtSearch.Add_KeyDown({ if ($_.KeyCode -eq 'Enter') { $btnSearch.PerformClick(); $_.SuppressKeyPress = $true } })

$lstResults.Add_DoubleClick({
    if ($lstResults.SelectedItems.Count -eq 0) { return }
    Load-SelectedUser
})

# Single-click a row enables the Load button
$lstResults.Add_SelectedIndexChanged({
    $btnLoad.Enabled = ($lstResults.SelectedItems.Count -gt 0)
})

$btnLoad.Add_Click({ Load-SelectedUser })

function Show-LoadedUser {
    param($u)
    $status = if ($u.Enabled) { "ENABLED" } else { "already disabled" }
    $lblSelected.Text = "LOADED: $($u.Name) ($($u.SamAccountName))  |  $($u.mail)  |  $status  |  Groups: $($u.MemberOf.Count)"
    $lblSelected.ForeColor = [System.Drawing.Color]::FromArgb(27, 94, 32)
}

# ---- "Grant manager access to OneDrive" is only ticked for someone who HAS a OneDrive (Maintainer, 2026-10-30) ----
# A person with no OneDrive can never satisfy that step, and a selected-but-unverified OneDrive step also blocks license removal,
# so the Full offboard preset used to end with two errors for them. Once a person is loaded and the step is about to be ticked,
# ask Graph whether they have a OneDrive: found (or "found but access denied") = keep it ticked; "not provisioned" = untick and turn
# it off for this person; anything else = leave it unticked and say so (you can still tick it yourself). Nothing is looked up -
# and no sign-in is triggered - while the step is unticked.
$Script:OneDriveCheck = @{ Sam = ''; State = 'Unchecked' }   # Unchecked | Has | None | Unknown, for the loaded person only
function Get-UserOneDriveState([string]$Upn) {
    if ([string]::IsNullOrWhiteSpace($Upn)) { return 'Unknown' }
    try {
        $null = Invoke-OffboardingGraph -Uri ("https://graph.microsoft.com/v1.0/users/{0}/drive?`$select=id" -f [Uri]::EscapeDataString($Upn))
        return 'Has'
    } catch {
        $text = Get-ErrorText $_
        if ($text -match 'Graph HTTP 404' -or $text -match "mysite not found") { return 'None' }          # the person has no OneDrive provisioned
        if ($text -match 'Graph HTTP 403' -or $text -match 'accessDenied') { return 'Has' }              # it exists; this account just can't read it
        return 'Unknown'
    }
}
$Script:OneDriveUpdating = $false
function Update-OneDriveStepForUser {
    $chk = $Script:StepCheckboxes['OneDriveAccess']
    if($chk){$chk.Checked=$false;$chk.Enabled=$false}
    return # Temporarily disabled: no lookup, sign-in, or automatic selection.
    if (-not $chk -or -not $Script:TargetUser -or $Script:OneDriveUpdating) { return }
    $Script:OneDriveUpdating = $true
    try { Update-OneDriveStepForUserCore $chk } finally { $Script:OneDriveUpdating = $false }
}
function Update-OneDriveStepForUserCore($chk) {
    $sam = [string]$Script:TargetUser.SamAccountName
    if ($Script:OneDriveCheck.Sam -ne $sam) { $Script:OneDriveCheck = @{ Sam = $sam; State = 'Unchecked' }; $chk.Enabled = $true }   # a new person: forget the last answer
    if ($Script:OneDriveCheck.State -eq 'Unchecked') {
        if (-not $chk.Checked) { return }                                                                  # nothing asks for OneDrive access: no lookup, no sign-in
        $upn = if ($Script:TargetUser.UserPrincipalName) { [string]$Script:TargetUser.UserPrincipalName } else { [string]$Script:TargetUser.mail }
        Write-GuiLog "Checking whether $sam has a OneDrive before leaving 'Grant manager access to OneDrive' ticked..."
        $Script:OneDriveCheck.State = Get-UserOneDriveState $upn
    }
    switch ($Script:OneDriveCheck.State) {
        'None'    { $chk.Checked = $false; $chk.Enabled = $false; Write-GuiLog "$sam has no OneDrive, so 'Grant manager access to OneDrive' was unticked and turned off for this person." }
        'Unknown' { $chk.Checked = $false; Write-GuiLog "Could not confirm that $sam has a OneDrive, so 'Grant manager access to OneDrive' was left unticked. Tick it yourself if they do." 'WARN' }
        default   { }
    }
}

function Load-SelectedUser {
    param([string]$Identity)
    if (-not $Identity -and $lstResults.SelectedItems.Count -eq 0) {
        [System.Windows.Forms.MessageBox]::Show("Select a user from the list first.", "Load user", 'OK', 'Warning') | Out-Null
        return
    }
    $sam = if($Identity){$Identity}else{$lstResults.SelectedItems[0].Tag}
    $Script:TargetUser=$null
    $btnRun.Enabled=$false
    $btnAccess.Enabled=$false
    $btnAccessRefresh.Enabled=$false
    try {
        Initialize-AD
        $u = Get-ADUser -Identity $sam -Server $Script:DC -Properties $Script:UserProps @Script:AdCredParams -ErrorAction Stop
        if(-not $u -or ($Identity -and $u.SamAccountName -ine $Identity)){throw 'The passed username did not resolve to the exact AD account.'}
        if($ExpectedSid -and [string]$u.SID -ne $ExpectedSid){throw 'The AD account identity differs from the employee passed by Inventory Manager. Reopen offboarding from the correct person.'}
        $Script:TargetUser = $u
        Show-LoadedUser $u
        # Reset on every loaded user so the previous recipient cannot carry over.
        $txtMgr.Clear()
        if ($u.manager) {
            try {
                $manager = Get-ADUser -Identity $u.manager -Server $Script:DC -Properties mail, UserPrincipalName @Script:AdCredParams -ErrorAction Stop
                $txtMgr.Text = if ($manager.UserPrincipalName) { [string]$manager.UserPrincipalName } else { [string]$manager.mail }
                if ($txtMgr.Text) { Write-GuiLog "Manager loaded from AD: $($txtMgr.Text). You can change this recipient before running." }
                else { Write-GuiLog "AD manager has no UPN/email. Enter a recipient if needed." "WARN" }
            } catch { Write-GuiLog "Could not read the AD manager. Enter the recipient manually: $($_.Exception.Message)" "WARN" }
        } else { Write-GuiLog "No manager is set in AD. Enter a recipient if needed." "WARN" }
        $btnRun.Enabled = $true
        $Script:LstAccess.Items.Clear()
        $btnAccess.Enabled = $true; $btnAccessRefresh.Enabled = $true
        $Script:LblAccess.Text = "Click Check Access to list what $($u.Name) has access to (read-only)."
        Write-GuiLog "Loaded user $($u.SamAccountName) ($($u.mail))."
        try { Update-OneDriveStepForUser } catch { Write-GuiLog "Could not check whether they have a OneDrive: $(Get-ErrorText $_)" 'WARN' }
    }
    catch {
        $lblSelected.Text = "Load failed: $($_.Exception.Message)"
        $lblSelected.ForeColor = [System.Drawing.Color]::Firebrick
    }
}

# A timer only paints immutable snapshots; all authentication, network calls and cache IO run
# in a separate MTA runspace. No Exchange/Graph call executes on the form thread.
$Script:AccessJob=$null
$Script:AccessSession=$null
$Script:AccessTimer=New-Object System.Windows.Forms.Timer
$Script:AccessTimer.Interval=250
function Start-BackgroundAccess([bool]$Refresh) {
    if($Script:AccessRunning -or -not $Script:TargetUser){return}
    $viewer=Join-Path $PSScriptRoot 'UserAccessViewer-GUI.ps1'
    try {
        $signature=Get-AuthenticodeSignature -LiteralPath $viewer
        if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9') {throw 'The signed access scanner is missing or its signature is invalid. Reinstall the Inventory Manager update.'}
        $state=[hashtable]::Synchronized(@{Cancel=$false;Done=$false;Rows=@();Revision=0;Status='Starting read-only access check...'})
        if(-not $Script:AccessSession){$Script:AccessSession=[runspacefactory]::CreateRunspace();$Script:AccessSession.ApartmentState='MTA';$Script:AccessSession.ThreadOptions='ReuseThread';$Script:AccessSession.Open()}
        $rs=$Script:AccessSession
        $ps=[powershell]::Create();$ps.Runspace=$rs
        [void]$ps.AddScript('param($Path,$Target,$Bridge,$Mailboxes,$Refresh,$ExportDirectory) if(-not (Get-Command Invoke-OffboardingAccessWorker -ErrorAction SilentlyContinue)){. $Path -LibraryOnly}; Invoke-OffboardingAccessWorker $Target $Bridge $Mailboxes $Refresh $ExportDirectory')
        $target=$Script:TargetUser | Select-Object SamAccountName,UserPrincipalName,mail,Name,DisplayName,MemberOf,@{n='SID';e={"$($_.SID)"}}
        [void]$ps.AddArgument($viewer).AddArgument($target).AddArgument($state).AddArgument([bool]$chkAccessMbx.Checked).AddArgument($Refresh).AddArgument($Script:AccessReportPath)
        $Script:AccessJob=[pscustomobject]@{Ps=$ps;Rs=$rs;State=$state;Handle=$ps.BeginInvoke();Revision=-1;StoppedAt=$null;Started=Get-Date}
        $Script:AccessRunning=$true;$Script:Running=$true
        $btnAccess.Text='Stop';$btnAccessRefresh.Enabled=$false
        foreach($c in @($grpSearch,$btnRun,$btnCred,$chkAccessMbx)){$c.Enabled=$false}
        $Script:AccessTimer.Start()
    } catch {Write-GuiLog "Could not start access check: $($_.Exception.Message)" 'ERROR';$Script:LblAccess.Text=$_.Exception.Message}
}
function Stop-BackgroundAccess {
    if($Script:AccessJob){$Script:AccessJob.State.Cancel=$true;if(-not $Script:AccessJob.StoppedAt){$Script:AccessJob.StoppedAt=Get-Date};$btnAccess.Text='Stopping...'}
}
$Script:AccessTimer.Add_Tick({
    $job=$Script:AccessJob;if(-not $job){return}
    $Script:LblAccess.Text=$job.State.Status
    if($job.Revision -ne $job.State.Revision) {
        $job.Revision=$job.State.Revision
        $Script:LstAccess.BeginUpdate()
        try {
            $Script:LstAccess.Items.Clear()
            foreach($r in @($job.State.Rows)) {
                $item=New-Object System.Windows.Forms.ListViewItem([string]$r.Category)
                foreach($v in @($r.Name,$r.Type,$r.Permission,$r.How,$r.Email,$r.Note)){[void]$item.SubItems.Add([string]$v)}
                if($r.Note -like '*NOT removed*' -or $r.Category -match 'incomplete|Not scanned'){$item.BackColor=[Drawing.Color]::LightYellow}
                [void]$Script:LstAccess.Items.Add($item)
            }
        } finally {$Script:LstAccess.EndUpdate()}
    }
    $abandon=$job.StoppedAt -and ((Get-Date)-$job.StoppedAt).TotalSeconds -gt 3
    if(((Get-Date)-$job.Started).TotalMinutes -gt 120){Stop-BackgroundAccess}
    if($job.Handle.IsCompleted -or $abandon) {
        if($job.Handle.IsCompleted) {
            try {[void]$job.Ps.EndInvoke($job.Handle)} catch {$Script:LblAccess.Text="Access check incomplete: $($_.Exception.Message). Results collected so far remain visible."}
            $job.Ps.Dispose()
        } else {
            try{[void]$job.Ps.BeginStop($null,$null);$job.Rs.CloseAsync()}catch{}
            $Script:AccessSession=$null
            $Script:LblAccess.Text='Stopped. Results retained on screen; the latest refresh is incomplete.'
        }
        $Script:AccessTimer.Stop();$Script:AccessJob=$null
        $Script:AccessRunning=$false;$Script:Running=$false;$btnAccess.Text='Check Access'
        foreach($c in @($grpSearch,$btnRun,$btnCred,$chkAccessMbx)){$c.Enabled=$true}
        $btnRun.Enabled=[bool]$Script:TargetUser;$btnAccessRefresh.Enabled=[bool]$Script:TargetUser
        Write-GuiLog $Script:LblAccess.Text
    }
})
$btnAccess.Add_Click({if($Script:AccessRunning){Stop-BackgroundAccess}else{Start-BackgroundAccess $false}})
$btnAccessRefresh.Add_Click({$chkAccessMbx.Checked=$true;Start-BackgroundAccess $true})
$form.Add_FormClosed({
    $Script:AccessTimer.Stop();$Script:AccessTimer.Dispose()
    if($Script:AccessSession){try{$Script:AccessSession.CloseAsync()}catch{}}
    if($Script:AccessJob){$Script:AccessJob.State.Cancel=$true;try{[void]$Script:AccessJob.Ps.BeginStop($null,$null);$Script:AccessJob.Rs.CloseAsync()}catch{}}
})

$btnAccessExport.Add_Click({
    if ($Script:LstAccess.Items.Count -eq 0) {
        Write-GuiLog 'No access results to export yet. Run Check Access first.' 'WARN'
        return
    }
    # Capture the displayed snapshot before the save dialog; the scan timer may keep running.
    $sam = [string]$Script:TargetUser.SamAccountName
    $upn = [string]$Script:TargetUser.UserPrincipalName
    $reportStatus = [string]$Script:LblAccess.Text
    if ($Script:AccessRunning) { $reportStatus = 'IN PROGRESS - partial snapshot. ' + $reportStatus }
    $exportedAt = (Get-Date).ToString('o')
    $snapshot = @(foreach ($item in $Script:LstAccess.Items) {
        [pscustomobject]@{
            User = $sam; UserPrincipalName = $upn
            Category = $item.SubItems[0].Text; Name = $item.SubItems[1].Text
            Type = $item.SubItems[2].Text; Permission = $item.SubItems[3].Text
            Granted = $item.SubItems[4].Text; Email = $item.SubItems[5].Text
            Note = $item.SubItems[6].Text; ReportStatus = $reportStatus; ExportedAt = $exportedAt
        }
    })
    $dialog = New-Object System.Windows.Forms.SaveFileDialog
    try {
        $dialog.Title = 'Export displayed access results'
        $dialog.Filter = 'CSV files (*.csv)|*.csv'
        $dialog.DefaultExt = 'csv'; $dialog.AddExtension = $true; $dialog.OverwritePrompt = $true
        $dialog.FileName = 'Access_' + ($sam -replace '[^a-zA-Z0-9_.-]', '_') + '_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.csv'
        if (Test-Path -LiteralPath $Script:AccessReportPath) { $dialog.InitialDirectory = $Script:AccessReportPath }
        if ($dialog.ShowDialog($form) -ne [System.Windows.Forms.DialogResult]::OK) { return }
        $snapshot | Export-Csv -LiteralPath $dialog.FileName -NoTypeInformation -Encoding UTF8 -ErrorAction Stop
        Write-GuiLog "Exported $($snapshot.Count) displayed access entries for $sam to $($dialog.FileName)"
    } catch { Write-GuiLog "Access CSV export failed: $($_.Exception.Message)" 'ERROR' }
    finally { $dialog.Dispose() }
})

$btnAccessFolder.Add_Click({
    if (-not (Test-Path -LiteralPath $Script:AccessReportPath)) { New-Item -Path $Script:AccessReportPath -ItemType Directory -Force | Out-Null }
    Show-OperatorFolder $Script:AccessReportPath
})

$cboPreset.Add_SelectedIndexChanged({
    $ids = $Script:Presets[$cboPreset.SelectedItem]
    foreach ($kv in $Script:StepCheckboxes.GetEnumerator()) { $kv.Value.Checked = ($kv.Key -notin @('ArchiveOneDrive','OneDriveAccess','EnableCloudManagement') -and $ids -contains $kv.Key) }
    Write-GuiLog "Preset applied: $($cboPreset.SelectedItem)"
    try { Update-OneDriveStepForUser } catch { Write-GuiLog "Could not check whether they have a OneDrive: $(Get-ErrorText $_)" 'WARN' }
})
#endregion

#region ================= RUN HANDLER =================
$Script:InteractiveOffboarding=$true
$btnRun.Add_Click({
    if (-not $Script:TargetUser) { return }
    if($LogDirectory -and $PrefillSearch -and $Script:TargetUser.SamAccountName -ine $PrefillSearch){
        [Windows.Forms.MessageBox]::Show('This session and its shared logs belong to '+$PrefillSearch+'. Open offboarding from the correct person in Inventory Manager.','Employee mismatch','OK','Warning')|Out-Null
        return
    }
    $dryRun = $chkTestMode.Checked
    $mgr = $txtMgr.Text.Trim()
    $ticket = ConvertTo-InventoryTicketReference $txtTicket.Text
    $txtTicket.Text = $ticket
    if($chkCreateTicket.Checked -or -not $ticket){if(-not $Script:NewTicketReference){$Script:NewTicketReference="NEW-"+[guid]::NewGuid().ToString("N")};$ticket=$Script:NewTicketReference}
    if($chkSkipTicket.Checked){
        if(-not (Test-OwnerTicketBypass)){[Windows.Forms.MessageBox]::Show('Only the authenticated suexampleowner account can skip a ticket.','Ticket required')|Out-Null;return}
        if(-not $Script:TicketBypassReference){$Script:TicketBypassReference='BYPASS-'+[guid]::NewGuid().ToString('N')}
        $ticket=$Script:TicketBypassReference
    }
    $ownerBypass=$ticket -cmatch '\ABYPASS-[A-Fa-f0-9]{32}\z'
    if($ticket -like 'BYPASS-*' -and (-not $ownerBypass -or -not (Test-OwnerTicketBypass))){[Windows.Forms.MessageBox]::Show('Skip ticket is restricted to the authenticated suexampleowner account.','Ticket required')|Out-Null;return}

    # Whatever ticked it, confirm the person has a OneDrive before the step list is built (a no-OneDrive person drops the step here).
    try { Update-OneDriveStepForUser } catch { Write-GuiLog "Could not check whether they have a OneDrive: $(Get-ErrorText $_)" 'WARN' }
    $selected = @($Script:Steps | Where-Object { $_.Id -notin @('ArchiveOneDrive','OneDriveAccess') -and $Script:StepCheckboxes[$_.Id].Checked })
    # Backups first; shared conversion precedes membership removal (which may remove group-based licenses).
    $executionOrder=@('ExportGroups','ExportMbxPerms','DisableAD','RandomPassword','RevokeSessions','StampDescription','EnableCloudManagement','HideGAL_AD','ConvertShared','ForwardMail','AutoReply','GrantMbxAccess','DisableProtocols','ArchiveOneDrive','OneDriveAccess','RemoveGroups','RemoveDistributionLists','MoveOU','DeltaSync','RemoveLicenses')
    $selected=@($selected | Sort-Object {$executionOrder.IndexOf($_.Id)})
    if (-not $selected) {
        [System.Windows.Forms.MessageBox]::Show("No actions selected.", "Offboarding", 'OK', 'Warning') | Out-Null
        return
    }
    if (($selected | Where-Object { $_.NeedsMgr }) -and -not $mgr) {
        [System.Windows.Forms.MessageBox]::Show("One or more selected actions need the Manager field filled in.", "Missing manager", 'OK', 'Warning') | Out-Null
        return
    }
    if (-not $dryRun -and (-not $ticket -or $ticket -notmatch '\A[A-Za-z0-9&/#-]{1,64}\z' -or (-not $ownerBypass -and $ticket -notmatch '[0-9]'))) {
        [System.Windows.Forms.MessageBox]::Show("Enter the ticket # or select Create ticket before a real (non-test) run.", "Missing ticket", 'OK', 'Warning') | Out-Null
        return
    }
    $ids = $selected.Id

    # Re-read the user so group lists / enabled state aren't stale from an earlier load or run.
    try {
        $expected=$Script:TargetUser
        $u = Get-ADUser -Identity $expected.ObjectGUID -Server $Script:DC -Properties $Script:UserProps @Script:AdCredParams -ErrorAction Stop
        if([string]$u.SID -ne [string]$expected.SID -or $u.SamAccountName -ine $expected.SamAccountName -or $u.UserPrincipalName -ine $expected.UserPrincipalName){throw 'Selected AD identity changed. Reload and review this person before running.'}
        if($ExpectedSid -and [string]$u.SID -ne $ExpectedSid){throw 'The AD account differs from the identity selected in Inventory Manager. Close this window and review the employee again.'}
        $Script:TargetUser = $u
        Show-LoadedUser $u
        # Keep the recipient the operator reviewed/edited. Auto-fill happens on Load, not during Run.
    }
    catch {
        [System.Windows.Forms.MessageBox]::Show("Couldn't re-read $($Script:TargetUser.SamAccountName) from AD: $($_.Exception.Message)", "Offboarding", 'OK', 'Error') | Out-Null
        return
    }
    try{Assert-OffboardingTarget $u}
    catch{
        $reason=Get-ErrorText $_
        Write-GuiLog "Account protection check stopped offboarding for $($u.SamAccountName) on $($Script:DC): $reason" 'ERROR'
        [Windows.Forms.MessageBox]::Show("Account protection check could not approve $($u.SamAccountName). No offboarding actions ran.`n`n$reason",'Offboarding account check','OK','Error')|Out-Null
        return
    }

    $modeLabel = if ($dryRun) { "TEST MODE - nothing will actually change.`n`n" } else { "" }
    $confirmText = $modeLabel + "Target:`n    $($u.Name)  ($($u.SamAccountName))`n`nActions (in this order):`n - " + (($selected.Text) -join "`n - ") + "`n`nProceed?"
    if($ids -contains 'ArchiveOneDrive'){$confirmText+="`n`nOneDrive originals: "+$(if($Script:ClearArchivedOneDrive.Checked){'CLEAR after archive verification (move).'}else{'KEEP (archive copy only).'})}
    if($mgr -and @($selected | Where-Object {$_.NeedsMgr}).Count){$confirmText+="`nManager/access recipient: $mgr"}
    $title = if ($dryRun) { "Confirm TEST RUN" } else { "Confirm offboarding" }
    if ([System.Windows.Forms.MessageBox]::Show($confirmText, $title, 'YesNo', 'Warning', 'Button2') -ne 'Yes') {
        Write-GuiLog "Cancelled by operator." "WARN"; return
    }

    if (-not (Test-Path $Script:LogPath)) { New-Item -Path $Script:LogPath -ItemType Directory -Force | Out-Null }
    $started     = Get-Date
    $timestamp   = $started.ToString("yyyyMMdd_HHmmss")
    $transcript  = Join-Path $Script:LogPath "Offboard_$($u.SamAccountName)_$timestamp.log"
    $summaryPath = Join-Path $Script:LogPath "Offboard_$($u.SamAccountName)_$timestamp.csv"

    $errors = New-Object System.Collections.Generic.List[string]
    $stepResults = [ordered]@{}
    $run=$null
    $Script:JournalWriteFailed=$false
    $Script:Running = $true
    foreach ($c in $Script:RunLockedControls) { $c.Enabled = $false }
    try {
        try { Start-Transcript -Path $transcript -Append -ErrorAction Stop | Out-Null; $Script:Transcripting = $true }
        catch { throw "Shared transcript could not be started. No actions have run. Check access to $($Script:LogPath)." }
        Write-PreRunLogToTranscript

        # Failed cmdlets must fail their step, not get logged as success. (EXO module
        # cmdlets ignore this preference - steps pass -ErrorAction Stop to those explicitly.)
        $ErrorActionPreference = 'Stop'

        # This run's entry in the session record (-ResultFile). Added BEFORE any step runs and saved
        # after every step, so if the tool crashes or is killed mid-run, the undo journal still
        # covers every change that had already been made.
        $journal  = New-Object System.Collections.ArrayList
        $runSteps = New-Object System.Collections.ArrayList
        $runStatus=[ordered]@{Id='RunStatus';Result='FAILED';Error='Run has not completed.'}
        [void]$runSteps.Add($runStatus)
        $run = [ordered]@{
            SamAccountName    = $u.SamAccountName
            UserPrincipalName = $u.UserPrincipalName
            Mail              = [string]$u.mail
            ObjectGuid        = [string]$u.ObjectGUID
            UserSid           = [string]$u.SID
            TestMode          = $dryRun
            Ticket            = $ticket
            Operator          = $Script:OperatorName
            StartedAt         = $started.ToString('o')
            CompletedAt       = $null
            ErrorCount        = 0
            Steps             = $runSteps
            Journal           = $journal
            PlannedSteps      = @($ids)
            PlanHash          = $null
        }
        [void]$Script:Session.Runs.Add($run)
        Save-SessionFile

        # Context handed to every step
        $ctx = @{
            User = $u; Upn = $u.UserPrincipalName; Mail = $(if ($u.mail) { $u.mail } else { $u.UserPrincipalName })
            Mgr = $mgr; Ticket = $ticket
            DryRun = $dryRun; Timestamp = $timestamp; Results = $stepResults
            CurrentStep = $null
            ClearOneDrive = $false
            Log = { param($m, $l = "INFO") Write-GuiLog $m $l }
            Do  = { param([string]$What, [scriptblock]$Work)
                    if($Script:JournalWriteFailed){throw 'Shared journal failed; no further changes will be attempted.'}
                    if ($dryRun) { Write-GuiLog "WOULD: $What" "TEST" }
                    else { Start-OffboardMutation $ctx; & $Work; Write-GuiLog $What } }
            Record = { param($Data) if (-not $dryRun) { [void]$journal.Add([ordered]@{ Step = $ctx.CurrentStep; Data = $Data }); Save-SessionFile } }
        }

        Write-GuiLog "=== Offboarding $($u.SamAccountName) started (ticket: $ticket, test mode: $dryRun, as: $($Script:OperatorName)) ==="
        if($ownerBypass){Write-GuiLog "Owner ticket bypass selected by $($Script:OperatorName); override reference $ticket. No ticket email will be requested. AD/cloud permissions and safety checks remain enforced." 'WARN'}

        # Record the selected plan before preflight so an authentication failure can be
        # followed by a provable continuation of that same plan.
        Open-OffboardCheckpoint $ctx $selected $Script:TxtOU.Text.Trim()
        $run.PlanHash=$ctx.PlanHash
        Save-SessionFile
        # Authentication/import failures must be detected before disabling users or removing groups.
        Assert-OffboardingCloudReady $selected $u $mgr
        $ctx.CloudUserId=$Script:RunGraphIdentity
        $run['CloudUserId']=$Script:RunGraphIdentity
        $run['ExchangeRecipientGuid']=$Script:RunExchangeRecipientGuid
        if($Script:RunExchangeRecipientGuid){$ctx.Mail=$Script:RunExchangeRecipientGuid}
        if($ids -contains 'MoveOU'){
            Get-ADOrganizationalUnit -Identity $Script:TxtOU.Text.Trim() -Server $Script:DC @Script:AdCredParams -ErrorAction Stop | Out-Null
        }
        foreach ($step in $selected) {
            Write-GuiLog "--- Step: $($step.Id) ---"
            $ctx.CurrentStep = $step.Id
            $stepResult=Invoke-OffboardingStep $step $ctx
            $stepResults[$step.Id]=$stepResult.Result
            if(-not (Test-OffboardStepComplete $stepResult)){$errors.Add("$($step.Id) [$($stepResult.Result)]: $($stepResult.Error)")}
            [void]$runSteps.Add($stepResult)
            $run.ErrorCount = $errors.Count
            Save-SessionFile
        }
        $ErrorActionPreference = 'Continue'
        Resolve-OffboardGalOutcome $ctx $runSteps
        $errors.Clear()
        foreach($result in $runSteps){if($result.Id -ne 'RunStatus' -and -not (Test-OffboardStepComplete $result)){$errors.Add("$($result.Id) [$($result.Result)]: $($result.Error)")}}
        $run.ErrorCount=$errors.Count
        Set-OffboardTicketInformation $ctx $run
        $run.CompletedAt = (Get-Date).ToString('o')
        $runStatus.Result=if($errors.Count){'Blocked'}else{'Verified'};$runStatus.Error=if($errors.Count){'Some selected actions are unresolved; see individual outcomes.'}else{$null}
        Save-SessionFile

        $summary = [ordered]@{
            Identity = $u.SamAccountName; Operator = $Script:OperatorName; Ticket = $ticket
            TestMode = $dryRun; Started = $started; Finished = Get-Date; ErrorCount = $errors.Count
            Errors = ($errors -join ' | ')
        }
        foreach ($k in $stepResults.Keys) { $summary["Step_$k"] = $stepResults[$k] }
        try { [PSCustomObject]$summary | Export-Csv -Path $summaryPath -NoTypeInformation }
        catch { Write-GuiLog "Could not write summary CSV: $($_.Exception.Message)" "WARN" }

        if ($dryRun) {
            Write-GuiLog "=== TEST RUN COMPLETE - no changes were made ($($errors.Count) step(s) would have failed) ===" "TEST"
            [System.Windows.Forms.MessageBox]::Show("Test run complete for $($u.Name).`n$($errors.Count) step(s) reported problems.`nLog: $transcript", "Test run done", 'OK', 'Information') | Out-Null
        }
        elseif ($errors.Count -eq 0) {
            Write-GuiLog "=== COMPLETE - required actions completed; optional warnings remain in the log ==="
            [System.Windows.Forms.MessageBox]::Show("Offboarding complete for $($u.Name).`nLog: $transcript", "Done", 'OK', 'Information') | Out-Null
        }
        else {
            Write-GuiLog "=== COMPLETE with $($errors.Count) error(s) - review the log ===" "WARN"
            $brief=(@($runSteps|Where-Object {$_.Id -ne 'RunStatus' -and $_.Result -notin @('Verified','Simulated')}|ForEach-Object {"$($_.Id): $($_.Result)"}) -join "`n")
            [System.Windows.Forms.MessageBox]::Show("$($errors.Count) selected action(s) need attention:`n$brief`n`nDetails: $transcript", "Offboarding needs attention", 'OK', 'Warning') | Out-Null
        }
    }
    catch {
        $runError=Get-ErrorText $_
        Write-GuiLog "Run aborted: $runError" "ERROR"
        if($run -and $Script:Session.Runs.Contains($run)){
            $runStatus.Result='FAILED';$runStatus.Error=$runError
            $run['CompletedAt']=(Get-Date).ToString('o')
            $run['ErrorCount']=[math]::Max(1,[int]$run.ErrorCount+1)
            $run['Outcome']='Aborted'
            $run['Failure']=$runError
            try{Save-SessionFile}catch{Write-GuiLog 'Could not save the aborted run status to the shared session record.' 'ERROR'}
        }
        try {
            [ordered]@{ Identity=$u.SamAccountName; Operator=$Script:OperatorName; At=(Get-Date).ToString('o'); Outcome='Failed'; Error=$runError } |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Script:LogPath "RunFailure_$timestamp.json") -Encoding UTF8 -ErrorAction Stop
        } catch { Write-GuiLog 'Could not persist the failure report to the shared folder. Review the application log.' 'ERROR' }
    }
    finally {
        Close-OffboardCheckpoint
        $ErrorActionPreference = 'Continue'
        if ($Script:Transcripting) { try { Stop-Transcript | Out-Null } catch { } }
        $Script:Transcripting = $false
        $Script:Running = $false
        foreach ($c in $Script:RunLockedControls) { $c.Enabled = $true }
        $txtTicket.Enabled = -not $chkCreateTicket.Checked -and -not $chkSkipTicket.Checked
        $Script:StepCheckboxes['ArchiveOneDrive'].Enabled=$false
        $Script:StepCheckboxes['ArchiveOneDrive'].Checked=$false
        $Script:StepCheckboxes['OneDriveAccess'].Enabled=$false
        $Script:StepCheckboxes['OneDriveAccess'].Checked=$false
    }
})
#endregion

$btnClose.Add_Click({ $form.Close() })

# Don't let the window close while steps are still running (DoEvents keeps the X button live).
$form.Add_FormClosing({
    if ($Script:AccessRunning) { Stop-BackgroundAccess; return }
    if ($Script:Running) {
        $_.Cancel = $true
        [System.Windows.Forms.MessageBox]::Show("Offboarding is still running - wait for it to finish.", "Busy", 'OK', 'Warning') | Out-Null
    }
})

$btnCred.Add_Click({
    $hasCM = Test-ModuleAvailable 'CredentialManager'
    $existing = if ($hasCM) {
        Import-Module CredentialManager -ErrorAction SilentlyContinue
        Get-StoredCredential -Target $Script:CredTarget -ErrorAction SilentlyContinue
    } else { $null }

    $status = if (-not $hasCM) { "CredentialManager module not installed - saving is unavailable.`n(Install with: Install-Module CredentialManager)" }
              elseif ($existing) { "Currently saved: $($existing.UserName)" }
              else { "No credential currently saved under '$($Script:CredTarget)'." }

    $msg = "$status`n`nYes = set / replace the saved credential`nNo = clear the saved credential`nCancel = do nothing"
    $choice = [System.Windows.Forms.MessageBox]::Show($msg, "Saved offboarding credential", 'YesNoCancel', 'Question')

    if ($choice -eq 'Yes') {
        if (-not $hasCM) { [System.Windows.Forms.MessageBox]::Show("Install the CredentialManager module first.", "Unavailable", 'OK', 'Warning') | Out-Null; return }
        $cred = Get-Credential -Message "Enter the Microsoft 365 admin sign-in to save for '$($Script:CredTarget)' (name@contoso.example - NOT DOMAIN\user)."
        if ($cred -and $cred.UserName -notlike '*@*') {
            [System.Windows.Forms.MessageBox]::Show("'$($cred.UserName)' isn't a Microsoft 365 sign-in. Use the name@contoso.example form - Exchange Online rejects DOMAIN\user.", "Not saved", 'OK', 'Warning') | Out-Null
            return
        }
        if ($cred) {
            try {
                New-StoredCredential -Target $Script:CredTarget -UserName $cred.UserName `
                    -Password $cred.GetNetworkCredential().Password -Persist LocalMachine -Type Generic -ErrorAction Stop | Out-Null
                $Script:Cred = $cred
                Write-GuiLog "Credential '$($Script:CredTarget)' saved ($($cred.UserName))."
            }
            catch { Write-GuiLog "Failed to save credential: $($_.Exception.Message)" "ERROR" }
        }
    }
    elseif ($choice -eq 'No') {
        if ($hasCM -and $existing) {
            try { Remove-StoredCredential -Target $Script:CredTarget -ErrorAction Stop; $Script:Cred = $null; Write-GuiLog "Saved credential cleared." }
            catch { Write-GuiLog "Failed to clear credential: $($_.Exception.Message)" "ERROR" }
        } else { Write-GuiLog "Nothing to clear." }
    }
})

Write-GuiLog "Inventory Manager offboarding ready. Search for a user to begin. TEST MODE is ON by default."
if ($Script:AdCredParams.Credential) { Write-GuiLog "AD changes will be made as $($Script:OperatorName) (handed over by Inventory Manager)." }
if ($Script:UseStoredCred) {
    if (Test-ModuleAvailable 'CredentialManager') {
        Write-GuiLog "Credential mode: Windows Credential Manager (target '$($Script:CredTarget)'). Use 'Saved Credential...' to set or clear it."
    } else {
        Write-GuiLog "CredentialManager module not installed - EXO will prompt per session. Install-Module CredentialManager to enable saved credentials." "WARN"
    }
}
if (-not [string]::IsNullOrWhiteSpace($PrefillSearch)) {
    $txtSearch.Text = $PrefillSearch
    # PerformClick() silently does nothing if called before the button has a live window handle
    # (confirmed by reproduction - the Click event never fires, not even deferred) - the handle
    # doesn't exist until the form is actually shown, so this has to run from Add_Shown, not here.
    $form.Add_Shown({ Load-SelectedUser -Identity $PrefillSearch })
}

# The session record exists from the moment the tool is up, so the caller can tell "opened but
# nothing was run" apart from "never started" (e.g. blocked by the signature check).
Save-SessionFile
$form.Add_FormClosed({ $Script:Session.ClosedAt = (Get-Date).ToString('o'); Save-SessionFile })

[void]$form.ShowDialog()
















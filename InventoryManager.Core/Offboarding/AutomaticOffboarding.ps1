# Embedded in the application assembly. Load only the action library from the signature-verified,
# read-locked original script; never launch its interactive form or change its signed contents.
$ErrorActionPreference = 'Stop'
. $env:INVMGR_OPERATOR_HELPER
Assert-OperatorIdentity
Add-Type -AssemblyName System.Windows.Forms
try {
    $deadline = (Get-Date).AddSeconds(30)
    while (-not (Test-Path -LiteralPath ($env:INVMGR_PLAN + '.ready'))) {
        if ((Get-Date) -gt $deadline) { throw 'Inventory Manager did not authorize process startup.' }
        Start-Sleep -Milliseconds 100
    }
    $entry = Get-Content -LiteralPath $env:INVMGR_PLAN -Raw | ConvertFrom-Json
    $entry.Ticket = ConvertTo-InventoryTicketReference $entry.Ticket
    $plan = $entry.AutomaticPlan
    $ResultFile = $env:INVMGR_RESULT
    $CredentialFile = $env:INVMGR_CREDENTIAL
    $PrefillSearch = $entry.Username
    $UndoFrom = $null
    $source = [IO.File]::ReadAllText($env:INVMGR_SCRIPT)
    $start = $source.IndexOf('#region ================= CONFIG =================')
    $end = $source.IndexOf('#region ================= UNDO MODE (-UndoFrom) =================')
    if ($start -lt 0 -or $end -le $start) { throw 'The signed offboarding script has an unsupported layout.' }
    Invoke-Expression $source.Substring($start, $end - $start)
    $ErrorActionPreference = 'Stop'
    if ($CredentialFile -and -not $Script:AdCredParams.Credential) { throw 'AD credential handoff failed.' }
    $Script:LogPath = $env:INVMGR_LOGDIR
    function Write-GuiLog { param([string]$Message, [string]$Level = 'INFO'); Write-Host "[$Level] $Message" }
    function Save-SessionFile {
        try {
            $json = ConvertTo-Json -InputObject $Script:Session -Depth 16
            [IO.File]::WriteAllText($ResultFile + '.tmp', $json)
            Move-Item -LiteralPath ($ResultFile + '.tmp') -Destination $ResultFile -Force
        } catch {$Script:JournalWriteFailed=$true;throw}
    }
    function Get-OffboardCredential { throw 'Interactive authentication is disabled for scheduled runs.' }
    function Invoke-DeltaSync {
        if(-not $Script:AdCredParams.Credential){throw 'Blocked: scheduled delta sync requires the supplied SU credential.'}
        try {Invoke-Command -ComputerName $Script:ADSyncServer -ScriptBlock {Import-Module ADSync -ErrorAction Stop;Start-ADSyncSyncCycle -PolicyType Delta -ErrorAction Stop} @Script:AdCredParams -ErrorAction Stop | Out-Null}
        catch {throw ('Failed: scheduled delta sync was refused. No credential prompt is opened; review the supplied SU account and the next scheduled sync. '+(Get-ErrorText $_))}
    }
    $Script:AutoConfig = $null
    $Script:AutoCertificate = $null
    function Initialize-AutoCloud {
        if ($Script:AutoCertificate) { return }
        $Script:AutoConfig = Get-Content -LiteralPath $env:INVMGR_CLOUD -Raw | ConvertFrom-Json
        $c = $Script:AutoConfig
        if (-not $c.TenantId -or -not $c.ClientId -or -not $c.Organization -or $c.CertificateThumbprint -notmatch '^[a-fA-F0-9]{40}$') { throw 'Cloud certificate settings are incomplete.' }
        $Script:AutoCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$($c.CertificateThumbprint)" -ErrorAction Stop
        if (-not $Script:AutoCertificate.HasPrivateKey -or $Script:AutoCertificate.NotAfter -lt (Get-Date)) { throw 'Cloud certificate is missing its private key or has expired.' }
    }
    function Connect-GraphIfNeeded {
        Initialize-AutoCloud
        $c = $Script:AutoConfig
        $Script:GraphCertificate = $Script:AutoCertificate
        $Script:GraphAppConfig = $c
        Update-GraphCertificateToken
    }
    function Connect-EXOIfNeeded {
        Initialize-AutoCloud
        Ensure-OperatorExchangeModule -NonInteractive
        Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop
        Publish-ExoCommands
        if (-not (@(Get-ConnectionInformation | Where-Object State -eq 'Connected').Count -gt 0 -and (Get-Command Get-Recipient -ErrorAction SilentlyContinue))) {
            $c = $Script:AutoConfig
            Connect-ExchangeOnline -AppId $c.ClientId -Organization $c.Organization -Certificate $Script:AutoCertificate -ShowBanner:$false -ErrorAction Stop
            Publish-ExoCommands -RequireRecipient
        }
    }
    function Connect-SPOForSite {
        param([string]$SiteUrl)
        Initialize-AutoCloud
        Import-Module Microsoft.Online.SharePoint.PowerShell -DisableNameChecking -ErrorAction Stop
        $tenant = ([Uri]$SiteUrl).Host -replace '(-my)?\.sharepoint\.com$', ''
        $url = "https://$tenant-admin.sharepoint.com"
        if ($Script:SpoConnectedUrl -ne $url) {
            $c = $Script:AutoConfig
            Connect-SPOService -Url $url -ClientId $c.ClientId -TenantId $c.TenantId -Certificate $Script:AutoCertificate -ErrorAction Stop
            $Script:SpoConnectedUrl = $url
        }
    }
    $ids = @($plan.Steps)
    $selected = @($Script:Steps | Where-Object { $ids -contains $_.Id })
    $executionOrder=@('ExportGroups','ExportMbxPerms','DisableAD','RandomPassword','RevokeSessions','StampDescription','HideGAL_AD','ConvertShared','ForwardMail','AutoReply','GrantMbxAccess','DisableProtocols','ArchiveOneDrive','OneDriveAccess','RemoveGroups','RemoveDistributionLists','MoveOU','DeltaSync','RemoveLicenses')
    $selected=@($selected | Sort-Object {$executionOrder.IndexOf($_.Id)})
    if ($selected.Count -ne $ids.Count -or $selected.Count -eq 0 -or -not $entry.Ticket -or -not $plan.UserSid) { throw 'Invalid or incomplete scheduled plan.' }
    if (($selected | Where-Object NeedsMgr) -and -not $plan.Manager) { throw 'Selected actions require a manager.' }
    if ([DateTime]::UtcNow -lt ([DateTime]$entry.DueAtUtc).ToUniversalTime()) { throw 'Scheduled time has not arrived.' }
    Initialize-AD
    $u = Get-ADUser -Identity $plan.UserSid -Server $Script:DC -Properties $Script:UserProps @Script:AdCredParams -ErrorAction Stop
    if ($u.SamAccountName -ine $entry.Username -or [string]$u.SID -ne $plan.UserSid) { throw 'The scheduled AD account identity has changed.' }
    Assert-OffboardingTarget $u
    $Script:TxtOU = [PSCustomObject]@{ Text = [string]$plan.DisabledUsersOu }
    if ($ids -contains 'MoveOU') { $null = Get-ADOrganizationalUnit -Identity $plan.DisabledUsersOu -Server $Script:DC @Script:AdCredParams -ErrorAction Stop }
    # Authenticate every required cloud service before changing the AD account.
    if (@($selected | Where-Object Tab -eq 'Cloud').Count -gt 0 -or $ids -contains 'RemoveLicenses') { Connect-GraphIfNeeded }
    if (@($selected | Where-Object Tab -eq 'Mailbox').Count -gt 0 -or $ids -contains 'RemoveLicenses') { Connect-EXOIfNeeded }
    Assert-OffboardingCloudReady $selected $u $plan.Manager
    $dryRun = $false
    $timestamp = (Get-Date).ToString('yyyyMMdd_HHmmss')
    $journal = New-Object System.Collections.ArrayList
    $runSteps = New-Object System.Collections.ArrayList
    $stepResults = [ordered]@{}
    $Script:JournalWriteFailed=$false
    $run = [ordered]@{
        SamAccountName = $u.SamAccountName; ObjectGuid = [string]$u.ObjectGUID; TestMode = $false
        Ticket = $entry.Ticket; Operator = $Script:OperatorName; StartedAt = (Get-Date).ToString('o')
        CompletedAt = $null; ErrorCount = 0; Steps = $runSteps; Journal = $journal
        PlannedSteps=@($ids);PlanHash=$null;UserPrincipalName=$u.UserPrincipalName;Mail=[string]$u.mail;UserSid=[string]$u.SID
        CloudUserId=$Script:RunGraphIdentity;ExchangeRecipientGuid=$Script:RunExchangeRecipientGuid
    }
    [void]$Script:Session.Runs.Add($run)
    Save-SessionFile
    $ctx = @{
        User = $u; Upn = $u.UserPrincipalName; Mail = $(if($Script:RunExchangeRecipientGuid){$Script:RunExchangeRecipientGuid}elseif ($u.mail) { $u.mail } else { $u.UserPrincipalName })
        CloudUserId = $Script:RunGraphIdentity
        # Source deletion is disabled even for legacy saved move plans.
        ClearOneDrive = $false
        Mgr = $plan.Manager; Ticket = $entry.Ticket; DryRun = $false; Timestamp = $timestamp; Results = $stepResults; CurrentStep = $null
        Log = { param($m, $l = 'INFO'); Write-GuiLog $m $l }
        Do = { param([string]$What, [scriptblock]$Work); Start-OffboardMutation $ctx; & $Work; Write-GuiLog $What }
        Record = { param($Data); [void]$journal.Add([ordered]@{ Step = $ctx.CurrentStep; Data = $Data }); Save-SessionFile }
    }
    Open-OffboardCheckpoint $ctx $selected ([string]$plan.DisabledUsersOu)
    $run.PlanHash=$ctx.PlanHash
    Save-SessionFile
    foreach ($step in $selected) {
        $stepResult=Invoke-OffboardingStep $step $ctx
        $stepResults[$step.Id]=$stepResult.Result
        [void]$runSteps.Add($stepResult)
        if(-not (Test-OffboardStepComplete $stepResult)){$run.ErrorCount++}
        Save-SessionFile
    }
    Resolve-OffboardGalOutcome $ctx $runSteps
    $run.ErrorCount=@($runSteps|Where-Object {-not (Test-OffboardStepComplete $_)}).Count
    Set-OffboardTicketInformation $ctx $run
    $run.CompletedAt = (Get-Date).ToString('o')
    $Script:Session.ClosedAt = (Get-Date).ToString('o')
    Save-SessionFile
    if($run.ErrorCount){throw 'Scheduled offboarding has unresolved selected actions; see the recorded outcomes.'}
    exit 0
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
finally { if(Get-Command Close-OffboardCheckpoint -ErrorAction SilentlyContinue){Close-OffboardCheckpoint} }



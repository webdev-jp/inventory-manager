#Requires -Version 5.1
param([Parameter(Mandatory=$true)][string]$PlanPath,[Parameter(Mandatory=$true)][string]$ResultPath,[Parameter(Mandatory=$true)][string]$JournalPath,[long]$OwnerHandle=0)
$ErrorActionPreference='Stop'

function Invoke-ProfileRepairAction([string]$Action,[string]$Identity) {
    # Read-RepairMailbox checks both immutable Exchange GUID and the verified Entra ID.
    $m=Read-RepairMailbox
    switch($Action){
        ShowInAddressLists {
            if($m.HiddenFromAddressListsEnabled){
                if($m.IsDirSynced -eq $true -and $m.IsExchangeCloudManaged -ne $true){throw 'Address-list visibility is managed in AD. Restore it at the authoritative source, then scan again.'}
                Set-Mailbox -Identity $Identity -HiddenFromAddressListsEnabled $false -ErrorAction Stop
            }
        }
        ClearForwarding {if($m.ForwardingAddress -or $m.ForwardingSmtpAddress -or $m.DeliverToMailboxAndForward){Set-Mailbox -Identity $Identity -ForwardingAddress $null -ForwardingSmtpAddress $null -DeliverToMailboxAndForward $false -ErrorAction Stop}}
        ConvertRegular {
            if(-not $script:mailboxLicenseVerified){throw 'An existing, provisioned Exchange mailbox license is required for conversion. Assign a license separately and scan again.'}
            if($m.RecipientTypeDetails -eq 'SharedMailbox'){Set-Mailbox -Identity $Identity -Type Regular -ErrorAction Stop}
            elseif($m.RecipientTypeDetails -ne 'UserMailbox'){throw 'Unsupported mailbox type.'}
        }
        DisableAutoReply {if((Get-MailboxAutoReplyConfiguration -Identity $Identity -ErrorAction Stop).AutoReplyState -ne 'Disabled'){Set-MailboxAutoReplyConfiguration -Identity $Identity -AutoReplyState Disabled -ErrorAction Stop}}
        {$_ -in @('EnableOWA','EnableActiveSync','EnableMAPI')} {
            $property=switch($Action){EnableOWA {'OWAEnabled'} EnableActiveSync {'ActiveSyncEnabled'} EnableMAPI {'MAPIEnabled'}}
            if((Get-CASMailbox -Identity $Identity -ErrorAction Stop).$property -ne $true){$casParameters=@{Identity=$Identity;ErrorAction='Stop'};$casParameters[$property]=$true;Set-CASMailbox @casParameters}
        }
        default {throw 'Unsupported profile repair action.'}
    }
    # Never replay a mutation if readback is delayed or a write throws.
    for($attempt=0;$attempt -lt 4;$attempt++){
        $m=Read-RepairMailbox
        $verified=switch($Action){
            ShowInAddressLists {$m.HiddenFromAddressListsEnabled -eq $false}
            ClearForwarding {(-not $m.ForwardingAddress -and -not $m.ForwardingSmtpAddress -and $m.DeliverToMailboxAndForward -eq $false)}
            ConvertRegular {$m.RecipientTypeDetails -eq 'UserMailbox'}
            DisableAutoReply {(Get-MailboxAutoReplyConfiguration -Identity $Identity -ErrorAction Stop).AutoReplyState -eq 'Disabled'}
            default {(Get-CASMailbox -Identity $Identity -ErrorAction Stop).$property -eq $true}
        }
        if($verified){return}
        if($attempt -lt 3){Start-Sleep -Seconds 2}
    }
    throw 'The setting was not verified after the request. Scan again before retrying; a change may already have applied.'
}
function Save-RepairResult {
    $script:result.VerifiedAtUtc=[datetimeoffset]::UtcNow.ToString('o')
    $temp=$ResultPath+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    $script:result|ConvertTo-Json -Depth 10|Set-Content -LiteralPath $temp -Encoding UTF8
    Move-Item -LiteralPath $temp -Destination $ResultPath -Force
}
function Write-RepairJournal([string]$action,[string]$state,$detail) {
    $entry=[ordered]@{AtUtc=[datetimeoffset]::UtcNow.ToString('o');Actor=$plan.Actor;RunId=$plan.RunId;Username=$plan.Username;ExpectedSid=$plan.ExpectedSid;Ticket=$plan.Ticket;Action=$action;State=$state;Detail=$detail}
    $line=$entry|ConvertTo-Json -Depth 8 -Compress
    $stream=[IO.File]::Open($JournalPath,[IO.FileMode]::Append,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$bytes=[Text.Encoding]::UTF8.GetBytes($line+[Environment]::NewLine);$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    Write-Host ($action+': '+$state)
}
$script:result=$null
try {
    $helper=Join-Path $PSScriptRoot 'OperatorIdentity.ps1';$signature=Get-AuthenticodeSignature $helper
    if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Invalid operator helper signature.'}
    . $helper
    $plan=Get-Content -LiteralPath $PlanPath -Raw|ConvertFrom-Json
    if($plan.Actor -ine 'suexampleowner' -or $plan.RunId -notmatch '^[a-f0-9]{32}$' -or $plan.ExpectedSid -notmatch '^S-1-5-21-[0-9-]+$' -or $plan.UserPrincipalName -notmatch '^[^\s@]+@contoso\.example$'){throw 'Invalid or unauthorized profile repair plan.'}
    $script:result=[ordered]@{RunId=$plan.RunId;ExpectedSid=$plan.ExpectedSid;UserPrincipalName=$plan.UserPrincipalName;CloudUserId='';MailboxGuid='';Status='Incomplete';Steps=@();Error='';VerifiedAtUtc=''}
    Write-RepairJournal 'Scan' 'Requested' 'Read-only cloud inspection; no repair has been approved.'
    Write-Host 'Repair progress: Waiting for Microsoft 365 sign-in…'
    $token=Get-OperatorCloudToken '14d82eec-204b-4c2f-b7e8-296a70dab67e' 'https://graph.microsoft.com/Directory.Read.All offline_access openid profile' -LoginHint $plan.CloudAdmin -SelectAccount
    $headers=@{Authorization='Bearer '+$token.access_token}
    $admin=Invoke-RestMethod -Headers $headers -Uri 'https://graph.microsoft.com/v1.0/me?$select=userPrincipalName' -TimeoutSec 60
    if($admin.userPrincipalName -ine $plan.CloudAdmin){throw 'Sign in with the Microsoft 365 administrator entered in the repair window.'}
    function Read-RepairUser {
        $id=if($script:result.CloudUserId){$script:result.CloudUserId}else{[uri]::EscapeDataString([string]$plan.UserPrincipalName)}
        $u=Invoke-RestMethod -Headers $headers -Uri ('https://graph.microsoft.com/v1.0/users/'+$id+'?$select=id,displayName,userPrincipalName,mail,accountEnabled,onPremisesSecurityIdentifier,onPremisesSyncEnabled') -TimeoutSec 60
        if($u.onPremisesSecurityIdentifier -ne $plan.ExpectedSid -or $u.userPrincipalName -ine $plan.UserPrincipalName -or $u.onPremisesSyncEnabled -ne $true -or ($script:result.CloudUserId -and $u.id -ne $script:result.CloudUserId)){throw 'Cloud identity no longer matches the selected AD account. Repair stopped.'}
        return $u
    }
    Write-Host 'Repair progress: Checking the Entra account and Microsoft 365 licenses…'
    $u=Read-RepairUser;$script:result.CloudUserId=([guid]$u.id).ToString()
    $licenses=Invoke-RestMethod -Headers $headers -Uri ('https://graph.microsoft.com/v1.0/users/'+$script:result.CloudUserId+'/licenseDetails') -TimeoutSec 60
    $script:mailboxLicenseVerified=@($licenses.value|ForEach-Object {$_.servicePlans}|Where-Object {$_.servicePlanName -match '^EXCHANGE_' -and $_.servicePlanName -notmatch 'FOUNDATION|ANALYTICS|ARCHIVE|ARCHIVING' -and $_.provisioningStatus -eq 'Success'}).Count -gt 0
    $teamsVerified=@($licenses.value|ForEach-Object {$_.servicePlans}|Where-Object {$_.servicePlanName -eq 'TEAMS1' -and $_.provisioningStatus -eq 'Success'}).Count -gt 0
    Write-Host 'Repair progress: Preparing the Exchange connection…'
    Ensure-OperatorExchangeModule;Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop
    Write-Host 'Repair progress: Waiting for Exchange sign-in…'
    $exo=Get-OperatorCloudToken 'fb78d390-0c51-40cd-8e17-fdbfab77341b' 'https://outlook.office365.com/.default offline_access openid profile' -LoginHint $plan.CloudAdmin -SelectAccount
    $payload=$exo.access_token.Split('.')[1].Replace('-','+').Replace('_','/');switch($payload.Length%4){2{$payload+='=='}3{$payload+='='}}
    $claims=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload))|ConvertFrom-Json
    $exoAdmin=@($claims.upn,$claims.unique_name,$claims.preferred_username)|Where-Object {$_}|Select-Object -First 1
    if($exoAdmin -ine $plan.CloudAdmin){throw 'The Exchange administrator differs from the selected account.'}
    Write-Host 'Repair progress: Connecting to Exchange and finding the mailbox…'
    Connect-ExchangeOnline -AccessToken $exo.access_token -UserPrincipalName $exoAdmin -ShowBanner:$false -ErrorAction Stop|Out-Null
    $matches=@(Get-Mailbox -Filter "ExternalDirectoryObjectId -eq '$($script:result.CloudUserId)'" -ResultSize 2 -ErrorAction Stop)
    if($matches.Count -ne 1){throw 'No unique existing mailbox was found for this Entra account. This tool does not create mailboxes or assign licenses.'}
    $script:result.MailboxGuid=([guid]$matches[0].Guid).ToString()
    function Read-RepairMailbox {
        $m=Get-Mailbox -Identity $script:result.MailboxGuid -ErrorAction Stop
        if([string]$m.Guid -ine $script:result.MailboxGuid -or [string]$m.ExternalDirectoryObjectId -ine $script:result.CloudUserId){throw 'Mailbox identity changed; repair stopped.'}
        return $m
    }
    function Read-RepairSnapshot {
        $m=Read-RepairMailbox;$cas=Get-CASMailbox -Identity $script:result.MailboxGuid -ErrorAction Stop;$reply=Get-MailboxAutoReplyConfiguration -Identity $script:result.MailboxGuid -ErrorAction Stop
        return [ordered]@{MailboxType=[string]$m.RecipientTypeDetails;Hidden=[bool]$m.HiddenFromAddressListsEnabled;CloudManaged=[bool]$m.IsExchangeCloudManaged;DirSynced=[bool]$m.IsDirSynced;OWA=[bool]$cas.OWAEnabled;ActiveSync=[bool]$cas.ActiveSyncEnabled;MAPI=[bool]$cas.MAPIEnabled;ForwardingAddress=[string]$m.ForwardingAddress;ForwardingSmtpAddress=[string]$m.ForwardingSmtpAddress;DeliverAndForward=[bool]$m.DeliverToMailboxAndForward;AutoReply=[string]$reply.AutoReplyState}
    }
    Write-Host 'Repair progress: Checking address lists, Outlook access, forwarding and replies…'
    $before=Read-RepairSnapshot
    Write-RepairJournal 'Scan' 'Read' $before
    Add-Type -AssemblyName System.Windows.Forms
    $dialog=New-Object Windows.Forms.Form;$dialog.Text='Review Microsoft 365 profile repair - '+$plan.Username;$dialog.Width=790;$dialog.Height=650;$dialog.StartPosition='CenterScreen';$dialog.MinimumSize=New-Object Drawing.Size(650,520)
    $summary=New-Object Windows.Forms.TextBox;$summary.Dock='Top';$summary.Height=170;$summary.Multiline=$true;$summary.ReadOnly=$true;$summary.ScrollBars='Vertical'
    $summary.Text=('{0} ({1}){2}Microsoft 365 sign-in enabled: {3} | Exchange license provisioned: {4} | Teams provisioned: {5}{2}Mailbox type: {6} | Hidden from address lists: {7}{2}Outlook web: {8} | Mobile ActiveSync: {9} | Outlook desktop MAPI: {10}{2}Forwarding: {11} {12} | Automatic replies: {13}' -f $u.displayName,$plan.UserPrincipalName,[Environment]::NewLine,$u.accountEnabled,$script:mailboxLicenseVerified,$teamsVerified,$before.MailboxType,$before.Hidden,$before.OWA,$before.ActiveSync,$before.MAPI,$before.ForwardingAddress,$before.ForwardingSmtpAddress,$before.AutoReply)
    $picker=New-Object Windows.Forms.CheckedListBox;$picker.Dock='Fill';$picker.CheckOnClick=$true;$picker.HorizontalScrollbar=$true
    $options=@(
        @{Id='ShowInAddressLists';Label='Show this person in address lists (may restore Teams people-search visibility)';Suggested=$before.Hidden},
        @{Id='EnableOWA';Label='Enable Outlook on the web';Suggested=(-not $before.OWA)},
        @{Id='EnableActiveSync';Label='Enable mobile ActiveSync';Suggested=(-not $before.ActiveSync)},
        @{Id='EnableMAPI';Label='Enable Outlook desktop MAPI';Suggested=(-not $before.MAPI)},
        @{Id='ClearForwarding';Label='Remove mailbox forwarding';Suggested=([bool]($before.ForwardingAddress -or $before.ForwardingSmtpAddress -or $before.DeliverAndForward))},
        @{Id='DisableAutoReply';Label='Disable automatic replies (review any current out-of-office reply)';Suggested=($before.AutoReply -ne 'Disabled')},
        @{Id='ConvertRegular';Label='Convert shared mailbox back to a regular user mailbox (existing license required)';Suggested=($before.MailboxType -eq 'SharedMailbox')}
    )
    foreach($o in $options){$index=$picker.Items.Add($o.Label);$picker.SetItemChecked($index,[bool]$o.Suggested)}
    $note=New-Object Windows.Forms.Label
    $note.Dock='Bottom'
    $note.Height=50
    $note.Padding=[Windows.Forms.Padding]::new(12,6,12,0)
    $note.Text='Review the checked repairs. Licenses, AD groups, passwords, delegates and IMAP/POP settings stay as configured. Teams search may take time to update.'

    $actions=New-Object Windows.Forms.FlowLayoutPanel
    $actions.Dock='Bottom'
    $actions.AutoSize=$true
    $actions.AutoSizeMode='GrowAndShrink'
    $actions.FlowDirection='RightToLeft'
    $actions.WrapContents=$false
    $actions.Padding=[Windows.Forms.Padding]::new(8)
    $apply=New-Object Windows.Forms.Button
    $apply.Text='Apply selected repairs'
    $apply.AutoSize=$true
    $apply.Padding=[Windows.Forms.Padding]::new(10,3,10,3)
    $apply.DialogResult='OK'
    $close=New-Object Windows.Forms.Button
    $close.Text='Close without changes'
    $close.AutoSize=$true
    $close.Padding=$apply.Padding
    $close.DialogResult='Cancel'
    $actions.Controls.Add($apply)
    $actions.Controls.Add($close)
    $dialog.Controls.Add($picker)
    $dialog.Controls.Add($summary)
    $dialog.Controls.Add($note)
    $dialog.Controls.Add($actions)
    $dialog.CancelButton=$close
    if($OwnerHandle -ne 0){
        Add-Type -ReferencedAssemblies 'System.Windows.Forms' -TypeDefinition @'
using System;
using System.Windows.Forms;
public sealed class ProfileRepairWindowOwner : IWin32Window {
    public ProfileRepairWindowOwner(long handle) { Handle = new IntPtr(handle); }
    public IntPtr Handle { get; private set; }
}
'@
        $owner=[ProfileRepairWindowOwner]::new($OwnerHandle)
        $dialog.StartPosition='CenterParent'
    }
    $dialog.Add_Shown({$dialog.Activate()})
    Write-Host 'Repair progress: Waiting for your review in the repair checklist.'
    $decision=if($owner){$dialog.ShowDialog($owner)}else{$dialog.ShowDialog()}
    $selected=@(foreach($index in $picker.CheckedIndices){[string]$options[[int]$index].Id})
    $dialog.Dispose()
    if($decision -ne 'OK' -or $selected.Count -eq 0){$script:result.Status='Reviewed';Write-RepairJournal 'Review' 'No changes' 'Closed without applying repairs.';Save-RepairResult;exit 0}
    Write-Host 'Repair progress: Rechecking the mailbox before applying repairs…'
    if((Read-RepairUser).accountEnabled -ne $true){throw 'Microsoft 365 sign-in is disabled. Restore the account at its authoritative source and synchronize before repairing mailbox access.'}
    if(-not $script:mailboxLicenseVerified){throw 'A provisioned Exchange mailbox license was not verified. Assign/restore the license, then scan again.'}
    $now=Read-RepairSnapshot
    if(($now|ConvertTo-Json -Compress) -cne ($before|ConvertTo-Json -Compress)){throw 'The mailbox settings changed during review. Scan again before applying repairs.'}
    Write-RepairJournal 'Review' 'Approved' $selected
    $step=0
    foreach($action in $selected){
        $step++
        Write-Host ("Repair progress: Applying and verifying selected repair {0} of {1}…" -f $step,$selected.Count)
        try {
            $null=Read-RepairUser
            Write-RepairJournal $action 'Requested' 'Selected setting will be restored; successful write is not yet verified.'
            Invoke-ProfileRepairAction $action $script:result.MailboxGuid
            Write-RepairJournal $action 'Verified' 'Setting read back after repair.'
            $script:result.Steps+=@([ordered]@{Action=$action;State='Verified';Detail='Setting verified in Exchange.'})
        }catch{
            $errorText=$_.Exception.Message
            Write-RepairJournal $action 'Failed or unconfirmed' $errorText
            $script:result.Steps+=@([ordered]@{Action=$action;State='Failed';Detail=$errorText})
        }
        Save-RepairResult
    }
    $after=Read-RepairSnapshot;Write-RepairJournal 'After' 'Read' $after
    $script:result.Status=if(@($script:result.Steps|Where-Object {$_.State -ne 'Verified'}).Count){'Incomplete'}else{'Verified'}
    Save-RepairResult
    Write-Host ('Profile repair '+$script:result.Status+'. Teams search visibility must be checked after refresh.')
    if($script:result.Status -ne 'Verified'){exit 1}
    exit 0
}catch{
    if($script:result){$script:result.Error=$_.Exception.Message;$script:result.Status='Incomplete';Save-RepairResult}
    Write-Host ('Profile repair stopped: '+$_.Exception.Message);exit 1
}finally{
    if(Get-Command Disconnect-ExchangeOnline -ErrorAction SilentlyContinue){try{Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue|Out-Null}catch{}}
    $token=$null;$exo=$null;$headers=$null
}


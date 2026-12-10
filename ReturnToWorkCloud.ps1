#Requires -Version 5.1
param([Parameter(Mandatory=$true)][string]$PlanPath,[Parameter(Mandatory=$true)][string]$StatePath,
      [Parameter(Mandatory=$true)][string]$ResultPath,[Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{32}$')][string]$RunId,[switch]$ReviewSelections)
$ErrorActionPreference='Stop'
$result=[ordered]@{RunId=$RunId;JobId='';ExpectedSid='';UserId='';Status='Incomplete';Steps=@();Error='';VerifiedAtUtc=''}
function Save-ReturnJson($value,[string]$path){$temp=$path+'.'+[guid]::NewGuid().ToString('N')+'.tmp';$value|ConvertTo-Json -Depth 12|Set-Content -LiteralPath $temp -Encoding UTF8;Move-Item -LiteralPath $temp -Destination $path -Force}
function Confirm-ReturnStep([string]$name){$result.Steps+=@($name);Write-Host ('Verified: '+$name);Save-ReturnJson $result $ResultPath}
try {
    $helper=Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
    $signature=Get-AuthenticodeSignature -LiteralPath $helper
    if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'The operator helper signature is invalid.'}
    . $helper
    $job=Get-Content -LiteralPath $PlanPath -Raw|ConvertFrom-Json
    $identity=$job.Before.Identity;$upn=[string]$identity.UserPrincipalName;$sid=[string]$identity.Sid
    if($upn -notmatch '^[^\s@]+@contoso\.example$' -or $sid -notmatch '^S-1-5-21-[0-9-]+$'){throw 'A verified Contoso AD identity is required.'}
    $result.JobId=[string]$job.Id;$result.ExpectedSid=$sid
    Ensure-OperatorExchangeModule
    Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop
    $client='14d82eec-204b-4c2f-b7e8-296a70dab67e'
    $scope='https://graph.microsoft.com/Directory.Read.All https://graph.microsoft.com/User.ReadWrite.All https://graph.microsoft.com/User.EnableDisableAccount.All https://graph.microsoft.com/LicenseAssignment.ReadWrite.All offline_access openid profile'
    Write-Host 'Sign in with the Microsoft 365 administrator for this return to work.'
    $script:returnToken=Get-OperatorCloudToken $client $scope -LoginHint ([string]$job.CloudAdmin) -SelectAccount
    $script:returnExpires=[datetimeoffset]::MinValue
    function Renew-ReturnToken {
        $seconds=0L
        if(-not [long]::TryParse([string]$script:returnToken.expires_in,[ref]$seconds)){throw 'Microsoft returned no usable token lifetime.'}
        if($seconds -le 120 -and $script:returnToken.refresh_token){
            $script:returnToken=Invoke-RestMethod -Method Post -Uri 'https://login.microsoftonline.com/organizations/oauth2/v2.0/token' -Body @{client_id=$client;grant_type='refresh_token';refresh_token=$script:returnToken.refresh_token;scope=$scope} -TimeoutSec 60
            if(-not [long]::TryParse([string]$script:returnToken.expires_in,[ref]$seconds)){throw 'Microsoft returned no renewed lifetime.'}
        }
        if($seconds -le 120){throw 'Microsoft 365 sign-in expired. Retry the queued return to work.'}
        $script:returnExpires=[datetimeoffset]::UtcNow.AddSeconds($seconds)
    }
    Renew-ReturnToken
    function Invoke-ReturnGraph([string]$method,[string]$uri,$body=$null){
        if($uri -notmatch '^https://graph\.microsoft\.com/v1\.0/'){throw 'Unexpected Microsoft Graph endpoint.'}
        if($script:returnExpires -lt [datetimeoffset]::UtcNow.AddMinutes(2)){$script:returnToken.expires_in=0;Renew-ReturnToken}
        $p=@{Method=$method;Uri=$uri;Headers=@{Authorization='Bearer '+$script:returnToken.access_token};TimeoutSec=60;ErrorAction='Stop'}
        if($null -ne $body){$p.Body=$body|ConvertTo-Json -Depth 8 -Compress;$p.ContentType='application/json'}
        Invoke-RestMethod @p
    }
    $admin=Invoke-ReturnGraph 'Get' 'https://graph.microsoft.com/v1.0/me?$select=id,userPrincipalName'
    if(-not $admin.userPrincipalName -or [string]$admin.userPrincipalName -ine [string]$job.CloudAdmin){throw 'Sign in with the Microsoft 365 administrator specified in the return-to-work job.'}
    $state=$null
    if(Test-Path -LiteralPath $StatePath){$state=Get-Content -LiteralPath $StatePath -Raw|ConvertFrom-Json;if($state.JobId -ne $job.Id -or $state.ExpectedSid -ne $sid -or $state.Upn -ine $upn){throw 'Saved cloud selections belong to another identity.'}}
    $script:returnUserId=if($state){[string]$state.UserId}else{''}
    function Read-ReturnUser {
        $id=if($script:returnUserId){([guid]$script:returnUserId).ToString()}else{[uri]::EscapeDataString($upn)}
        $u=Invoke-ReturnGraph 'Get' ('https://graph.microsoft.com/v1.0/users/'+$id+'?$select=id,userPrincipalName,onPremisesSecurityIdentifier,onPremisesSyncEnabled,accountEnabled,usageLocation,assignedLicenses,licenseAssignmentStates')
        $parsed=[guid]::Empty
        if(-not [guid]::TryParse([string]$u.id,[ref]$parsed) -or $parsed -eq [guid]::Empty -or $u.userPrincipalName -ine $upn -or $u.onPremisesSecurityIdentifier -ne $sid -or $u.onPremisesSyncEnabled -ne $true -or ($script:returnUserId -and $u.id -ne $script:returnUserId)){throw 'The Microsoft 365 user does not match the returning AD account SID and UPN.'}
        $script:returnUserId=$parsed.ToString();return $u
    }
    $user=Read-ReturnUser;$result.UserId=$script:returnUserId
    $catalog=@();$next='https://graph.microsoft.com/v1.0/subscribedSkus'
    while($next){$page=Invoke-ReturnGraph 'Get' $next;$catalog+=@($page.value);$next=[string]$page.'@odata.nextLink'}
    if(-not $state -or $ReviewSelections){
        $priorMailboxGuid=if($state){[string]$state.ExchangeRecipientGuid}else{''}
        $suggestedSkus=if($state){@($state.SkuIds)}else{@($job.Access.SkuIds)}
        Add-Type -AssemblyName System.Windows.Forms
        $dialog=New-Object Windows.Forms.Form;$dialog.Text='Return to work — Choose licenses';$dialog.Width=760;$dialog.Height=440;$dialog.StartPosition='CenterScreen'
        $hint=New-Object Windows.Forms.Label;$hint.Text='Review the licenses to restore. Prior licenses are selected when recorded; otherwise E1 is suggested. Existing licenses are retained.';$hint.SetBounds(15,12,710,45)
        $picker=New-Object Windows.Forms.CheckedListBox;$picker.SetBounds(15,65,710,270);$picker.CheckOnClick=$true
        $products=@($catalog|Where-Object {$_.capabilityStatus -eq 'Enabled'}|Sort-Object skuPartNumber)
        foreach($sku in $products){$index=$picker.Items.Add(('{0} — available {1}' -f $sku.skuPartNumber,([int]$sku.prepaidUnits.enabled-[int]$sku.consumedUnits)));$checked=($suggestedSkus -contains [string]$sku.skuId) -or ($suggestedSkus.Count -eq 0 -and $sku.skuPartNumber -eq 'STANDARDPACK');$picker.SetItemChecked($index,$checked)}
        $ok=New-Object Windows.Forms.Button;$ok.Text='Continue';$ok.SetBounds(505,350,105,30);$ok.DialogResult='OK'
        $cancel=New-Object Windows.Forms.Button;$cancel.Text='Cancel';$cancel.SetBounds(620,350,105,30);$cancel.DialogResult='Cancel'
        $dialog.Controls.AddRange(@($hint,$picker,$ok,$cancel));$dialog.AcceptButton=$ok;$dialog.CancelButton=$cancel
        if($dialog.ShowDialog() -ne 'OK'){$dialog.Dispose();throw 'License selection canceled. Return to work remains queued.'}
        $selected=@(foreach($index in $picker.CheckedIndices){[string]$products[[int]$index].skuId});$dialog.Dispose()
        if($selected.Count -eq 0){throw 'Select a mailbox-capable license before restoring a regular user mailbox.'}
        $state=[ordered]@{JobId=[string]$job.Id;ExpectedSid=$sid;Upn=$upn;UserId=$script:returnUserId;SkuIds=$selected;DistributionIds=@();ExchangeRecipientGuid=$priorMailboxGuid;DistributionsSelected=$false}
        Save-ReturnJson $state $StatePath
    }
    $uri='https://graph.microsoft.com/v1.0/users/'+$script:returnUserId
    $user=Read-ReturnUser
    if(-not $user.usageLocation){Invoke-ReturnGraph 'Patch' $uri @{usageLocation='US'}|Out-Null}
    $add=@(foreach($sku in @($state.SkuIds)){
        if(@($catalog|Where-Object {[string]$_.skuId -eq [string]$sku -and $_.capabilityStatus -eq 'Enabled'}).Count -ne 1){throw ('Selected license is unavailable: '+$sku)}
        if(@($user.assignedLicenses|Where-Object {[string]$_.skuId -eq [string]$sku}).Count -eq 0){@{skuId=([guid]$sku).ToString()}}
    })
    if($add.Count){Invoke-ReturnGraph 'Post' ($uri+'/assignLicense') @{addLicenses=@($add);removeLicenses=@()}|Out-Null}
    $licenseVerified=$false
    for($attempt=0;$attempt -lt 12;$attempt++){
        $user=Read-ReturnUser;$missing=@($state.SkuIds|Where-Object {$selectedSku=[string]$_;@($user.licenseAssignmentStates|Where-Object {[string]$_.skuId -eq $selectedSku -and $_.state -eq 'Active' -and (-not $_.error -or $_.error -eq 'None')}).Count -eq 0})
        if(-not $missing.Count){$licenseVerified=$true;break};Start-Sleep -Seconds 5
    }
    if(-not $licenseVerified){throw 'License assignment is incomplete or still provisioning. Retry from the return-to-work queue.'}
    Confirm-ReturnStep 'Microsoft 365 licenses'
    $details=Invoke-ReturnGraph 'Get' ($uri+'/licenseDetails')
    $exchangePlans=@($details.value|ForEach-Object {$_.servicePlans}|Where-Object {$_.servicePlanName -match '^EXCHANGE_' -and $_.servicePlanName -notmatch 'FOUNDATION|ANALYTICS|ARCHIVE|ARCHIVING' -and $_.provisioningStatus -eq 'Success'})
    if(-not $exchangePlans.Count){throw 'An active Exchange Online service plan was not verified. Select/provision a mailbox-capable license, then retry.'}
    $user=Read-ReturnUser
    if($user.accountEnabled -ne $true){Invoke-ReturnGraph 'Patch' $uri @{accountEnabled=$true}|Out-Null}
    if((Read-ReturnUser).accountEnabled -ne $true){throw 'Microsoft 365 sign-in is not confirmed enabled. Wait for AD synchronization and retry.'}
    Confirm-ReturnStep 'Microsoft 365 sign-in'
    Write-Host 'Connect to Exchange Online to restore the mailbox and distribution lists.'
    $exoClient='fb78d390-0c51-40cd-8e17-fdbfab77341b';$exoScope='https://outlook.office365.com/.default offline_access openid profile'
    $exo=Get-OperatorCloudToken $exoClient $exoScope -LoginHint ([string]$job.CloudAdmin) -SelectAccount
    $seconds=0L;if(-not [long]::TryParse([string]$exo.expires_in,[ref]$seconds)){throw 'Exchange token lifetime is missing.'}
    if($seconds -le 120 -and $exo.refresh_token){$exo=Invoke-RestMethod -Method Post -Uri 'https://login.microsoftonline.com/organizations/oauth2/v2.0/token' -Body @{client_id=$exoClient;grant_type='refresh_token';refresh_token=$exo.refresh_token;scope=$exoScope} -TimeoutSec 60;$seconds=0L;$null=[long]::TryParse([string]$exo.expires_in,[ref]$seconds)}
    if($seconds -le 120){throw 'Exchange sign-in expired. Retry the queued return to work.'}
    $payload=$exo.access_token.Split('.')[1].Replace('-','+').Replace('_','/');switch($payload.Length%4){2{$payload+='=='}3{$payload+='='}}
    $claims=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload))|ConvertFrom-Json
    $account=@($claims.upn,$claims.unique_name,$claims.preferred_username)|Where-Object {$_}|Select-Object -First 1
    if(-not $account -or $account -ine [string]$job.CloudAdmin){throw 'The Exchange administrator does not match the reviewed return-to-work account. Retry sign-in.'}
    Connect-ExchangeOnline -AccessToken $exo.access_token -UserPrincipalName ([string]$job.CloudAdmin) -ShowBanner:$false -ErrorAction Stop|Out-Null
    if(-not @(Get-ConnectionInformation|Where-Object {$_.State -eq 'Connected' -and [string]$_.UserPrincipalName -ieq [string]$job.CloudAdmin}).Count){throw 'Exchange administrator connection was not verified.'}
    function Read-ReturnMailbox {
        $mailbox=Get-Mailbox -Identity $upn -ErrorAction Stop
        if([string]$mailbox.ExternalDirectoryObjectId -ine $script:returnUserId){throw 'Exchange mailbox does not match the verified Microsoft 365 user.'}
        $guid=([guid]$mailbox.Guid).ToString();if($state.ExchangeRecipientGuid -and $guid -ne [string]$state.ExchangeRecipientGuid){throw 'The mailbox identity changed. Review before retrying.'}
        if(-not $state.ExchangeRecipientGuid){$state.ExchangeRecipientGuid=$guid;Save-ReturnJson $state $StatePath}
        return $mailbox
    }
    $mailbox=Read-ReturnMailbox
    if($mailbox.RecipientTypeDetails -eq 'SharedMailbox'){Set-Mailbox -Identity $state.ExchangeRecipientGuid -Type Regular -ErrorAction Stop}
    elseif($mailbox.RecipientTypeDetails -ne 'UserMailbox'){throw 'The mailbox is neither a shared nor a regular user mailbox. Review its type manually.'}
    if((Read-ReturnMailbox).RecipientTypeDetails -ne 'UserMailbox'){throw 'Regular user mailbox conversion is not verified. Wait for provisioning and retry.'}
    Confirm-ReturnStep 'Regular user mailbox'
    Set-Mailbox -Identity $state.ExchangeRecipientGuid -HiddenFromAddressListsEnabled $false -ForwardingAddress $null -ForwardingSmtpAddress $null -DeliverToMailboxAndForward $false -ErrorAction Stop
    $mailbox=Read-ReturnMailbox
    if($mailbox.HiddenFromAddressListsEnabled -ne $false -or $mailbox.ForwardingAddress -or $mailbox.ForwardingSmtpAddress -or $mailbox.DeliverToMailboxAndForward){throw 'Mailbox address-list visibility or forwarding cleanup is not verified. A synchronized attribute may need AD authority.'}
    Set-MailboxAutoReplyConfiguration -Identity $state.ExchangeRecipientGuid -AutoReplyState Disabled -ErrorAction Stop
    if((Get-MailboxAutoReplyConfiguration -Identity $state.ExchangeRecipientGuid -ErrorAction Stop).AutoReplyState -ne 'Disabled'){throw 'Automatic reply removal was not verified.'}
    Confirm-ReturnStep 'Address lists, forwarding and automatic replies'
    $protocols=@{OWAEnabled=$true;ActiveSyncEnabled=$true;MAPIEnabled=$true}
    foreach($pair in @(@('OWA','OWAEnabled'),@('ActiveSync','ActiveSyncEnabled'),@('Imap','ImapEnabled'),@('Pop','PopEnabled'))){if($job.Access.Protocols.PSObject.Properties.Name -contains $pair[0]){$protocols[$pair[1]]=[bool]$job.Access.Protocols.($pair[0])}}
    Set-CASMailbox -Identity $state.ExchangeRecipientGuid @protocols -ErrorAction Stop
    $cas=Get-CASMailbox -Identity $state.ExchangeRecipientGuid -ErrorAction Stop
    foreach($name in $protocols.Keys){if([bool]$cas.$name -ne [bool]$protocols[$name]){throw ('Mailbox protocol not verified: '+$name)}}
    Confirm-ReturnStep 'Mailbox access protocols'
    if($job.RemoveManagerAccess){
        foreach($grant in @($job.Access.ManagerGrants)){
            $null=Read-ReturnMailbox
            if($grant.Right -eq 'FullAccess'){
                $existing=@(Get-MailboxPermission -Identity $state.ExchangeRecipientGuid -User $grant.Manager -ErrorAction Stop|Where-Object {$_.AccessRights -contains 'FullAccess' -and -not $_.IsInherited -and -not $_.Deny})
                if($existing.Count){Remove-MailboxPermission -Identity $state.ExchangeRecipientGuid -User $grant.Manager -AccessRights FullAccess -Confirm:$false -ErrorAction Stop}
                if(@(Get-MailboxPermission -Identity $state.ExchangeRecipientGuid -User $grant.Manager -ErrorAction Stop|Where-Object {$_.AccessRights -contains 'FullAccess' -and -not $_.Deny}).Count){throw 'Manager FullAccess removal is not verified.'}
            }elseif($grant.Right -eq 'SendAs'){
                if(@(Get-RecipientPermission -Identity $state.ExchangeRecipientGuid -Trustee $grant.Manager -ErrorAction Stop).Count){Remove-RecipientPermission -Identity $state.ExchangeRecipientGuid -Trustee $grant.Manager -AccessRights SendAs -Confirm:$false -ErrorAction Stop}
                if(@(Get-RecipientPermission -Identity $state.ExchangeRecipientGuid -Trustee $grant.Manager -ErrorAction Stop).Count){throw 'Manager SendAs removal is not verified.'}
            }else{throw 'Unsupported manager permission in the saved plan.'}
        }
        Confirm-ReturnStep 'Reviewed manager mailbox grants removed'
    }
    if(-not $state.DistributionsSelected){
        $lists=@(Get-DistributionGroup -ResultSize Unlimited -ErrorAction Stop|Where-Object {$_.IsDirSynced -eq $false -and $_.RecipientTypeDetails -in @('MailUniversalDistributionGroup','MailNonUniversalGroup')}|Sort-Object DisplayName)
        Add-Type -AssemblyName System.Windows.Forms
        $dialog=New-Object Windows.Forms.Form;$dialog.Text='Return to work — Distribution lists';$dialog.Width=850;$dialog.Height=480;$dialog.StartPosition='CenterScreen'
        $hint=New-Object Windows.Forms.Label;$hint.Text='Choose cloud distribution lists. Recorded memberships and Contoso All Staff are suggested. AD-synchronized lists are restored through the reviewed AD groups.';$hint.SetBounds(15,12,800,45)
        $picker=New-Object Windows.Forms.CheckedListBox;$picker.SetBounds(15,65,800,310);$picker.CheckOnClick=$true
        foreach($list in $lists){$i=$picker.Items.Add(('{0} ({1})' -f $list.DisplayName,$list.PrimarySmtpAddress));$old=@($job.Access.Distributions|Where-Object {$_.Smtp -ieq [string]$list.PrimarySmtpAddress});if($old.Count -and $old[0].Guid -and [string]$list.Guid -ine [string]$old[0].Guid){throw 'A prior distribution-list identity changed. Review before restoring.'};$picker.SetItemChecked($i,($old.Count -gt 0 -or [string]$list.PrimarySmtpAddress -ieq 'exampleallstaff@contoso.example'))}
        foreach($old in @($job.Access.Distributions)){if(@($lists|Where-Object {[string]$_.PrimarySmtpAddress -ieq [string]$old.Smtp}).Count -ne 1){throw ('A prior cloud list is missing or is now synchronized. Review in AD: '+$old.Smtp)}}
        $ok=New-Object Windows.Forms.Button;$ok.Text='Continue';$ok.SetBounds(595,392,105,30);$ok.DialogResult='OK'
        $cancel=New-Object Windows.Forms.Button;$cancel.Text='Cancel';$cancel.SetBounds(710,392,105,30);$cancel.DialogResult='Cancel'
        $dialog.Controls.AddRange(@($hint,$picker,$ok,$cancel));$dialog.AcceptButton=$ok;$dialog.CancelButton=$cancel
        if($dialog.ShowDialog() -ne 'OK'){$dialog.Dispose();throw 'Distribution selection canceled. Return to work remains queued.'}
        $state.DistributionIds=@(foreach($index in $picker.CheckedIndices){([guid]$lists[[int]$index].Guid).ToString()});$state.DistributionsSelected=$true;$dialog.Dispose();Save-ReturnJson $state $StatePath
    }
    foreach($groupId in @($state.DistributionIds)){
        $group=Get-DistributionGroup -Identity ([guid]$groupId).ToString() -ErrorAction Stop
        if($group.IsDirSynced -ne $false -or $group.RecipientTypeDetails -notin @('MailUniversalDistributionGroup','MailNonUniversalGroup')){throw 'Selected cloud distribution list changed type or authority.'}
        $recipient=Read-ReturnMailbox;$dn=([string]$recipient.DistinguishedName).Replace("'","''");$smtp=([string]$group.PrimarySmtpAddress).Replace("'","''")
        $filter="PrimarySmtpAddress -eq '$smtp' -and Members -eq '$dn'"
        if(-not @(Get-DistributionGroup -Filter $filter -ErrorAction Stop).Count){Add-DistributionGroupMember -Identity ([guid]$groupId).ToString() -Member $state.ExchangeRecipientGuid -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop}
        if(-not @(Get-DistributionGroup -Filter $filter -ErrorAction Stop|Where-Object {[string]$_.Guid -ieq [string]$groupId}).Count){throw ('Distribution membership not yet verified: '+$group.PrimarySmtpAddress)}
    }
    foreach($smtp in @($job.Groups|Where-Object {$_.Mail}|Select-Object -ExpandProperty Mail -Unique)){
        $group=Get-DistributionGroup -Identity $smtp -ErrorAction Stop
        if($group.IsDirSynced -eq $true){$recipient=Read-ReturnMailbox;$dn=([string]$recipient.DistinguishedName).Replace("'","''");$address=([string]$group.PrimarySmtpAddress).Replace("'","''");if(-not @(Get-DistributionGroup -Filter "PrimarySmtpAddress -eq '$address' -and Members -eq '$dn'" -ErrorAction Stop).Count){throw ('AD distribution membership awaits synchronization: '+$smtp+'. Push a delta sync or wait, then retry.')}}
    }
    Confirm-ReturnStep 'Distribution lists'
    $result.Status='Verified';$result.VerifiedAtUtc=[datetimeoffset]::UtcNow.ToString('o');Save-ReturnJson $result $ResultPath
    Write-Host 'All selected cloud return-to-work actions were verified.'
    exit 0
} catch {
    $result.Error=[string]$_.Exception.Message;Save-ReturnJson $result $ResultPath
    Write-Host ('Return to work is incomplete: '+$result.Error)
    exit 1
} finally {
    try{Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue|Out-Null}catch{}
    $script:returnToken=$null;$exo=$null
}


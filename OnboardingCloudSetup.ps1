#Requires -Version 5.1
param(
    [Parameter(Mandatory=$true)][string]$UserPrincipalName,
    [Parameter(Mandatory=$true)][ValidatePattern('^S-1-5-21-[0-9-]+$')][string]$ExpectedSid,
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Z]{2}$')][string]$UsageLocation,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{32}$')][string]$RunId,
    [Parameter(Mandatory=$true)][string]$ResultPath,
    [Parameter(Mandatory=$true)][string]$StatePath,
    [switch]$NoLicenseRequired,
    [string]$ExpectedAdminUpn='',
    [string]$ApplicationConfiguration='',
    [string]$RequestedProduct='STANDARDPACK'
)
$ErrorActionPreference='Stop'
$result=[ordered]@{RunId=$RunId;UserPrincipalName=$UserPrincipalName;ExpectedSid=$ExpectedSid;UserId='';UsageLocation=$UsageLocation;UsageVerified=$false;LicenseVerified=$false;NoLicenseRequired=[bool]$NoLicenseRequired;Product='';SkuId='';VerifiedAtUtc='';Error=''}
function Save-Json($value,[string]$path) {
    $temporary=$path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try {
        $value | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $temporary -Encoding UTF8
        if([IO.File]::Exists($path)){
            [IO.File]::Replace($temporary,$path,[System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temporary,$path)
        }
    } finally { if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force} }
}
try {
    if($UserPrincipalName -notmatch '^[^\s@]+@contoso\.example$'){throw 'A Contoso user principal name is required.'}
    $helper=Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
    $signature=Get-AuthenticodeSignature -LiteralPath $helper
    if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Invalid operator identity helper signature. Update Inventory Manager.'}
    . $helper
    if($ApplicationConfiguration){Write-Host 'Preparing Microsoft 365 setup automatically.'}
    else{Write-Host 'Sign in to Microsoft 365 to choose and assign the onboarding license.'}
    $client='14d82eec-204b-4c2f-b7e8-296a70dab67e'
    $scope='https://graph.microsoft.com/Directory.Read.All https://graph.microsoft.com/User.ReadWrite.All https://graph.microsoft.com/LicenseAssignment.ReadWrite.All offline_access openid profile'
    $application=$null
    if($ApplicationConfiguration){
        $appHelper=Join-Path $PSScriptRoot 'OnboardingApplication.ps1'
        $appSignature=Get-AuthenticodeSignature -LiteralPath $appHelper
        if($appSignature.Status -ne 'Valid' -or $appSignature.SignerCertificate.Thumbprint -ne $signature.SignerCertificate.Thumbprint){throw 'Invalid onboarding application helper signature.'}
        . $appHelper
        $application=Get-OnboardingApplicationConfiguration $ApplicationConfiguration
        $script:cloudToken=Get-OnboardingApplicationToken $application
    } else {
        $script:cloudToken=Get-OperatorCloudToken $client $scope -LoginHint $ExpectedAdminUpn -SelectAccount
    }
    function Renew-CloudToken {
        if($application -and $script:cloudToken.expires_in -le 120){$script:cloudToken=Get-OnboardingApplicationToken $application}
        $seconds=0L
        if(-not [long]::TryParse([string]$script:cloudToken.expires_in,[ref]$seconds)){throw 'Microsoft returned no readable token lifetime.'}
        if($seconds -le 120 -and $script:cloudToken.refresh_token){
            $script:cloudToken=Invoke-RestMethod -Method Post -Uri 'https://login.microsoftonline.com/organizations/oauth2/v2.0/token' -Body @{client_id=$client;grant_type='refresh_token';refresh_token=$script:cloudToken.refresh_token;scope=$scope} -TimeoutSec 60
            if(-not [long]::TryParse([string]$script:cloudToken.expires_in,[ref]$seconds)){throw 'Microsoft returned no renewed token lifetime.'}
        }
        if($seconds -le 120){throw 'Microsoft sign-in has no usable lifetime. Retry this queued onboarding.'}
        $script:tokenExpires=[datetimeoffset]::UtcNow.AddSeconds($seconds)
    }
    Renew-CloudToken
    function Invoke-Cloud([string]$method,[string]$uri,$body=$null) {
        if($uri -notmatch '^https://graph\.microsoft\.com/v1\.0/'){throw 'Unexpected Microsoft Graph endpoint.'}
        if($script:tokenExpires -lt [datetimeoffset]::UtcNow.AddMinutes(2)){
            # Force one refresh before issuing the next request; never replay a mutation.
            $script:cloudToken.expires_in=0
            Renew-CloudToken
        }
        $params=@{Method=$method;Uri=$uri;Headers=@{Authorization='Bearer '+$script:cloudToken.access_token};TimeoutSec=60;ErrorAction='Stop'}
        if($null -ne $body){$params.Body=($body|ConvertTo-Json -Depth 8 -Compress);$params.ContentType='application/json'}
        Invoke-RestMethod @params
    }
    if(!$application){
    $admin=Invoke-Cloud 'Get' 'https://graph.microsoft.com/v1.0/me?$select=id,userPrincipalName'
    if(-not $admin.userPrincipalName -or ($ExpectedAdminUpn -and [string]$admin.userPrincipalName -ine $ExpectedAdminUpn)){throw 'The Microsoft 365 account does not match the selected administrator. Retry and choose the requested account. No cloud change was made.'}
    Write-Host ('Microsoft 365 administrator verified: '+[string]$admin.userPrincipalName)
    } else {Write-Host 'Central Microsoft 365 application authenticated.'}
    $script:cloudUserId=''
    $state=$null
    if(Test-Path -LiteralPath $StatePath){
        $state=Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
        if($state.UserPrincipalName -ine $UserPrincipalName -or $state.ExpectedSid -ne $ExpectedSid -or $state.UsageLocation -ne $UsageLocation -or [bool]$state.NoLicenseRequired -ne [bool]$NoLicenseRequired){throw 'Saved cloud setup identity/settings differ from this queue entry. Review before retrying.'}
        if($state.AwaitingSync -is [bool] -and $state.AwaitingSync -and $state.UserId -ceq ''){
            Write-Host 'Resuming the saved onboarding choice.'
        } else {
            $parsed=[guid]::Empty
            if(-not [guid]::TryParse([string]$state.UserId,[ref]$parsed) -or $parsed -eq [guid]::Empty){throw 'Invalid saved cloud user identity.'}
            $script:cloudUserId=$parsed.ToString()
        }
    }
    function Read-CloudUser {
        $identity=if($script:cloudUserId){$script:cloudUserId}else{[uri]::EscapeDataString($UserPrincipalName)}
        $u=Invoke-Cloud 'Get' ('https://graph.microsoft.com/v1.0/users/'+$identity+'?$select=id,userPrincipalName,onPremisesSecurityIdentifier,onPremisesSyncEnabled,usageLocation,assignedLicenses,licenseAssignmentStates')
        $id=[guid]::Empty
        if(-not [guid]::TryParse([string]$u.id,[ref]$id) -or $id -eq [guid]::Empty -or
            $u.userPrincipalName -ine $UserPrincipalName -or $u.onPremisesSecurityIdentifier -ne $ExpectedSid -or $u.onPremisesSyncEnabled -ne $true -or
            ($script:cloudUserId -and $id.ToString() -ne $script:cloudUserId)){throw 'The cloud account does not match the queued AD account SID/UPN. No cloud change was made.'}
        $script:cloudUserId=$id.ToString()
        return $u
    }
    function Find-SyncedUser {
        try {return Read-CloudUser} catch {
            $status=0
            if($_.Exception.Response){$status=[int]$_.Exception.Response.StatusCode}
            if($status -ne 404){throw}
            return $null
        }
    }
    function Get-LicenseCatalog {
        $next='https://graph.microsoft.com/v1.0/subscribedSkus'
        while($next){$page=Invoke-Cloud 'Get' $next;$page.value;$next=[string]$page.'@odata.nextLink'}
    }
    $user=Find-SyncedUser
    if(-not $state){
        $state=[ordered]@{UserPrincipalName=$UserPrincipalName;ExpectedSid=$ExpectedSid;UserId=$script:cloudUserId;AwaitingSync=(!$user);UsageLocation=$UsageLocation;NoLicenseRequired=[bool]$NoLicenseRequired;Product='';SkuId=''}
        if(-not $NoLicenseRequired){
            $catalog=@(Get-LicenseCatalog)
            if($application){
                $choices=@($catalog|Where-Object {$_.skuPartNumber -ceq $RequestedProduct -and $_.appliesTo -eq 'User' -and $_.capabilityStatus -eq 'Enabled'})
                if($choices.Count -ne 1){throw 'The requested onboarding license is unavailable. Administrator review is required.'}
                $state.Product=[string]$choices[0].skuPartNumber;$state.SkuId=[string]$choices[0].skuId
            } else {
            Add-Type -AssemblyName System.Windows.Forms
            $dialog=New-Object Windows.Forms.Form
            $dialog.Text='Choose onboarding license - '+$UserPrincipalName
            $dialog.Size=New-Object Drawing.Size(740,400)
            $dialog.StartPosition='CenterScreen';$dialog.TopMost=$true
            $note=New-Object Windows.Forms.Label
            $note.Text='Choose a license now. Onboarding saves your choice and applies it once Microsoft 365 can see this account. Office 365 E1 is selected by default when available.'
            $note.Dock='Top';$note.Height=48
            $list=New-Object Windows.Forms.ListBox
            $list.Dock='Fill';$list.HorizontalScrollbar=$true
            $options=@($catalog | Where-Object {$_.appliesTo -eq 'User' -and $_.capabilityStatus -eq 'Enabled'} | Sort-Object skuPartNumber)
            foreach($sku in $options){
                $available=[int]$sku.prepaidUnits.enabled-[int]$sku.consumedUnits
                $already=@($user.assignedLicenses|Where-Object {$_.skuId -eq $sku.skuId}).Count -gt 0
                $name=if($sku.skuPartNumber -eq 'STANDARDPACK'){'Office 365 E1'}else{[string]$sku.skuPartNumber}
                [void]$list.Items.Add(('{0} | available: {1}{2}' -f $name,$available,$(if($already){' | already assigned'}else{''})))
                if($sku.skuPartNumber -eq 'STANDARDPACK'){$list.SelectedIndex=$list.Items.Count-1}
            }
            $bar=New-Object Windows.Forms.FlowLayoutPanel;$bar.Dock='Bottom';$bar.Height=45
            $ok=New-Object Windows.Forms.Button;$ok.Text='Use selected license';$ok.AutoSize=$true
            $cancel=New-Object Windows.Forms.Button;$cancel.Text='Cancel';$cancel.DialogResult='Cancel'
            $ok.Add_Click({
                if($list.SelectedIndex -lt 0){[void][Windows.Forms.MessageBox]::Show('Select a license product, or cancel to leave onboarding queued.');return}
                $chosen=$options[$list.SelectedIndex]
                $already=@($user.assignedLicenses|Where-Object {$_.skuId -eq $chosen.skuId}).Count -gt 0
                if(-not $already -and ([int]$chosen.prepaidUnits.enabled-[int]$chosen.consumedUnits) -le 0){[void][Windows.Forms.MessageBox]::Show('No seats available for this product. Choose another product or cancel.');return}
                $dialog.DialogResult='OK'
            })
            [void]$bar.Controls.Add($ok);[void]$bar.Controls.Add($cancel)
            $dialog.Controls.Add($list);$dialog.Controls.Add($note);$dialog.Controls.Add($bar)
            $dialog.AcceptButton=$ok;$dialog.CancelButton=$cancel
            if($dialog.ShowDialog() -ne 'OK'){$dialog.Dispose();throw 'License selection canceled; onboarding remains queued.'}
            $chosen=$options[$list.SelectedIndex]
            $state.Product=[string]$chosen.skuPartNumber;$state.SkuId=[string]$chosen.skuId
            $dialog.Dispose()
            }
        }
        # The local selection survives a timeout or cancellation while the AD account syncs.
        Save-Json $state $StatePath
    }
    $result.Product=[string]$state.Product;$result.SkuId=[string]$state.SkuId
    if(-not $NoLicenseRequired){Write-Host ('Selected onboarding license: '+$state.Product+' ('+$state.SkuId+'). Existing assignments are checked before writing.')}
    for($attempt=0;!$user -and $attempt -lt 180;$attempt++){
        if($attempt % 6 -eq 0){Write-Host 'Waiting for the AD account to appear in Microsoft 365. Onboarding will continue automatically when it appears.'}
        if($attempt -gt 0){Start-Sleep -Seconds 5}
        $user=Find-SyncedUser
    }
    if(!$user){throw 'The account is still synchronizing. Your settings are saved. Retry this onboarding after synchronization.'}
    if($state.AwaitingSync){
        $state.UserId=$script:cloudUserId
        $state.AwaitingSync=$false
        Save-Json $state $StatePath
    }
    $result.UserId=$script:cloudUserId
    $user=Read-CloudUser
    if($user.usageLocation -and $user.usageLocation -ne $UsageLocation){throw 'Existing usage country differs from the onboarding selection. Review it before retrying.'}
    if($user.usageLocation -ne $UsageLocation){
        Write-Host ('Setting usage country to '+$UsageLocation+' for '+$UserPrincipalName+'.')
        Invoke-Cloud 'Patch' ('https://graph.microsoft.com/v1.0/users/'+$script:cloudUserId) @{usageLocation=$UsageLocation} | Out-Null
    }
    $user=Read-CloudUser
    if($user.usageLocation -ne $UsageLocation){throw 'Usage country was not confirmed after saving. Licensing has not been attempted.'}
    $result.UsageVerified=$true
    Write-Host ('Usage country verified: '+$UsageLocation+'.')
    if(-not $NoLicenseRequired){
        $skuId=[guid]::Empty
        if(-not [guid]::TryParse([string]$state.SkuId,[ref]$skuId) -or $skuId -eq [guid]::Empty){throw 'Saved license SKU is invalid.'}
        $skuMatches=@(Get-LicenseCatalog | Where-Object {$_.skuId -eq $skuId.ToString() -and $_.skuPartNumber -eq $state.Product -and $_.appliesTo -eq 'User' -and $_.capabilityStatus -eq 'Enabled'})
        if($skuMatches.Count -ne 1){throw 'Selected license is no longer an enabled tenant product; onboarding remains queued.'}
        $already=@($user.assignedLicenses|Where-Object {$_.skuId -eq $skuId.ToString()}).Count -gt 0
        if(-not $already){
            if(([int]$skuMatches[0].prepaidUnits.enabled-[int]$skuMatches[0].consumedUnits) -le 0){throw 'No seats available for the selected license. Existing onboarding remains saved; retry when a seat is available.'}
            Write-Host ('Assigning '+$state.Product+' to '+$UserPrincipalName+'.')
            $writeError=''
            try { Invoke-Cloud 'Post' ('https://graph.microsoft.com/v1.0/users/'+$script:cloudUserId+'/assignLicense') @{addLicenses=@(@{skuId=$skuId.ToString();disabledPlans=@()});removeLicenses=@()} | Out-Null }
            catch {$writeError=$_.Exception.Message}
        }
        for($i=0;$i -lt 12;$i++){
            $user=Read-CloudUser
            $assigned=@($user.assignedLicenses|Where-Object {$_.skuId -eq $skuId.ToString()})
            $states=@($user.licenseAssignmentStates|Where-Object {$_.skuId -eq $skuId.ToString()})
            if($assigned.Count -eq 1 -and @($states|Where-Object {$_.state -eq 'Active' -and (-not $_.error -or $_.error -eq 'None')}).Count -gt 0){$result.LicenseVerified=$true;break}
            if(@($states|Where-Object {$_.error -and $_.error -ne 'None'}).Count -gt 0){throw ('Microsoft reports a license assignment error: '+(($states|ForEach-Object {$_.error}) -join ', '))}
            if($i -lt 11){Start-Sleep -Seconds 5}
        }
        if(-not $result.LicenseVerified){throw ('License assignment is not verified yet. Retry checks existing membership before any write. '+$writeError)}
        Write-Host ('License assignment verified: '+$state.Product+'.')
    }
    $result.VerifiedAtUtc=[datetimeoffset]::UtcNow.ToString('o')
    Save-Json $result $ResultPath
    exit 0
} catch {
    $result.Error=$_.Exception.Message
    $result.VerifiedAtUtc=[datetimeoffset]::UtcNow.ToString('o')
    Save-Json $result $ResultPath
    Write-Host ('Cloud setup incomplete: '+$result.Error)
    exit 1
} finally {
    $script:cloudToken=$null
}


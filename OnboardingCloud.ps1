#Requires -Version 5.1
param(
    [Parameter(Mandatory=$true)][string]$UserPrincipalName,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{32}$')][string]$RunId,
    [Parameter(Mandatory=$true)][string]$ResultPath,
    [string]$ExpectedAdminUpn='',
    [string]$ApplicationConfiguration='',
    [Parameter(Mandatory=$true)][guid]$ExpectedCloudUserId,
    [switch]$NoLicenseRequired
)

function Invoke-OnboardingDistributionMembership {
    param([Parameter(Mandatory=$true)][string]$UserPrincipalName,[string]$CloudUserId='',[switch]$NoLicenseRequired)
    $distribution='exampleallstaff@contoso.example'
    if($UserPrincipalName -notmatch '^[^\s@]+@contoso\.example$'){throw 'A Contoso user principal name is required.'}
    function Assert-StaffGroup($group) {
        $parsed=[guid]::Empty
        if(-not $group -or [string]$group.PrimarySmtpAddress -ine $distribution -or
            -not [guid]::TryParse([string]$group.Guid,[ref]$parsed) -or $parsed -eq [guid]::Empty){throw 'The resolved staff group identity could not be verified.'}
        if($null -eq $group.IsDirSynced -or [string]$group.IsDirSynced -ine 'False'){throw 'The staff list must be confirmed cloud-managed; synchronized or unknown lists cannot be changed here.'}
        if([string]$group.RecipientTypeDetails -notin @('MailUniversalDistributionGroup','MailNonUniversalGroup')){throw 'The staff list must be a static distribution group.'}
    }
    $group=Get-DistributionGroup -Identity $distribution -ErrorAction Stop
    Assert-StaffGroup $group
    $groupGuid=([guid]$group.Guid).ToString()
    $recipient=$null
    $parsedCloudId=[guid]::Empty
    if($CloudUserId -and (-not [guid]::TryParse($CloudUserId,[ref]$parsedCloudId) -or $parsedCloudId -eq [guid]::Empty)){throw 'Invalid verified cloud user identity.'}
    $recipientFilter=if($CloudUserId){"ExternalDirectoryObjectId -eq '$parsedCloudId'"}else{"EmailAddresses -eq 'smtp:$($UserPrincipalName.Replace("'","''"))'"}
    $attempts=if($NoLicenseRequired){3}else{180}
    for($i=0;$i -lt $attempts;$i++){
        $matches=@(Get-Recipient -Filter $recipientFilter -ResultSize 2 -ErrorAction Stop)
        if($matches.Count -gt 1){throw 'Exchange returned more than one matching recipient.'}
        if($matches.Count -eq 1){$recipient=$matches[0];break}
        if($i -lt ($attempts-1)){Write-Host 'Waiting for an Exchange mail recipient for All Staff membership; checking again in 5 seconds...';Start-Sleep -Seconds 5}
    }
    if(-not $recipient -and $NoLicenseRequired){throw 'Exchange has no mail recipient for this user, and this onboarding skipped licensing. For a company mailbox, choose Choose license in the onboarding window and assign an Exchange-enabled product such as Office 365 E1, then retry. An unlicensed mail user needs an existing external email destination configured separately. All Staff membership has not been added; onboarding remains queued.'}
    if($recipient -and $CloudUserId -and [string]$recipient.ExternalDirectoryObjectId -ine $CloudUserId){throw 'Exchange recipient does not match the verified Entra user. No membership change was made.'}
    $recipientGuid=[guid]::Empty
    if(-not $recipient -or -not $recipient.DistinguishedName -or -not [guid]::TryParse([string]$recipient.Guid,[ref]$recipientGuid) -or $recipientGuid -eq [guid]::Empty){throw 'The new user is not available with a verified Exchange identity yet. AD onboarding is saved; retry after synchronization/provisioning.'}
    $dn=([string]$recipient.DistinguishedName).Replace("'","''")
    $filter="PrimarySmtpAddress -eq '$distribution' -and Members -eq '$dn'"
    function Test-StaffMembership {
        $found=@(Get-DistributionGroup -Filter $filter -ErrorAction Stop)
        if($found.Count -gt 1 -or ($found.Count -eq 1 -and [string]$found[0].Guid -ine $groupGuid)){throw 'The membership readback returned an unexpected group identity.'}
        return ($found.Count -eq 1)
    }
    $outcome='AlreadyMember'
    $writeAttempted=$false
    if(-not (Test-StaffMembership)){
        $freshGroup=Get-DistributionGroup -Identity $groupGuid -ErrorAction Stop
        Assert-StaffGroup $freshGroup
        if([string]$freshGroup.Guid -ine $groupGuid){throw 'The staff list identity changed before the write.'}
        $freshRecipient=Get-Recipient -Identity $recipientGuid.ToString() -ErrorAction Stop
        if([string]$freshRecipient.Guid -ine $recipientGuid.ToString() -or [string]$freshRecipient.DistinguishedName -ine [string]$recipient.DistinguishedName -or
            ($CloudUserId -and [string]$freshRecipient.ExternalDirectoryObjectId -ine $CloudUserId) -or
            (-not $CloudUserId -and @($freshRecipient.EmailAddresses | Where-Object { [string]$_ -ieq "smtp:$UserPrincipalName" }).Count -ne 1)){throw 'The recipient identity or email changed before the write.'}
        Write-Host "Adding $UserPrincipalName to $distribution..."
        if(!(Get-Command Add-DistributionGroupMember -ErrorAction Stop).Parameters.ContainsKey('BypassSecurityGroupManagerCheck')){
            throw 'This Exchange administrator does not have the All Staff membership permission required by this command. Continue onboarding with a different Exchange administrator; no membership change was attempted.'
        }
        $writeAttempted=$true
        $writeError=$null
        try { Add-DistributionGroupMember -Identity $groupGuid -Member $recipientGuid.ToString() -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop | Out-Null }
        catch { $writeError=$_.Exception.Message }
        $verified=$false
        for($i=0;$i -lt 6;$i++){
            if(Test-StaffMembership){$verified=$true;break}
            if($i -lt 5){Start-Sleep -Seconds 5}
        }
        if(-not $verified){
            if($writeError){throw "Exchange addition failed and membership was not confirmed: $writeError"}
            throw 'Exchange accepted the addition, but membership could not be verified. Verify membership or retry; existing members are checked first.'
        }
        $outcome=if($writeError){'VerifiedAfterWriteError'}else{'Added'}
    }
    Write-Host "Verified membership in $distribution ($outcome)."
    return [pscustomobject]@{UserPrincipalName=$UserPrincipalName;CloudUserId=$CloudUserId;DistributionSmtp=$distribution;MembershipVerified=$true;RecipientGuid=$recipientGuid.ToString();GroupGuid=$groupGuid;Outcome=$outcome;WriteAttempted=$writeAttempted;VerifiedAtUtc=[datetimeoffset]::UtcNow.ToString('o')}
}

$ErrorActionPreference='Stop'
try {
    # Verify the signed identity helper before loading its authentication code.
    $operatorHelper=Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
    $operatorSignature=Get-AuthenticodeSignature -LiteralPath $operatorHelper
    if($operatorSignature.Status -ne 'Valid' -or $operatorSignature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'The operator identity helper signature is invalid. Update Inventory Manager.'}
    . $operatorHelper
    Ensure-OperatorExchangeModule -NonInteractive:([bool]$ApplicationConfiguration)
    Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop
    if($ApplicationConfiguration){
        $appHelper=Join-Path $PSScriptRoot 'OnboardingApplication.ps1'
        $appSignature=Get-AuthenticodeSignature -LiteralPath $appHelper
        if($appSignature.Status -ne 'Valid' -or $appSignature.SignerCertificate.Thumbprint -ne $operatorSignature.SignerCertificate.Thumbprint){throw 'Invalid onboarding application helper signature.'}
        . $appHelper
        $app=Get-OnboardingApplicationConfiguration $ApplicationConfiguration
        Connect-ExchangeOnline -AppId $app.ClientId -Organization $app.Organization -Certificate $app.Certificate -ShowBanner:$false -ErrorAction Stop | Out-Null
        if(!@(Get-ConnectionInformation | Where-Object State -eq 'Connected').Count){throw 'Central Exchange connection was not established.'}
        Write-Host 'Central Exchange application authenticated.'
    } else {
    Write-Host 'Sign in with an Exchange administrator account in the sign-in window.'
    # Establish EXO at script scope. Reimporting tmpEXO modules after a function-scoped
    # connection can discard the connection context used by the recipient commands.
    $client='fb78d390-0c51-40cd-8e17-fdbfab77341b'
    $scope='https://outlook.office365.com/.default offline_access openid profile'
    $token=Get-OperatorCloudToken $client $scope -LoginHint $ExpectedAdminUpn -SelectAccount
    $seconds=0L
    if(-not [long]::TryParse([string]$token.expires_in,[ref]$seconds)){throw 'Microsoft returned no Exchange token lifetime.'}
    if($seconds -ge 0 -and $seconds -le 120 -and $token.refresh_token){
        Write-Host 'Microsoft returned a short Exchange lifetime. Requesting one fresh token before connecting...'
        $token=Invoke-RestMethod -Method Post -Uri 'https://login.microsoftonline.com/organizations/oauth2/v2.0/token' -Body @{client_id=$client;grant_type='refresh_token';refresh_token=$token.refresh_token;scope=$scope} -ErrorAction Stop
        if(-not [long]::TryParse([string]$token.expires_in,[ref]$seconds)){throw 'Renewed Exchange lifetime was not readable.'}
    }
    if($seconds -le 120){throw 'Exchange sign-in has no usable remaining lifetime. This onboarding stays queued.'}
    $payload=$token.access_token.Split('.')[1].Replace('-','+').Replace('_','/');switch($payload.Length%4){2{$payload+='=='}3{$payload+='='}}
    $claims=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload)) | ConvertFrom-Json
    $account=@($claims.upn,$claims.unique_name,$claims.preferred_username) | Where-Object {$_} | Select-Object -First 1
    if(-not $account){throw 'Could not identify the Exchange administrator.'}
    if($ExpectedAdminUpn -and $account -ine $ExpectedAdminUpn){throw 'The Exchange sign-in does not match the selected Microsoft 365 administrator. Retry and choose the requested account. No membership change was made.'}
    Connect-ExchangeOnline -AccessToken $token.access_token -UserPrincipalName $account -ShowBanner:$false -ErrorAction Stop | Out-Null
    if(-not @(Get-ConnectionInformation -ErrorAction Stop | Where-Object {$_.State -eq 'Connected' -and [string]$_.UserPrincipalName -ieq $account}).Count){throw 'Exchange returned no confirmed connection for the administrator.'}
    Write-Host "Exchange connection verified for $account."
    }
    foreach($command in @('Get-Recipient','Get-DistributionGroup','Add-DistributionGroupMember')){Get-Command $command -ErrorAction Stop | Out-Null}
    if($ExpectedCloudUserId -eq [guid]::Empty){throw 'A verified Entra user identity is required.'}
    $result=Invoke-OnboardingDistributionMembership -UserPrincipalName $UserPrincipalName -CloudUserId $ExpectedCloudUserId.ToString() -NoLicenseRequired:$NoLicenseRequired
    $result | Add-Member -NotePropertyName RunId -NotePropertyValue $RunId
    $result | Add-Member -NotePropertyName Status -NotePropertyValue 'Verified'
    $temporary="$ResultPath.tmp"
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $temporary -Encoding UTF8 -ErrorAction Stop
    Move-Item -LiteralPath $temporary -Destination $ResultPath -Force -ErrorAction Stop
    exit 0
} catch {
    Write-Host "Cloud membership incomplete: $($_.Exception.Message)"
    exit 1
} finally {
    if(Get-Command Disconnect-ExchangeOnline -ErrorAction SilentlyContinue){Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue}
}



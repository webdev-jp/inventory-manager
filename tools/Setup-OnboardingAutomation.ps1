#Requires -Version 5.1
param([string]$SourceFolder=(Split-Path -Parent $PSScriptRoot),
    [string]$DataFolder='\\fileserver.example.test\IT-Apps\InventoryAppData')
$ErrorActionPreference='Stop'
$taskName='Inventory Manager Onboarding'
$server='SYNC-SERVER'
$remoteRoot='C:\ProgramData\Contoso\Onboarding'
$operatorHelper=Join-Path $SourceFolder 'OperatorIdentity.ps1'
$signer='6D786FF0381BD59A3969E028C0910F0BB49D50F9'
foreach($name in 'OperatorIdentity.ps1','OnboardingApplication.ps1','OnboardingWorker.ps1','OnboardingCloudSetup.ps1','OnboardingCloud.ps1'){
    $signature=Get-AuthenticodeSignature -LiteralPath (Join-Path $SourceFolder $name)
    if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $signer){throw "Invalid deployment script signature: $name"}
}
$env:INVMGR_OPERATOR_SID=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
. $operatorHelper
Write-Host 'This setup creates a dedicated cloud application for onboarding and a scheduled task on SYNC-SERVER.'
Write-Host 'The task runs synchronization as Contoso\administrator. Its password is held by Windows Task Scheduler on that server.'
Write-Host 'Microsoft Graph application access covers reading directory information, usage-country updates and license assignments.'
Write-Host 'Exchange write access is scoped to the Contoso All Staff distribution list.'
$credential=Get-Credential -UserName 'Contoso\administrator' -Message 'One-time onboarding server setup'
if(!$credential -or $credential.UserName -ine 'Contoso\administrator'){throw 'Contoso\administrator sign-in is required for the sync server setup.'}
$session=$null;$graphToken=$null;$exchangeToken=$null
try {
    $session=New-PSSession -ComputerName $server -Authentication Kerberos -Credential $credential
    $certificate=Invoke-Command -Session $session -ScriptBlock {
        $ErrorActionPreference='Stop'
        $cert=@(Get-ChildItem Cert:\LocalMachine\My|Where-Object {$_.Subject -eq 'CN=Example Onboarding Automation' -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddMonths(1)}|Sort-Object NotAfter -Descending)[0]
        if(!$cert){$cert=New-SelfSignedCertificate -Subject 'CN=Example Onboarding Automation' -CertStoreLocation Cert:\LocalMachine\My -KeySpec KeyExchange -Provider 'Microsoft Enhanced RSA and AES Cryptographic Provider' -KeyExportPolicy NonExportable -KeyLength 2048 -NotAfter (Get-Date).AddYears(1)}
        [pscustomobject]@{Thumbprint=$cert.Thumbprint;Key=[Convert]::ToBase64String($cert.RawData);Start=$cert.NotBefore.ToUniversalTime().ToString('o');End=$cert.NotAfter.ToUniversalTime().ToString('o')}
    }
    Write-Host 'Sign in as service-admin@contoso.example to approve the onboarding cloud application.'
    $graphToken=Get-OperatorCloudToken '14d82eec-204b-4c2f-b7e8-296a70dab67e' 'https://graph.microsoft.com/Application.ReadWrite.All https://graph.microsoft.com/AppRoleAssignment.ReadWrite.All https://graph.microsoft.com/Organization.Read.All offline_access openid profile' -LoginHint 'service-admin@contoso.example' -SelectAccount
    function Graph([string]$Method,[string]$Path,$Body=$null){
        $parameters=@{Method=$Method;Uri=('https://graph.microsoft.com/v1.0/'+$Path);Headers=@{Authorization='Bearer '+$graphToken.access_token};TimeoutSec=90;ErrorAction='Stop'}
        if($null -ne $Body){$parameters.Body=$Body|ConvertTo-Json -Depth 12 -Compress;$parameters.ContentType='application/json'}
        Invoke-RestMethod @parameters
    }
    $organization=@((Graph GET 'organization').value)
    if($organization.Count -ne 1){throw 'A unique Microsoft 365 organization is required.'}
    $tenant=$organization[0].id
    $domain=@($organization[0].verifiedDomains|Where-Object {$_.isInitial -and $_.name -match '\.onmicrosoft\.com$'})[0].name
    if(!@($organization[0].verifiedDomains|Where-Object name -eq 'contoso.example').Count){throw 'Sign into the Example Organization tenant.'}
    $name='Inventory Manager Onboarding'
    $matches=@((Graph GET "applications?`$filter=displayName eq '$name'").value)
    if($matches.Count -gt 1){throw 'Multiple onboarding applications exist. Administrator review is required.'}
    $key=@{type='AsymmetricX509Cert';usage='Verify';key=$certificate.Key;displayName='SYNC-SERVER onboarding';startDateTime=$certificate.Start;endDateTime=$certificate.End}
    if($matches.Count -eq 0){
        $app=Graph POST 'applications' @{displayName=$name;signInAudience='AzureADMyOrg';tags=@('Contoso-Onboarding-Automation');keyCredentials=@($key)}
    }else{
        $app=Graph GET ('applications/'+$matches[0].id+'?$select=id,appId,tags,keyCredentials')
        if($app.tags -notcontains 'Contoso-Onboarding-Automation'){throw 'An unrelated application uses the onboarding name. No existing application was modified.'}
        $existing=@($app.keyCredentials|Where-Object {$_.key -ne $certificate.Key})
        Graph PATCH ('applications/'+$app.id) @{keyCredentials=@($existing)+@($key)}|Out-Null
    }
    $principals=@((Graph GET ("servicePrincipals?`$filter=appId eq '"+$app.appId+"'")).value)
    $principal=if($principals.Count -eq 1){$principals[0]}else{Graph POST 'servicePrincipals' @{appId=$app.appId}}
    $assigned=@((Graph GET ('servicePrincipals/'+$principal.id+'/appRoleAssignments')).value)
    foreach($resource in @(
        @{App='00000003-0000-0000-c000-000000000000';Roles=@('Directory.Read.All','User.ReadWrite.All','LicenseAssignment.ReadWrite.All')},
        @{App='00000002-0000-0ff1-ce00-000000000000';Roles=@('Exchange.ManageAsApp')}
    )){
        $target=@((Graph GET ("servicePrincipals?`$filter=appId eq '"+$resource.App+"'")).value)
        if($target.Count -ne 1){throw 'Microsoft cloud service identity was not resolved.'}
        foreach($permission in $resource.Roles){
            $role=@($target[0].appRoles|Where-Object {$_.value -ceq $permission -and $_.allowedMemberTypes -contains 'Application'})
            if($role.Count -ne 1){throw "Application permission not found: $permission"}
            if(!@($assigned|Where-Object {$_.resourceId -eq $target[0].id -and $_.appRoleId -eq $role[0].id}).Count){
                Graph POST ('servicePrincipals/'+$target[0].id+'/appRoleAssignedTo') @{principalId=$principal.id;resourceId=$target[0].id;appRoleId=$role[0].id}|Out-Null
            }
        }
    }
    Ensure-OperatorExchangeModule
    Import-Module ExchangeOnlineManagement -Global
    Write-Host 'Sign in to authorize scoped All Staff distribution-list administration.'
    $exchangeToken=Get-OperatorCloudToken 'fb78d390-0c51-40cd-8e17-fdbfab77341b' 'https://outlook.office365.com/.default offline_access openid profile' -LoginHint 'service-admin@contoso.example' -SelectAccount
    Connect-ExchangeOnline -AccessToken $exchangeToken.access_token -UserPrincipalName 'service-admin@contoso.example' -ShowBanner:$false
    $sp=Get-ServicePrincipal -Identity $principal.id -ErrorAction SilentlyContinue
    if(!$sp){
        for($attempt=0;$attempt -lt 30;$attempt++){
            try {
                New-ServicePrincipal -AppId $app.appId -ObjectId $principal.id -DisplayName $name -ErrorAction Stop|Out-Null
                $sp=Get-ServicePrincipal -Identity $principal.id -ErrorAction Stop
                break
            }catch{
                if($_.Exception.Message -notmatch 'AADServicePrincipalNotFound' -or $attempt -eq 29){throw}
                Write-Host 'Waiting for Exchange to recognize the new Microsoft 365 application...'
                Start-Sleep -Seconds 10
            }
        }
    }
    $scopeName='Contoso Onboarding All Staff'
    $filter="PrimarySmtpAddress -eq 'exampleallstaff@contoso.example'"
    $scope=Get-ManagementScope -Identity $scopeName -ErrorAction SilentlyContinue
    if(!$scope){New-ManagementScope -Name $scopeName -RecipientRestrictionFilter $filter|Out-Null}
    elseif($scope.RecipientFilter -ne $filter -and $scope.RecipientFilter -ne "($filter)"){throw 'Existing All Staff scope needs review.'}
    $groupName='Contoso Onboarding All Staff'
    if(!(Get-RoleGroup -Identity $groupName -ErrorAction SilentlyContinue)){
        New-RoleGroup -Name $groupName -Roles 'Distribution Groups','View-Only Recipients' -CustomRecipientWriteScope $scopeName|Out-Null
    }
    if(!@(Get-RoleGroupMember -Identity $groupName |Where-Object {$_.Identity -eq $sp.Identity -or $_.ExternalDirectoryObjectId -eq $principal.id}).Count){
        Add-RoleGroupMember -Identity $groupName -Member $sp.Identity
    }
    $files=@{}
    foreach($file in 'OperatorIdentity.ps1','OnboardingApplication.ps1','OnboardingWorker.ps1','OnboardingCloudSetup.ps1','OnboardingCloud.ps1'){
        $files[$file]=[IO.File]::ReadAllBytes((Join-Path $SourceFolder $file))
    }
    $config=@{TenantId=$tenant;ClientId=$app.appId;Organization=$domain;CertificateThumbprint=$certificate.Thumbprint;
        DataFolder=$DataFolder;WorkFolder=(Join-Path $remoteRoot 'Runs')}
    $signerBytes=(Get-AuthenticodeSignature -LiteralPath $operatorHelper).SignerCertificate.RawData
    Invoke-Command -Session $session -ArgumentList $remoteRoot,$files,$config,$credential,$taskName,$signerBytes -ScriptBlock {
        param($root,$files,$config,$credential,$taskName,$signerBytes)
        $ErrorActionPreference='Stop'
        [void][IO.Directory]::CreateDirectory($root)
        if((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'The service folder must be a local directory.'}
        $acl=Get-Acl -LiteralPath $root
        $acl.SetAccessRuleProtection($true,$false)
        foreach($id in 'S-1-5-18','S-1-5-32-544'){
            $rule=[Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($id),'FullControl','ContainerInherit,ObjectInherit','None','Allow')
            $acl.SetAccessRule($rule)
        }
        Set-Acl -LiteralPath $root -AclObject $acl
        foreach($name in $files.Keys){[IO.File]::WriteAllBytes((Join-Path $root $name),$files[$name])}
        $signerCert=[Security.Cryptography.X509Certificates.X509Certificate2]::new([byte[]]$signerBytes)
        if($signerCert.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Unexpected script signer.'}
        foreach($storeName in 'Root','TrustedPublisher'){
            $store=[Security.Cryptography.X509Certificates.X509Store]::new($storeName,'LocalMachine')
            try{$store.Open('ReadWrite');$store.Add($signerCert)}finally{$store.Close()}
        }
        [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12
        if(!(Get-Module -ListAvailable ExchangeOnlineManagement)){
            if(!(Get-PackageProvider NuGet -ListAvailable -ErrorAction SilentlyContinue)){Install-PackageProvider NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force|Out-Null}
            Install-Module ExchangeOnlineManagement -Repository PSGallery -Scope CurrentUser -Force -AllowClobber
        }
        $configPath=Join-Path $root 'settings.json'
        $config|ConvertTo-Json|Set-Content -LiteralPath $configPath -Encoding UTF8
        . (Join-Path $root 'OnboardingApplication.ps1')
        $cloud=Get-OnboardingApplicationConfiguration $configPath
        $token=Get-OnboardingApplicationToken $cloud
        $catalog=Invoke-RestMethod 'https://graph.microsoft.com/v1.0/subscribedSkus' -Headers @{Authorization='Bearer '+$token.access_token}
        Import-Module ExchangeOnlineManagement
        Connect-ExchangeOnline -AppId $cloud.ClientId -Organization $cloud.Organization -Certificate $cloud.Certificate -ShowBanner:$false
        Get-DistributionGroup -Identity 'exampleallstaff@contoso.example' -ErrorAction Stop|Out-Null
        foreach($command in 'Get-Recipient','Get-DistributionGroupMember','Add-DistributionGroupMember'){Get-Command $command -ErrorAction Stop|Out-Null}
        Disconnect-ExchangeOnline -Confirm:$false
        $action=New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -Argument ('-NoProfile -NonInteractive -ExecutionPolicy AllSigned -File "'+(Join-Path $root 'OnboardingWorker.ps1')+'" -Configuration "'+$configPath+'"')
        $trigger=New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
        $settings=New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 4)
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -User 'Contoso\administrator' -Password $credential.GetNetworkCredential().Password -RunLevel Highest -Force|Out-Null
        Start-ScheduledTask -TaskName $taskName
        'Central onboarding scheduled task installed. Its first run publishes service readiness.'
    }
} finally {
    if($session){Remove-PSSession $session}
    if($credential){$credential.Password.Dispose()}
    $graphToken=$null;$exchangeToken=$null
    if(Get-Command Disconnect-ExchangeOnline -ErrorAction SilentlyContinue){Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue}
}


#Requires -Version 5.1
param([Parameter(Mandatory=$true)][string]$Configuration)
$ErrorActionPreference='Stop'
Start-Transcript -LiteralPath (Join-Path $PSScriptRoot 'Service.log') -Append -ErrorAction Stop | Out-Null
$c=Get-Content -LiteralPath $Configuration -Raw | ConvertFrom-Json
if($env:COMPUTERNAME -ine 'SYNC-SERVER' -or [Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'Contoso\administrator'){throw 'The central onboarding task must run on SYNC-SERVER as Contoso\administrator.'}
$env:INVMGR_OPERATOR_SID=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$queue=Join-Path $c.DataFolder 'OnboardingQueue'
$powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
function Save-Atomic($Value,[string]$Path){
    $temp=$Path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try{
        [IO.File]::WriteAllText($temp,($Value|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
        if([IO.File]::Exists($Path)){[IO.File]::Replace($temp,$Path,[Management.Automation.Language.NullString]::Value)}
        else{[IO.File]::Move($temp,$Path)}
    }finally{if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}}
}
if(!(Get-Module -ListAvailable ActiveDirectory)){
    Import-Module ServerManager -ErrorAction Stop
    $feature=Install-WindowsFeature RSAT-AD-PowerShell -ErrorAction Stop
    if(!$feature.Success){throw 'Active Directory PowerShell installation requires administrator attention.'}
}
Import-Module ActiveDirectory -ErrorAction Stop
Import-Module ADSync -ErrorAction Stop
$helper=Join-Path $PSScriptRoot 'OnboardingApplication.ps1'
if((Get-AuthenticodeSignature -LiteralPath $helper).SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Invalid application helper signature.'}
. $helper
$app=Get-OnboardingApplicationConfiguration $Configuration
$token=Get-OnboardingApplicationToken $app
$catalog=Invoke-RestMethod -Uri 'https://graph.microsoft.com/v1.0/subscribedSkus' -Headers @{Authorization='Bearer '+$token.access_token} -TimeoutSec 60
Save-Atomic @{Enabled=$true;Server='SYNC-SERVER';AtUtc=[datetimeoffset]::UtcNow.ToString('o');
    Products=@($catalog.value|Where-Object {$_.appliesTo -eq 'User' -and $_.capabilityStatus -eq 'Enabled'}|ForEach-Object {$_.skuPartNumber})} (Join-Path $c.DataFolder 'onboarding-service.json')
$token=$null
$excluded=@()
foreach($connector in Get-ADSyncConnector | Where-Object ConnectorTypeName -eq 'AD'){
    foreach($partition in $connector.Partitions){$excluded+=@($partition.ConnectorPartitionScope.ContainerExclusionList)}
}
Save-Atomic @{Server='SYNC-SERVER';AtUtc=[datetimeoffset]::UtcNow.ToString('o');ExcludedOrganizationalUnits=$excluded} (Join-Path $c.DataFolder 'onboarding-sync-scope.json')
foreach($file in Get-ChildItem -LiteralPath $queue -Filter '*.automation.request.json' -File){
    $lease=$null;$status=$null;$statusPath=$null
    try{
        $request=Get-Content -LiteralPath $file.FullName -Raw|ConvertFrom-Json
        if($request.JobId -notmatch '^[a-f0-9]{32}$' -or $request.RequestId -notmatch '^[a-f0-9]{32}$'){throw 'Invalid onboarding request.'}
        if(Test-Path -LiteralPath (Join-Path $queue ($request.JobId+'.removed.json'))){continue}
        $lease=[IO.File]::Open($file.FullName+'.lock',[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        if(Test-Path -LiteralPath (Join-Path $queue ($request.JobId+'.removed.json'))){continue}
        $statusPath=Join-Path $queue ($request.JobId+'.automation.status.json')
        if(Test-Path -LiteralPath $statusPath){
            $old=Get-Content -LiteralPath $statusPath -Raw|ConvertFrom-Json
            if($old.RequestId -eq $request.RequestId -and
                ($old.State -in @('Completed','Awaiting Exchange') -or ($old.State -eq 'Needs administrator' -and [datetimeoffset]$old.AtUtc -gt [datetimeoffset]::UtcNow.AddMinutes(-5)))){continue}
        }
        $job=Get-Content -LiteralPath (Join-Path $queue ($request.JobId+'.json')) -Raw|ConvertFrom-Json
        $p=$job.Plan
        $status=[ordered]@{JobId=$job.Id;RequestId=$request.RequestId;ExpectedSid=$job.AccountSid;
            UserPrincipalName=($p.SamAccountName+'@'+$p.UpnSuffix);State='Running';Stage='Checking account';
            Detail='Checking the saved AD account.';AtUtc=[datetimeoffset]::UtcNow.ToString('o');Cloud=$null;Membership=$null}
        function Publish-Status([string]$Stage,[string]$Detail){
            $status.Stage=$Stage;$status.Detail=$Detail;$status.AtUtc=[datetimeoffset]::UtcNow.ToString('o')
            Save-Atomic $status $statusPath
        }
        foreach($ou in $excluded){
            if($p.OrganizationalUnitDn -ieq $ou -or $p.OrganizationalUnitDn.EndsWith(','+$ou,[StringComparison]::OrdinalIgnoreCase)){
                throw 'The selected OU is excluded from Microsoft 365 synchronization. Administrator review is required.'
            }
        }
        $operator=Get-ADUser -Identity $request.Actor -Properties Enabled -ErrorAction Stop
        if(!$operator.Enabled -or $operator.SamAccountName -notmatch '^su' -or $job.Id -cne $request.JobId -or
            $job.AccountSid -cne $request.ExpectedSid -or $job.Steps.'AD account'.State -ne 'Verified' -or
            $job.Steps.Inventory.State -ne 'Verified'){throw 'The request is not linked to a verified onboarding account and inventory assignment.'}
        $user=Get-ADUser -Identity $p.SamAccountName -Properties comment,userPrincipalName,givenName,sn,manager -ErrorAction Stop
        if(!$user.Enabled -or $user.SID.Value -cne $job.AccountSid -or $user.userPrincipalName -ine $status.UserPrincipalName -or
            $user.comment -cne ('InventoryAccountCreated:'+$job.Id) -or
            !$user.DistinguishedName.EndsWith(','+$p.OrganizationalUnitDn,[StringComparison]::OrdinalIgnoreCase) -or
            !$p.OrganizationalUnitDn.EndsWith(',OU=Domain Users,DC=contoso,DC=local',[StringComparison]::OrdinalIgnoreCase) -or
            $user.givenName -ine $p.FirstName -or $user.sn -ine $p.LastName -or $user.manager -ine $p.ManagerDistinguishedName -or
            $p.UpnSuffix -ine 'contoso.example' -or $p.UsageLocation -cne 'US'){
            throw 'The AD account identity or onboarding profile needs administrator review.'
        }
        Publish-Status 'Synchronizing' 'The server is preparing directory synchronization.'
        $scheduler=Get-ADSyncScheduler
        if($scheduler.StagingModeEnabled -or $scheduler.SchedulerSuspended -or !$scheduler.SyncCycleEnabled -or (Get-Service ADSync).Status -ne 'Running'){
            throw 'The sync server is unavailable, suspended or configured as staging. Administrator attention is required.'
        }
        if(!$scheduler.SyncCycleInProgress -and !(Get-ADSyncConnectorRunStatus)){
            Start-ADSyncSyncCycle -PolicyType Delta -ErrorAction Stop|Out-Null
        }
        $folder=Join-Path $c.WorkFolder $job.Id
        [void][IO.Directory]::CreateDirectory($folder)
        function Run-Helper([string]$Name,[string[]]$Arguments){
            $script:LastHelperFailure=''
            $script=Join-Path $PSScriptRoot $Name
            $sig=Get-AuthenticodeSignature -LiteralPath $script
            if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'Central onboarding script signature is invalid.'}
            & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script @Arguments 2>&1 | ForEach-Object {
                $line=[string]$_
                if($line -match '^Cloud (setup|membership) incomplete:'){$script:LastHelperFailure=$line}
                $line -replace '(?i)(Bearer\s+)[^\s]+','$1[redacted]' | Add-Content -LiteralPath (Join-Path $folder 'Worker.log')
                Publish-Status $status.Stage $line
            }
            return $LASTEXITCODE
        }
        $runId=[guid]::NewGuid().ToString('N')
        $cloudPath=Join-Path $folder 'cloud.result.json'
        $helperArguments=@('-UserPrincipalName',$status.UserPrincipalName,'-ExpectedSid',$job.AccountSid,'-UsageLocation','US','-RunId',$runId,
            '-ResultPath',$cloudPath,'-StatePath',(Join-Path $queue ($job.Id+'.cloudstate')),
            '-ApplicationConfiguration',$Configuration,'-RequestedProduct',$p.LicenseProduct)
        if($p.NoCloudLicenseRequired){$helperArguments+='-NoLicenseRequired'}
        Publish-Status 'Setting up Microsoft 365' 'Waiting for the synchronized account, then applying the selected license.'
        $exit=Run-Helper 'OnboardingCloudSetup.ps1' $helperArguments
        if($exit -ne 0 -and $script:LastHelperFailure){throw $script:LastHelperFailure}
        $result=Get-Content -LiteralPath $cloudPath -Raw|ConvertFrom-Json
        if($result.RunId -cne $runId -or $result.ExpectedSid -cne $job.AccountSid -or
            $result.UserPrincipalName -ine $status.UserPrincipalName -or !$result.UsageVerified -or
            (!$p.NoCloudLicenseRequired -and !$result.LicenseVerified) -or $exit -ne 0){throw ('Cloud setup is pending: '+$result.Error)}
        $status.Cloud=$result
        $status.State='Awaiting Exchange'
        Publish-Status 'Exchange sign-in required' 'Synchronization and licensing are verified. Open the onboarding window and continue to sign in to Exchange and verify All Staff membership. The server will not attempt Exchange membership in the background.'
    }catch{
        if($status -and $statusPath){
            $message=$_.Exception.Message
            $status.State=if($message -match '(?i)denied|forbidden|unauthorized|permission|identity|profile|review|certificate|signature|unavailable|no seats'){'Needs administrator'}else{'Waiting'}
            try{Publish-Status $status.Stage $message}catch{}
        }
    }finally{if($lease){$lease.Dispose()}}
}




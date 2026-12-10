$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$WarningPreference='SilentlyContinue'
[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
function Emit($value){[Console]::Out.WriteLine(($value|ConvertTo-Json -Depth 6 -Compress))}
function Row($target,$check,$status,$finding,$evidence,$recommendation){[pscustomobject]@{Target=[string]$target;Check=[string]$check;Result=[string]$status;Finding=[string]$finding;Evidence=[string]$evidence;Recommendation=[string]$recommendation}}
function Stamp($value){if($value){([datetime]$value).ToUniversalTime().ToString('o')}else{''}}
try {
    $request=[Console]::In.ReadToEnd()|ConvertFrom-Json
    if(-not (Get-Module -ListAvailable ActiveDirectory)){Emit @{Type='Error';Code='ModuleMissing'};exit 1}
    Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1')
    Import-Module ActiveDirectory
    $secure=ConvertTo-SecureString $request.Password -AsPlainText -Force
    $credential=New-Object Management.Automation.PSCredential($request.Username,$secure)
    $request.Password=$null
    $server=[string]$request.Server
    if(-not $server){$server=[string](Get-ADDomainController -Discover -Writable -DomainName $request.Domain).HostName}
    $rows=New-Object Collections.ArrayList
    Emit @{Type='Progress';Message=('Connected to '+$server+' as '+$credential.UserName)}
    if($request.Kind -eq 'GroupHistory') {
        $group=Get-ADGroup -Identity $request.Target -Server $server -Credential $credential -Properties whenCreated,whenChanged
        if(-not $group){Emit @{Type='Error';Code='TargetMissing'};exit 1}
        $null=$rows.Add((Row $group.Name 'Group creation date' 'Confirmed' ('Created '+(Stamp $group.whenCreated)) ('SID: '+$group.SID.Value+'; DN: '+$group.DistinguishedName) 'Creation date does not identify the creator.'))
        $controllers=@(Get-ADDomainController -Filter * -Server $server -Credential $credential)
        $pool=[runspacefactory]::CreateRunspacePool(1,6);$pool.Open();$pending=@()
        $worker={param($dc,$credential,$created,$sid,$dn,$name)
            $ErrorActionPreference='Stop'
            Import-Module ActiveDirectory
            try {
                $oldest=Get-WinEvent -ComputerName $dc -Credential $credential -LogName Security -Oldest -MaxEvents 1
                if($oldest.TimeCreated -gt $created){return [pscustomobject]@{DC=$dc;Status='Not retained';Detail=('Oldest available security event: '+$oldest.TimeCreated.ToUniversalTime().ToString('o'));Actors=@()}}
                $eventErrors=@()
                $events=@(Get-WinEvent -ComputerName $dc -Credential $credential -FilterHashtable @{LogName='Security';Id=4727,4731,4754,5137;StartTime=$created.AddMinutes(-5);EndTime=$created.AddMinutes(10)} -ErrorAction SilentlyContinue -ErrorVariable eventErrors)
                if(@($eventErrors|Where-Object {$_.FullyQualifiedErrorId -notmatch 'NoMatchingEventsFound'}).Count){throw 'Event query unavailable'}
                $actors=@(foreach($event in $events){[xml]$xml=$event.ToXml();$fields=@{};foreach($field in $xml.Event.EventData.Data){$fields[[string]$field.Name]=[string]$field.'#text'};if($fields.TargetSid -eq $sid -or $fields.ObjectDN -eq $dn -or $fields.TargetUserName -eq $name){$fields.SubjectDomainName+'\'+$fields.SubjectUserName+'; event '+$event.Id+'; '+$event.TimeCreated.ToUniversalTime().ToString('o')}})
                [pscustomobject]@{DC=$dc;Status=if($actors.Count){'Creator recorded'}else{'No matching event'};Detail='Checked retained security events around the AD creation time.';Actors=$actors}
            }catch{[pscustomobject]@{DC=$dc;Status='Unavailable';Detail='Security log access was denied or the server could not be queried.';Actors=@()}}
        }
        foreach($dc in $controllers){$ps=[powershell]::Create();$ps.RunspacePool=$pool;$null=$ps.AddScript($worker).AddArgument($dc.HostName).AddArgument($credential).AddArgument($group.whenCreated).AddArgument($group.SID.Value).AddArgument($group.DistinguishedName).AddArgument($group.Name);$pending+=@{PS=$ps;Handle=$ps.BeginInvoke();DC=$dc.HostName}}
        $deadline=[datetime]::UtcNow.AddSeconds(30)
        while(@($pending|Where-Object {-not $_.Handle.IsCompleted}).Count -and [datetime]::UtcNow -lt $deadline){Start-Sleep -Milliseconds 150}
        foreach($job in $pending){
            if(-not $job.Handle.IsCompleted){$null=$rows.Add((Row $group.Name 'Creator security event' 'Timed out' 'Creator not verified.' ('DC: '+$job.DC) 'Check the security log using an account with event-log access.'));continue}
            foreach($result in @($job.PS.EndInvoke($job.Handle))){$detail=$result.Detail;if($result.Actors.Count){$detail=($result.Actors -join "`n")};$null=$rows.Add((Row $group.Name 'Creator security event' $result.Status $detail ('DC: '+$result.DC) 'Unavailable or missing events do not identify a creator.'))};$job.PS.Dispose()
        }
        # Unresponsive RPC workers are terminated by the parent after the typed result is emitted.
    } else {
        if($request.Kind -eq 'Device'){$computers=@(Get-ADComputer -Identity $request.Target -Server $server -Credential $credential -Properties OperatingSystem,LastLogonDate,whenChanged,'msLAPS-PasswordExpirationTime')}
        elseif($request.Kind -eq 'LapsDomain'){$computers=@(Get-ADComputer -Filter * -Server $server -Credential $credential -Properties OperatingSystem,LastLogonDate,whenChanged,'msLAPS-PasswordExpirationTime');if(-not $request.IncludeDisabled){$computers=@($computers|Where-Object {$_.Enabled})}}
        else{throw 'Unsupported audit'}
        if($request.Kind -eq 'Device' -and $computers.Count -eq 0){Emit @{Type='Error';Code='TargetMissing'};exit 1}
        $hasLaps=[bool](Get-Module -ListAvailable LAPS)
        $worker={param($computer,$server,$credential,$hasLaps)
            $ErrorActionPreference='Stop';$WarningPreference='SilentlyContinue'
            $data=[ordered]@{Name=$computer.Name;DN=$computer.DistinguishedName;Enabled=$computer.Enabled;OS=$computer.OperatingSystem;LastLogonUtc=if($computer.LastLogonDate){$computer.LastLogonDate.ToUniversalTime().ToString('o')}else{''};Expiry=if($computer.'msLAPS-PasswordExpirationTime'){[datetime]::FromFileTimeUtc($computer.'msLAPS-PasswordExpirationTime').ToString('o')}else{''};Status='';Decryptor='';UpdatedUtc=''}
            if(-not $hasLaps){$data.Status='Tools missing';return [pscustomobject]$data}
            try {
                Import-Module LAPS
                # Never use -AsPlainText. Only allowlisted metadata leaves the runspace.
                $records=@(Get-LapsADPassword -Identity $computer.DistinguishedName -DomainController $server -Credential $credential -DecryptionCredential $credential)
                if(-not $records.Count){$data.Status='No readable record'}else{$record=$records[0];$data.Status=$record.DecryptionStatus.ToString();$data.Decryptor=[string]$record.AuthorizedDecryptor;if($record.PasswordUpdateTime){$data.UpdatedUtc=$record.PasswordUpdateTime.ToUniversalTime().ToString('o')}}
            }catch{$data.Status='Query failed'}
            [pscustomobject]$data
        }
        $pool=[runspacefactory]::CreateRunspacePool(1,6);$pool.Open();$pending=New-Object Collections.ArrayList
        foreach($computer in $computers){$ps=[powershell]::Create();$ps.RunspacePool=$pool;$null=$ps.AddScript($worker).AddArgument($computer).AddArgument($server).AddArgument($credential).AddArgument($hasLaps);$null=$pending.Add(@{PS=$ps;Handle=$ps.BeginInvoke()})}
        $done=0
        while($pending.Count){foreach($job in @($pending.ToArray())){if(-not $job.Handle.IsCompleted){continue};foreach($data in @($job.PS.EndInvoke($job.Handle))){
            $evidence='AD enabled: '+$data.Enabled+'; OS: '+$data.OS+'; DN: '+$data.DN+'; last recorded AD logon (UTC): '+$data.LastLogonUtc+'; password update (UTC): '+$data.UpdatedUtc+'; expiration (UTC): '+$data.Expiry+'; authorized decryptor: '+$data.Decryptor
            $finding=switch($data.Status){'Success'{'This AD identity can read and decrypt the stored LAPS password.'};'Unauthorized'{'The stored password is encrypted for a principal this AD identity cannot decrypt as.'};'NotApplicable'{'Password retrieval does not require Windows LAPS decryption.'};'No readable record'{'No readable LAPS password was returned. Absence and insufficient read access cannot be distinguished.'};'Tools missing'{'Windows LAPS management tools are missing from this PC.'};default{'The LAPS query could not be completed.'}}
            $recommendation=switch($data.Status){'Unauthorized'{'Compare AuthorizedDecryptor with current LAPS policy. If different, apply the intended policy and rotate/back up the password on the device. No policy change was made.'};'Success'{'No LAPS access problem was detected for this AD identity.'};'NotApplicable'{'No encrypted-password restriction was detected.'};'Tools missing'{'Install the Windows LAPS management tools on the operator PC.'};default{'Check device backup policy, AD read permissions and connectivity. No password absence was assumed.'}}
            $null=$rows.Add((Row $data.Name 'LAPS access' $data.Status $finding $evidence $recommendation))
            if($request.Kind -eq 'Device'){
                $null=$rows.Add((Row $data.Name 'AD computer' 'Confirmed' ('AD enabled: '+$data.Enabled) ('DN: '+$data.DN+'; OS: '+$data.OS+'; last recorded logon (UTC): '+$data.LastLogonUtc) 'This is AD data, not a live device-online check.'))
                if($data.Expiry){$expired=[datetime]::Parse($data.Expiry).ToUniversalTime() -lt [datetime]::UtcNow;$null=$rows.Add((Row $data.Name 'LAPS rotation due' $(if($expired){'Overdue'}else{'Not due'}) ('Expiration (UTC): '+$data.Expiry) 'Expiration schedules rotation; it does not delete the backed-up password.' 'An overdue timestamp does not itself explain a decryption failure.'))}
            }
        };$job.PS.Dispose();$pending.Remove($job);$done++;Emit @{Type='Progress';Message=('Checked '+$done+' of '+$computers.Count+' computers')}};if($pending.Count){Start-Sleep -Milliseconds 100}}
        $pool.Close();$pool.Dispose()
    }
    Emit @{Type='Result';Server=$server;Rows=@($rows.ToArray())}
    $credential=$null;$secure.Dispose()
}catch{Emit @{Type='Error';Code='QueryFailed'};exit 1}

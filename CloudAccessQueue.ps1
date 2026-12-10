param([Parameter(Mandatory=$true)][string]$UserPrincipalName,
      [Parameter(Mandatory=$true)][string]$AdminUrl,
      [Parameter(Mandatory=$true)][string]$ReportDirectory)
# Fail closed unless the helper inherits the authenticated app's actual SU Windows token.
$operatorHelper = Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
$operatorSignature = Get-AuthenticodeSignature -LiteralPath $operatorHelper
if ($operatorSignature.Status -ne 'Valid' -or $operatorSignature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9') { throw 'The SU identity helper signature is invalid. Update Inventory Manager.' }
. $operatorHelper

$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
if([string]::IsNullOrWhiteSpace($UserPrincipalName)){throw 'A user is required.'}
$admin=[Uri]$AdminUrl
if($admin.Scheme -ne 'https' -or $admin.Host -notmatch '^[a-zA-Z0-9-]+-admin\.sharepoint\.com$'){throw 'Invalid SharePoint admin URL.'}
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$report=Join-Path $ReportDirectory ('CloudAccess_'+($UserPrincipalName -replace '[^a-zA-Z0-9_.-]','_')+'_'+[guid]::NewGuid().ToString('N'))
$state=[hashtable]::Synchronized(@{Status='Queued';Rows=@();Cancel=$false;Done=$false;Tenant='';UserId='';Revision=0})

# This script runs in its own process; discovery and removal use a dedicated MTA runspace.
# Neither operation changes the offboarding form's running flag or its authentication session.
$worker={
    param($State,$Upn,$AdminUrl,$Report,$Mode,$Selection)
    . $env:INVMGR_OPERATOR_HELPER
    Assert-OperatorIdentity
    $ErrorActionPreference='Stop'
    $rows=New-Object 'System.Collections.Generic.List[object]'
    function Save-Report {
        $State.Rows=$rows.ToArray();$State.Revision++
        $rows.ToArray() | Export-Csv -LiteralPath ($Report+'.csv') -NoTypeInformation -Encoding UTF8
        [pscustomobject]@{User=$Upn;UserId=$State.UserId;Tenant=$State.Tenant;Status=$State.Status;UpdatedUtc=[datetime]::UtcNow.ToString('o');Rows=$rows.ToArray()} |
            ConvertTo-Json -Depth 8 | Set-Content -LiteralPath ($Report+'.json.tmp') -Encoding UTF8
        Move-Item -LiteralPath ($Report+'.json.tmp') -Destination ($Report+'.json') -Force
    }
    function Add-Result($Kind,$Name,$Id,$Relation,$Status,$Note,$Removable=$false) {
        $rows.Add([pscustomobject]@{Kind=$Kind;Name=$Name;Id=$Id;Relation=$Relation;Status=$Status;Note=$Note;Removable=$Removable;User=$Upn})
    }
    function Pages([string]$Url) {
        while($Url){if($State.Cancel){throw 'Cancelled; results are partial.'};$p=Invoke-MgGraphRequest -Method GET -Uri $Url -ErrorAction Stop;$p.value;$Url=$p.'@odata.nextLink'}
    }
    function Eligible($g) {
        return ($g.groupTypes -contains 'Unified' -and $g.groupTypes -notcontains 'DynamicMembership' -and
            $g.onPremisesSyncEnabled -ne $true -and $g.securityEnabled -ne $true -and -not @($g.assignedLicenses).Count)
    }
    try {
        $State.Status='Sign in for cloud discovery (separate from offboarding)...'
        Import-Module Microsoft.Graph.Authentication -ErrorAction Stop
        $scope=if($Mode -eq 'Remove'){@('Directory.Read.All','Group.ReadWrite.All','Sites.Read.All')}else{@('Directory.Read.All','Sites.Read.All')}
        $context=Get-MgContext
        if(-not $context -or @($scope | Where-Object {$context.Scopes -notcontains $_}).Count){
            $tenant=if($State.Tenant){$State.Tenant}else{'organizations'}
            $token=Get-OperatorCloudToken '14d82eec-204b-4c2f-b7e8-296a70dab67e' (($scope | ForEach-Object {'https://graph.microsoft.com/'+$_}) -join ' ') $tenant
            $value=$token.access_token
            if((Get-Command Connect-MgGraph).Parameters['AccessToken'].ParameterType -eq [Security.SecureString]){$value=ConvertTo-SecureString $value -AsPlainText -Force}
            Connect-MgGraph -AccessToken $value -NoWelcome -ErrorAction Stop
        }
        $context=Get-MgContext
        if($State.Tenant -and $State.Tenant -ne $context.TenantId){throw 'Tenant changed; queue a new scan.'}
        $State.Tenant=$context.TenantId
        $root=Invoke-MgGraphRequest -Method GET -Uri 'https://graph.microsoft.com/v1.0/sites/root?$select=webUrl' -ErrorAction Stop
        $expected=([Uri]$AdminUrl).Host.Replace('-admin.sharepoint.com','.sharepoint.com')
        if(([Uri]$root.webUrl).Host -ne $expected){throw 'Signed-in tenant does not match the configured SharePoint tenant.'}
        $user=Invoke-MgGraphRequest -Method GET -Uri ('https://graph.microsoft.com/v1.0/users/'+[Uri]::EscapeDataString($Upn)+'?$select=id,userPrincipalName') -ErrorAction Stop
        if($State.UserId -and $State.UserId -ne $user.id){throw 'User identity changed; queue a new scan.'}
        $State.UserId=[string]$user.id
        $uid=[guid]::Parse($State.UserId).ToString()
        $base='https://graph.microsoft.com/v1.0'
        if($Mode -eq 'Scan') {
            $State.Status="Reading Teams/M365 memberships for $Upn..."
            $select='id,displayName,groupTypes,onPremisesSyncEnabled,securityEnabled,assignedLicenses'
            foreach($relation in @('memberOf','ownedObjects')) {
                try {
                    foreach($g in @(Pages "$base/users/$uid/$relation/microsoft.graph.group?`$select=$select")) {
                        if($g.groupTypes -notcontains 'Unified'){continue} # Security groups never enter the removal list.
                        $role=if($relation -eq 'memberOf'){'Member'}else{'Owner'}
                        $ok=Eligible $g
                        $note=if($ok){'Cloud M365 group; also controls its connected Team/site. Rechecked before removal.'}else{'Manual follow-up: dynamic, synced, security-enabled or license-bearing group. No automatic removal.'}
                        Add-Result 'Teams / M365' $g.displayName $g.id $role 'Found' $note $ok
                    }
                } catch {Add-Result 'Discovery error' $relation '' '' 'Incomplete' $_.Exception.Message}
            }
            Add-Result 'Coverage' 'Teams channels and indirect access' '' '' 'Manual follow-up' 'Private/shared channel membership, nested access, sharing links and broad grants are not fully audited by this scan. AD security groups are never changed.'
            Save-Report
            $State.Status='Sign in to SharePoint; discovering tenant sites...'
            Import-Module Microsoft.Online.SharePoint.PowerShell -DisableNameChecking -ErrorAction Stop
            Connect-OperatorSharePoint $AdminUrl
            $sites=@(Get-SPOSite -Limit All -IncludePersonalSite $false -ErrorAction Stop)
            $done=0;$errors=0
            foreach($site in $sites) {
                if($State.Cancel){throw 'Cancelled; site discovery is partial.'}
                $State.Status="SharePoint discovery for $Upn : $done / $($sites.Count) sites"
                try {
                    # A site user record alone is NOT proof of current effective access.
                    # Enumerate to distinguish an absent record from a permission/API failure.
                    $users=@(Get-SPOUser -Site $site.Url -Limit All -ErrorAction Stop)
                    $matches=@($users | Where-Object { -not $_.IsGroup -and
                        (($_.LoginName -ieq $Upn) -or ($_.LoginName -ieq "i:0#.f|membership|$Upn")) })
                    foreach($u in $matches){
                        $channel="$($site.Template)" -like 'TEAMCHANNEL*'
                        $ok=(-not $u.IsSiteAdmin -and -not $channel)
                        $note="Site user record; effective access is not proven. SharePoint groups: $(@($u.Groups) -join ', ')."
                        if($u.IsSiteAdmin){$note+=' Site administrator: review/reassign manually.'}
                        if($channel){$note+=' Channel site: manage membership in Teams.'}
                        $note+=' Removal deletes this person from this site collection; group-derived and link access may remain.'
                        Add-Result 'SharePoint site' $site.Url $site.Url ([string]$u.LoginName) 'Record found' $note $ok
                    }
                } catch {$errors++;Add-Result 'Discovery error' $site.Url $site.Url '' 'Incomplete' $_.Exception.Message}
                $done++;Save-Report
            }
            $State.Status="Discovery finished for $Upn : $done sites, $errors site errors. Review results and coverage before removal."
        } else {
            foreach($r in @($State.Rows)){$rows.Add($r)}
            $spoReady=$false
            foreach($selected in $Selection) {
                if($State.Cancel){throw 'Cancelled; earlier successful removals remain applied.'}
                $r=$rows | Where-Object { $_.Kind -eq $selected.Kind -and $_.Id -eq $selected.Id -and $_.Relation -eq $selected.Relation } | Select-Object -First 1
                if(-not $r -or -not $r.Removable){continue}
                $State.Status="Removing selected access: $($r.Name) ($Upn)"
                try {
                    if($r.Kind -eq 'Teams / M365') {
                        $gid=[guid]::Parse($r.Id).ToString()
                        $g=Invoke-MgGraphRequest -Method GET -Uri "$base/groups/${gid}?`$select=id,groupTypes,onPremisesSyncEnabled,securityEnabled,assignedLicenses" -ErrorAction Stop
                        if(-not (Eligible $g)){throw 'Group is no longer eligible. Security/synced/dynamic/licensing groups are excluded.'}
                        $owners=@(Pages "$base/groups/$gid/owners?`$select=id")
                        if(@($owners | Where-Object id -eq $uid).Count -and -not @($owners | Where-Object id -ne $uid).Count){throw 'Sole owner: assign another owner first.'}
                        $edge=if($r.Relation -eq 'Owner'){'owners'}else{'members'}
                        # Literal /$ref is mandatory: delete the relationship, never the user object.
                        Invoke-MgGraphRequest -Method DELETE -Uri ($base+'/groups/'+$gid+'/'+$edge+'/'+$uid+'/$ref') -ErrorAction Stop | Out-Null
                    } elseif($r.Kind -eq 'SharePoint site') {
                        if(([Uri]$r.Id).Scheme -ne 'https' -or ([Uri]$r.Id).Host -ne $expected){throw 'Site is outside the configured tenant host.'}
                        if(-not $spoReady){Import-Module Microsoft.Online.SharePoint.PowerShell -DisableNameChecking -ErrorAction Stop;Connect-OperatorSharePoint $AdminUrl;$spoReady=$true}
                        $site=Get-SPOSite -Identity $r.Id -ErrorAction Stop
                        if("$($site.Template)" -like 'TEAMCHANNEL*'){throw 'Channel site: manage membership through Teams.'}
                        if($r.Relation -ine $Upn -and $r.Relation -ine "i:0#.f|membership|$Upn"){throw 'Principal mismatch.'}
                        $u=Get-SPOUser -Site $r.Id -LoginName $r.Relation -ErrorAction Stop
                        if($u.IsGroup -or $u.IsSiteAdmin){throw 'Group or site administrator: manual follow-up required.'}
                        Remove-SPOUser -Site $r.Id -LoginName $r.Relation -Confirm:$false -ErrorAction Stop
                    } else {throw 'Unsupported removal type.'}
                    $r.Status='Removal accepted';$r.Removable=$false
                    $r.Note+=' Removal accepted at '+(Get-Date).ToString('o')+'. Propagation and other access paths require review.'
                } catch {$r.Status='Removal failed';$r.Note+=' Error: '+$_.Exception.Message}
                Save-Report
            }
            $State.Status="Selected removals finished for $Upn. Review each result; this is not a claim that all access is revoked."
        }
    } catch {
        $State.Status="Incomplete: $($_.Exception.Message)"
        Add-Result 'Job error' $Upn '' '' 'Incomplete' $_.Exception.Message
    } finally {try{Save-Report}catch{$State.Status+=' Report save failed: '+$_.Exception.Message};$State.Done=$true}
}

$form=New-Object Windows.Forms.Form
$form.Text="Cloud access queue - $UserPrincipalName"
$form.Size=New-Object Drawing.Size(1120,650)
$form.StartPosition='CenterScreen'
$status=New-Object Windows.Forms.Label
$status.SetBounds(12,12,1060,48);$status.Text='Queued; offboarding can continue in its own window.'
$list=New-Object Windows.Forms.ListView
$list.SetBounds(12,65,1080,460);$list.View='Details';$list.CheckBoxes=$true;$list.FullRowSelect=$true;$list.Anchor='Top,Bottom,Left,Right'
foreach($c in @(@('Type',130),@('Name / Site',290),@('Role / Principal',170),@('Result',120),@('Details',650))){[void]$list.Columns.Add($c[0],$c[1])}
$remove=New-Object Windows.Forms.Button;$remove.Text='Remove checked access';$remove.SetBounds(12,540,180,30);$remove.Enabled=$false
$cancel=New-Object Windows.Forms.Button;$cancel.Text='Stop job';$cancel.SetBounds(205,540,110,30)
$open=New-Object Windows.Forms.Button;$open.Text='Open reports';$open.SetBounds(325,540,120,30)
$note=New-Object Windows.Forms.Label;$note.Text='AD security groups are excluded. No access is removed until you select entries and confirm.';$note.SetBounds(12,578,1060,25)
$form.Controls.AddRange(@($status,$list,$remove,$cancel,$open,$note))
$rs=[runspacefactory]::CreateRunspace();$rs.ApartmentState='MTA';$rs.ThreadOptions='ReuseThread';$rs.Open()
$script:job=$null;$script:revision=-1;$script:stopAt=$null
function Start-CloudJob($Mode,$Selection) {
    $state.Cancel=$false;$state.Done=$false;$script:stopAt=$null
    $ps=[powershell]::Create();$ps.Runspace=$rs
    [void]$ps.AddScript($worker.ToString()).AddArgument($state).AddArgument($UserPrincipalName).AddArgument($AdminUrl).AddArgument($report).AddArgument($Mode).AddArgument($Selection)
    $script:job=@{Ps=$ps;Handle=$ps.BeginInvoke();Started=Get-Date}
    $remove.Enabled=$false;$cancel.Enabled=$true
}
$timer=New-Object Windows.Forms.Timer;$timer.Interval=500
$timer.Add_Tick({
    $status.Text=$state.Status
    if($script:revision -ne $state.Revision){
        $script:revision=$state.Revision;$list.BeginUpdate()
        try{$list.Items.Clear();foreach($r in @($state.Rows)){
            $i=New-Object Windows.Forms.ListViewItem([string]$r.Kind)
            foreach($v in @($r.Name,$r.Relation,$r.Status,$r.Note)){[void]$i.SubItems.Add([string]$v)}
            $i.Tag=$r;if(-not $r.Removable){$i.ForeColor=[Drawing.Color]::DimGray};[void]$list.Items.Add($i)
        }}finally{$list.EndUpdate()}
    }
    if($script:job -and $script:job.Handle.IsCompleted){
        try{[void]$script:job.Ps.EndInvoke($script:job.Handle)}catch{$state.Status="Job failed: $($_.Exception.Message)"}
        $script:job.Ps.Dispose();$script:job=$null;$remove.Enabled=$true;$cancel.Enabled=$false
        $status.Text=$state.Status;$form.Text="Results ready - $UserPrincipalName"
        $tray.ShowBalloonTip(10000,'Cloud access results ready',"$UserPrincipalName - open the cloud access window to review.",[Windows.Forms.ToolTipIcon]::Info)
    }
    if($script:job -and ((Get-Date)-$script:job.Started).TotalHours -ge 4 -and -not $script:stopAt){$state.Cancel=$true;$script:stopAt=Get-Date}
    if($script:job -and $script:stopAt -and ((Get-Date)-$script:stopAt).TotalSeconds -gt 5){
        [void]$script:job.Ps.BeginStop($null,$null);$rs.CloseAsync();$script:job=$null
        $state.Status='Stopped. Saved results are partial; an in-flight removal may have completed. Start a new scan before further changes.'
        $status.Text=$state.Status;$remove.Enabled=$false;$cancel.Enabled=$false
    }
})
$list.Add_ItemCheck({if(-not $list.Items[$_.Index].Tag.Removable){$_.NewValue=[Windows.Forms.CheckState]::Unchecked}})
$remove.Add_Click({
    $selected=@($list.CheckedItems | ForEach-Object {$_.Tag} | Where-Object Removable)
    if(-not $selected.Count){return}
    $message="Remove the following access for $UserPrincipalName ?`r`n`r`n"+ (($selected | ForEach-Object {"$($_.Name) [$($_.Relation)]"}) -join "`r`n")+"`r`n`r`nAD security groups remain unchanged. These changes are not automatically undoable."
    if([Windows.Forms.MessageBox]::Show($message,'Confirm selected removals','YesNo','Warning','Button2') -eq 'Yes'){Start-CloudJob 'Remove' $selected}
})
$cancel.Add_Click({$state.Cancel=$true;$script:stopAt=Get-Date;$cancel.Enabled=$false;$status.Text='Stopping; keeping partial results...'} )
$open.Add_Click({Show-OperatorFolder $ReportDirectory})
$tray=New-Object Windows.Forms.NotifyIcon;$tray.Icon=[Drawing.SystemIcons]::Information;$tray.Text='Cloud access discovery';$tray.Visible=$true
$tray.Add_DoubleClick({$form.Show();$form.WindowState='Normal';$form.Activate()})
$form.Add_FormClosing({if($script:job){$_.Cancel=$true;$form.WindowState='Minimized'}})
$form.Add_FormClosed({$timer.Stop();$timer.Dispose();$tray.Dispose();$rs.CloseAsync()})
$form.Add_Shown({Start-CloudJob 'Scan' @();$timer.Start()})
[void]$form.ShowDialog()

# Shared signed helper. Inventory Manager sets this only after verifying its Windows process token.
param([switch]$InstallExchangeModule)
$script:InventoryOperatorHelperPath=$PSCommandPath
if (-not $env:INVMGR_OPERATOR_SID) { throw 'Open this tool through Inventory Manager so the Windows session can be verified.' }
if (-not ('InventoryOperatorToken' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class InventoryOperatorToken {
 [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr OpenProcess(uint a,bool inherit,int pid);
 [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr p,uint access,out IntPtr token);
 [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr p);
 public static string Sid(int pid) {
  IntPtr p=OpenProcess(0x1000,false,pid),t=IntPtr.Zero;
  if(p==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());
  try {if(!OpenProcessToken(p,8,out t))throw new Win32Exception(Marshal.GetLastWin32Error());
   using(var i=new WindowsIdentity(t)){return i.User.Value;}
  } finally{if(t!=IntPtr.Zero)CloseHandle(t);CloseHandle(p);}
 }
}
'@
}
function Assert-OperatorIdentity {
    if ([InventoryOperatorToken]::Sid($PID) -ne $env:INVMGR_OPERATOR_SID -or [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne $env:INVMGR_OPERATOR_SID) {
        throw 'This helper is not running as the expected Windows session. Stopped without desktop-account fallback.'
    }
}
Assert-OperatorIdentity
function Start-OperatorProcess([string]$Executable,[string[]]$Arguments,[switch]$Visible) {
    Assert-OperatorIdentity
    if(-not [IO.Path]::IsPathRooted($Executable)){throw 'The helper executable must have an absolute path.'}
    $start=New-Object Diagnostics.ProcessStartInfo
    $start.FileName=$Executable; $start.UseShellExecute=$false; $start.CreateNoWindow=(-not $Visible)
    # Windows argument quoting: every argument is quoted and terminal/backslash-before-quote runs doubled.
    $quoted=@($Arguments | ForEach-Object { '"'+([regex]::Replace([regex]::Replace($_,'(\\*)"','$1$1\"'),'(\\+)$','$1$1'))+'"' })
    $start.Arguments=$quoted -join ' '
    $process=[Diagnostics.Process]::Start($start)
    try {
        if([InventoryOperatorToken]::Sid($process.Id) -ne $env:INVMGR_OPERATOR_SID){throw 'Child Windows identity differs from the expected Windows session.'}
        $line='{0} helper {1} PID {2}, verified Windows SID {3}' -f [DateTime]::UtcNow.ToString('o'),[IO.Path]::GetFileName($Executable),$process.Id,$env:INVMGR_OPERATOR_SID
        if($env:INVMGR_PROCESS_AUDIT){[IO.File]::AppendAllText($env:INVMGR_PROCESS_AUDIT,$line+[Environment]::NewLine)}
        return $process
    } catch {try{if(-not $process.HasExited){$process.Kill()}}catch{};throw}
}
function Open-OperatorBrowser([string]$Url) {
    Assert-OperatorIdentity
    $uri=[Uri]$Url
    if($uri.Scheme -notin @('https','http')){throw 'Only HTTP(S) authentication links are supported.'}
    $edge=@("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe","$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object {Test-Path -LiteralPath $_} | Select-Object -First 1
    if(-not $edge){throw 'Microsoft Edge is required for a separate Windows-session browser session.'}
    $profile=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'InventoryManagerNet\Browser'
    # A unique Windows profile avoids forwarding the URL to the desktop user's existing browser.
    [void](Start-OperatorProcess $edge @("--user-data-dir=$profile",'--no-first-run',$Url))
}
function Show-OperatorFolder([string]$Path) {
    Assert-OperatorIdentity
    Add-Type -AssemblyName System.Windows.Forms
    $dlg=New-Object Windows.Forms.Form; $dlg.Text='Inventory files - Windows session';$dlg.Width=850;$dlg.Height=500;$dlg.StartPosition='CenterScreen'
    $location=New-Object Windows.Forms.TextBox;$location.Dock='Top';$location.ReadOnly=$true
    $list=New-Object Windows.Forms.ListBox;$list.Dock='Fill';$list.HorizontalScrollbar=$true
    $up=New-Object Windows.Forms.Button;$up.Dock='Bottom';$up.Text='Up one folder'
    $load={param($Folder) $location.Text=[IO.Path]::GetFullPath($Folder);$list.Items.Clear();foreach($item in Get-ChildItem -LiteralPath $Folder -ErrorAction Stop){[void]$list.Items.Add($item.FullName)}}
    $list.Add_DoubleClick({if($list.SelectedItem -and [IO.Directory]::Exists($list.SelectedItem)){try{& $load $list.SelectedItem}catch{[Windows.Forms.MessageBox]::Show($_.Exception.Message)}}})
    $up.Add_Click({$parent=[IO.Directory]::GetParent($location.Text);if($parent){try{& $load $parent.FullName}catch{[Windows.Forms.MessageBox]::Show($_.Exception.Message)}}})
    $dlg.Controls.AddRange(@($list,$location,$up));try{& $load $Path;[void]$dlg.ShowDialog()}finally{$dlg.Dispose()}
}
function Get-OperatorCloudToken([string]$ClientId,[string]$Scopes,[string]$Tenant='organizations',[string]$LoginHint='',[switch]$SelectAccount) {
    Assert-OperatorIdentity
    Add-Type -AssemblyName System.Windows.Forms
    function Base64Url([byte[]]$Bytes){[Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')}
    $rng=[Security.Cryptography.RandomNumberGenerator]::Create();$sha=[Security.Cryptography.SHA256]::Create()
    $listener=New-Object Net.HttpListener
    try {
        $bytes=New-Object byte[] 32;$rng.GetBytes($bytes);$verifier=Base64Url $bytes;$rng.GetBytes($bytes);$state=Base64Url $bytes
        $challenge=Base64Url ($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))
        $probe=New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback,0);$probe.Start();$port=$probe.LocalEndpoint.Port;$probe.Stop()
        $redirect="http://localhost:$port/";$listener.Prefixes.Add($redirect);$listener.Start()
        $uri="https://login.microsoftonline.com/$Tenant/oauth2/v2.0/authorize?client_id=$ClientId&response_type=code&response_mode=query&redirect_uri=$([Uri]::EscapeDataString($redirect))&scope=$([Uri]::EscapeDataString($Scopes))&state=$state&code_challenge=$challenge&code_challenge_method=S256"
        if($SelectAccount){$uri+='&prompt=select_account'}
        if($LoginHint){$uri+='&login_hint='+[Uri]::EscapeDataString($LoginHint)}
        Open-OperatorBrowser $uri
        $deadline=[DateTime]::UtcNow.AddMinutes(5);$code=$null
        while(-not $code){
            $task=$listener.GetContextAsync()
            while(-not $task.IsCompleted){if([DateTime]::UtcNow -gt $deadline){throw 'Microsoft sign-in timed out.'};[Windows.Forms.Application]::DoEvents();Start-Sleep -Milliseconds 100}
            $context=$task.GetAwaiter().GetResult();$query=$context.Request.QueryString
            $context.Response.StatusCode=200;$context.Response.Close()
            if($query['state'] -ne $state){throw 'Microsoft sign-in state mismatch.'}
            if($query['error']){throw "Microsoft sign-in failed: $($query['error'])"}
            $code=$query['code']
        }
        Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$Tenant/oauth2/v2.0/token" -Body @{client_id=$ClientId;grant_type='authorization_code';code=$code;redirect_uri=$redirect;code_verifier=$verifier;scope=$Scopes} -ErrorAction Stop
    } finally {$listener.Close();$rng.Dispose();$sha.Dispose()}
}
function Invoke-OperatorExchangeModuleInstall {
    $ErrorActionPreference='Stop'
    Assert-OperatorIdentity
    $gate=New-Object Threading.Mutex($false,('Local\InventoryExchangeModule-'+$env:INVMGR_OPERATOR_SID))
    $locked=$false;$transcribing=$false
    try {
        $dataRoot=if($env:INVMGR_SECURITY_LOG_DIR){$env:INVMGR_SECURITY_LOG_DIR}elseif($env:INVMGR_DATA_DIR){$env:INVMGR_DATA_DIR}else{'\\fileserver.example.test\IT-Apps\InventoryAppData'}
        $logDirectory=Join-Path $dataRoot 'Logs\ModuleSetup'
        [void][IO.Directory]::CreateDirectory($logDirectory)
        $setupLog=Join-Path $logDirectory ('ExchangeOnline_'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmss')+'-'+[guid]::NewGuid().ToString('N')+'.log')
        Start-Transcript -LiteralPath $setupLog -ErrorAction Stop | Out-Null;$transcribing=$true
        Write-Host ('Installing Exchange Online PowerShell for '+[Security.Principal.WindowsIdentity]::GetCurrent().Name+' on '+$env:COMPUTERNAME)
        Write-Host 'Only the missing module is installed in your Windows profile. Exchange sign-in continues in Inventory Manager afterwards.'
        Write-Host 'Waiting for any other module installer to finish...'
        try{$locked=$gate.WaitOne([TimeSpan]::FromMinutes(10))}catch [Threading.AbandonedMutexException]{$locked=$true}
        if(-not $locked){throw 'Another Exchange module installer is still running. Retry later.'}
        [Net.ServicePointManager]::SecurityProtocol=[Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        if(-not (Get-Module -ListAvailable -Name ExchangeOnlineManagement -Refresh)){
            Import-Module PowerShellGet -ErrorAction Stop
            $gallery=Get-PSRepository -Name PSGallery -ErrorAction SilentlyContinue
            if(-not $gallery){Register-PSRepository -Default -ErrorAction Stop;$gallery=Get-PSRepository -Name PSGallery -ErrorAction Stop}
            if(([string]$gallery.SourceLocation).TrimEnd('/') -ne 'https://www.powershellgallery.com/api/v2'){throw 'PSGallery points to an unexpected source. Correct it before installing; no module was downloaded.'}
            if(-not (Get-PackageProvider -Name NuGet -ListAvailable -ErrorAction SilentlyContinue | Where-Object Version -ge ([version]'2.8.5.201'))){
                Write-Host 'Installing the per-user NuGet provider...'
                Install-PackageProvider -Name NuGet -MinimumVersion '2.8.5.201' -Scope CurrentUser -Force -ErrorAction Stop | Out-Null
            }
            Write-Host 'Downloading ExchangeOnlineManagement from the official PowerShell Gallery...'
            Install-Module -Name ExchangeOnlineManagement -Repository PSGallery -Scope CurrentUser -Force -AllowClobber -ErrorAction Stop
        }
        Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop
        $installed=Get-Module ExchangeOnlineManagement
        if(-not $installed -or -not (Get-Command Connect-ExchangeOnline -ErrorAction SilentlyContinue)){throw 'Exchange module installation could not be verified.'}
        Write-Host ('SUCCESS: ExchangeOnlineManagement '+$installed.Version+' imported from '+$installed.ModuleBase)
        Write-Host 'Return to Inventory Manager. The Exchange connection will continue.'
    } catch {
        Write-Host ('FAILED: '+$_.Exception.Message) -ForegroundColor Red
        throw
    } finally {
        if($transcribing){Stop-Transcript | Out-Null}
        if($locked){$gate.ReleaseMutex()};$gate.Dispose()
    }
}
function Ensure-OperatorExchangeModule {
    param([switch]$NonInteractive)
    $ErrorActionPreference='Stop'
    Assert-OperatorIdentity
    if(Get-Module -ListAvailable -Name ExchangeOnlineManagement -Refresh){return}
    if($NonInteractive){throw 'ExchangeOnlineManagement is missing. Open an interactive Exchange connection in Inventory Manager to install it for this Windows profile, then retry the scheduled action.'}
    if((Get-Variable -Name InventoryExchangeInstallRunning -Scope Script -ErrorAction SilentlyContinue) -and $script:InventoryExchangeInstallRunning){throw 'Exchange module setup is already running. Wait for its PowerShell window.'}
    $script:InventoryExchangeInstallRunning=$true;$installer=$null
    try {
        $helper=$script:InventoryOperatorHelperPath
        $signature=Get-AuthenticodeSignature -LiteralPath $helper
        if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9'){throw 'The module installer helper signature is invalid. Update Inventory Manager.'}
        Write-Host 'ExchangeOnlineManagement is missing. Opening a PowerShell installer for your Windows profile...'
        $installer=Start-OperatorProcess -Executable "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Arguments @('-NoProfile','-ExecutionPolicy','AllSigned','-File',$helper,'-InstallExchangeModule') -Visible
        while(-not $installer.WaitForExit(100)){
            if('System.Windows.Forms.Application' -as [type]){[System.Windows.Forms.Application]::DoEvents()}
        }
        if($installer.ExitCode -ne 0){throw 'Exchange module setup did not complete. Check its PowerShell window and shared Logs\ModuleSetup, then retry Connect Exchange Online.'}
        if(-not (Get-Module -ListAvailable -Name ExchangeOnlineManagement -Refresh)){throw 'The installer finished, but the module is not visible in this Windows profile. Check Logs\ModuleSetup.'}
        Write-Host 'Exchange Online module installation verified. Continuing the connection...'
    } finally {if($installer){$installer.Dispose()};$script:InventoryExchangeInstallRunning=$false}
}
function Connect-OperatorExchange {
    # -PassThru returns who signed in and the access token's lifetime so the caller can offer the sign-in to Inventory Manager's
    # 30-minute shared session. Without it nothing is returned (all other callers behave exactly as before).
    param([switch]$PassThru)
    Assert-OperatorIdentity
    Ensure-OperatorExchangeModule
    if(-not (Get-Module ExchangeOnlineManagement)){Import-Module ExchangeOnlineManagement -Global -ErrorAction Stop}
    $token=Get-OperatorCloudToken 'fb78d390-0c51-40cd-8e17-fdbfab77341b' 'https://outlook.office365.com/.default offline_access openid profile'
    $seconds=0L
    if(-not [long]::TryParse([string]$token.expires_in,[ref]$seconds)){throw 'Microsoft returned no readable Exchange token lifetime.'}
    if($seconds -le 120 -and $token.refresh_token){
        $token=Invoke-RestMethod -Method Post -Uri 'https://login.microsoftonline.com/organizations/oauth2/v2.0/token' -TimeoutSec 60 -Body @{client_id='fb78d390-0c51-40cd-8e17-fdbfab77341b';grant_type='refresh_token';refresh_token=$token.refresh_token;scope='https://outlook.office365.com/.default offline_access openid profile'} -ErrorAction Stop
        if(-not [long]::TryParse([string]$token.expires_in,[ref]$seconds)){throw 'Microsoft returned no renewed Exchange token lifetime.'}
    }
    if($seconds -le 120){throw 'Microsoft Exchange sign-in has no usable lifetime; reconnect before running account changes.'}
    $payload=$token.access_token.Split('.')[1].Replace('-','+').Replace('_','/');switch($payload.Length%4){2{$payload+='=='}3{$payload+='='}}
    $claims=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload)) | ConvertFrom-Json
    $account=@($claims.upn,$claims.unique_name,$claims.preferred_username) | Where-Object {$_} | Select-Object -First 1
    if(-not $account){throw 'Could not identify the cloud account from the Microsoft token.'}
    Connect-ExchangeOnline -AccessToken $token.access_token -UserPrincipalName $account -ShowBanner:$false -ErrorAction Stop | Out-Null
    $connected=@(Get-ConnectionInformation -ErrorAction Stop | Where-Object {$_.State -eq 'Connected' -and [string]$_.UserPrincipalName -ieq $account})
    if(-not $connected.Count){throw 'Exchange sign-in did not return a connected session for the chosen administrator.'}
    Publish-OperatorExchangeCommands $connected
    $info=$null
    if($PassThru){$info=[pscustomobject]@{Account=[string]$account;TenantId=[string]$claims.tid;AccessToken=[string]$token.access_token;ExpiresUtc=[DateTimeOffset]::UtcNow.AddSeconds($seconds)}}
    $token=$null
    if($PassThru){return $info}
}
function Publish-OperatorExchangeCommands($Connections) {
    if(-not $Connections){$Connections=@(Get-ConnectionInformation -ErrorAction Stop | Where-Object {$_.State -eq 'Connected'})}
    $paths=@($Connections | ForEach-Object {[string]$_.ModuleName} | Where-Object {$_})
    foreach($module in @(Get-Module -All | Where-Object {$_.Name -like 'tmpEXO*' -and $_.ExportedCommands.ContainsKey('Get-Recipient')})){
        $folder=if($module.Path){Split-Path -Parent $module.Path}else{''}
        if(-not $folder -or -not (Test-Path -LiteralPath $module.Path -PathType Leaf)){continue}
        if(-not @($paths | Where-Object {$_ -ieq $folder -or $_ -ieq $module.Path -or $_ -ieq $module.Name}).Count){continue}
        # Preserve the existing module instance. -Force invokes its OnRemove cleanup,
        # deleting temp files and invalidating the live connection's command context.
        Import-Module -ModuleInfo $module -Global -ErrorAction Stop -DisableNameChecking
    }
    $command=Get-Command Get-Recipient -ErrorAction SilentlyContinue
    if(-not $command -or -not $command.Module -or -not (Test-Path -LiteralPath $command.Module.Path -PathType Leaf)){
        throw 'Exchange has no usable recipient commands. Close this offboarding window, reopen it from Inventory Manager and sign in again.'
    }
}
function Connect-OperatorSharePoint([string]$Url) {
    Assert-OperatorIdentity
    $command=Get-Command Connect-SPOService -ErrorAction Stop
    if(-not $command.Parameters.ContainsKey('UseSystemBrowser')){throw 'Update the SharePoint Online module to support an embedded SU sign-in window. Desktop-browser fallback is disabled.'}
    # Explicit false avoids forwarding sign-in through Explorer to the desktop browser.
    Connect-SPOService -Url $Url -UseSystemBrowser $false -ErrorAction Stop
}

if($InstallExchangeModule){
    try{Invoke-OperatorExchangeModuleInstall;exit 0}
    catch{Write-Host ('SETUP FAILED: '+$_.Exception.Message) -ForegroundColor Red;[void](Read-Host 'Press Enter to close this installer');exit 1}
}

function ConvertTo-InventoryTicketReference {
    param([AllowEmptyString()][string]$Value)
    $trimmed = $Value.Trim()
    if ($trimmed -match '\A#?(?:IT)?([0-9]+)\z') {
        $digits = $Matches[1].TrimStart([char]'0')
        if (-not $digits) { $digits = '0' }
        return 'IT' + $digits.PadLeft(8, [char]'0')
    }
    return $trimmed
}


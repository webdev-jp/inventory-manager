<#
============================================================
 User Access Viewer - everything a user is attached to,
 in one window (GUI; audited distribution-list changes when hosted)
============================================================
 Type a user, click Look Up, and see:

   AD Groups             on-prem groups (direct + nested, and which
                         group the nested ones come through)
   Teams & M365 Groups   every Team / Microsoft 365 group they are a
                         member or owner of (cloud-only ones too)
   Other Cloud Groups    distribution lists, mail-enabled security
                         groups and cloud security groups
   Mailbox Access        shared / other mailboxes they can open or send
                         from: Full Access, Send As, Send on Behalf -
                         direct, or through a group they are in
   Access TO Their Mbx   who can open / send as THIS user's mailbox
   Entra Roles           admin roles and administrative units

 Why mailboxes need a "scan": Exchange stores mailbox permissions on
 the MAILBOX, not on the user, so nothing on a user lists which
 mailboxes they can open. "Scan Mailbox Permissions" reads every
 mailbox's permissions once and caches them (Cache\ folder); every
 lookup after that is instant. Rescan when you want fresh data.

 Everything is READ-ONLY. Nothing in AD, Entra or Exchange is changed.

 Requires:
   ActiveDirectory module (RSAT) for the AD tab
   ExchangeOnlineManagement module for the mailbox scan
       Install-Module ExchangeOnlineManagement -Scope CurrentUser
   Entra sign-in: Directory.Read.All (delegated, consented at sign-in).
   Uses plain REST with a browser PKCE token - no Graph module, no WAM.
   Exchange: a role that can read mailbox permissions (e.g. View-Only
   Recipients / Exchange admin).

 Not covered (yet): private/shared channel membership, calendar and
 folder delegate permissions, SharePoint sharing outside of groups,
 dynamic distribution groups.

 Logs:  <script folder>\Logs\UserAccessViewer-Session.log
 Cache: <script folder>\Cache\MailboxPermissions.json
 Test:  powershell -File UserAccessViewer-GUI.ps1 -SelfTest
============================================================
#>

#Requires -Version 5.1
param(
    [switch]$SelfTest,
    # Optional - pre-fills the user box and runs Look Up on start (Inventory Manager passes this).
    [string]$User, [switch]$LibraryOnly,
    # Path to an exported SU credential (Inventory Manager passes this). The AD lookups run as that
    # account, never as the Windows session. Deleted once read.
    [string]$CredentialFile,
    # Inventory Manager's Access tab. Zero preserves the standalone viewer.
    [long]$HostWindow = 0, [int]$HostProcessId = 0,
    [string]$AuditDirectory, [switch]$UseBrowserSso, [string]$MembershipPipe, [string]$BatchUsersBase64, [ValidateSet('Add','Remove')][string]$BatchOperation = 'Add', [ValidateSet('Distribution','License')][string]$BatchKind='Distribution')
# Fail closed unless the helper inherits the authenticated app's actual SU Windows token.
$operatorHelper = Join-Path $PSScriptRoot 'OperatorIdentity.ps1'
$operatorSignature = Get-AuthenticodeSignature -LiteralPath $operatorHelper
if ($operatorSignature.Status -ne 'Valid' -or $operatorSignature.SignerCertificate.Thumbprint -ne '6D786FF0381BD59A3969E028C0910F0BB49D50F9') { throw 'The SU identity helper signature is invalid. Update Inventory Manager.' }
. $operatorHelper


Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$script:AppTitle = "User Access Viewer"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

# ===========================================================
# Constants / state
# ===========================================================

# Microsoft's pre-registered "Microsoft Graph Command Line Tools" public client.
$script:ClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e"
$script:GraphScopes = @("Directory.Read.All")
# Microsoft's own public client that the ExchangeOnlineManagement module signs in with.
$script:ExoClientId = "fb78d390-0c51-40cd-8e17-fdbfab77341b"
$script:ExoScope = "https://outlook.office365.com/.default offline_access openid profile"

$script:TenantId = $null
$script:Auth = $null
$script:ExoRs = $null
$script:ExoConnected = $false
$script:ExoAccount = ""
$script:ExoTok = $null
$script:CancelRequested = $false
$script:Busy = $false
$script:Cache = $null
$script:Current = $null      # last looked-up user (for re-matching after a rescan / export name)

$script:Rows = @{}
foreach ($k in @("AD", "Teams", "Cloud", "Mbx", "Theirs", "Roles", "DL")) { $script:Rows[$k] = New-Object System.Collections.Generic.List[object] }

# Per-user data folder, not the script folder: Inventory Manager ships this script in its
# ClickOnce folder, which changes with every update - and this way the standalone copy and the
# Inventory copy share one mailbox scan.
$scriptDir = Join-Path $env:LOCALAPPDATA "UserAccessViewer"
$script:LogDir = if($AuditDirectory){$AuditDirectory}else{Join-Path $scriptDir "Logs"}
$script:CacheDir = Join-Path $scriptDir "Cache"
$script:SessionLogPath = Join-Path $script:LogDir $(if($AuditDirectory){"UserAccess_$(Get-Date -Format yyyyMMddTHHmmss)_$([guid]::NewGuid().ToString('N')).log"}else{"UserAccessViewer-Session.log"})
$script:CachePath = Join-Path $script:CacheDir "MailboxPermissions.json"
$script:SettingsPath = Join-Path $scriptDir "UserAccessViewer-Settings.json"
foreach ($d in @($script:LogDir, $script:CacheDir)) { if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null } }

# ===========================================================
# Small helpers
# ===========================================================

function Wait-UI([double]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 100
    }
}

function Write-Log([string]$Text) {
    $Text = $Text -replace '(?i)Bearer\s+[^\s]+', 'Bearer [redacted]'
    $Text = $Text -replace '\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+', '[token redacted]'
    $Text = $Text -replace '(?i)(access_token|refresh_token|client_secret|password)\s*[:=]\s*[^\s,;]+', '$1=[redacted]'
    try { Add-Content -Path $script:SessionLogPath -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Text" -Encoding UTF8 } catch {}
    if ($script:txtLog) {
        $script:txtLog.AppendText("[$(Get-Date -Format 'HH:mm:ss')] $Text`r`n")
        [System.Windows.Forms.Application]::DoEvents()
    }
}

function Set-Status([string]$Text) {
    if ($script:AccessBridge) { $script:AccessBridge.Status = $Text }
    if ($script:lblStatus) { $script:lblStatus.Text = "Status: $Text" }
    [System.Windows.Forms.Application]::DoEvents()
}

function New-Row {
    param([string]$Name, [string]$Type = "", [string]$Permission = "", [string]$How = "", [string]$Source = "", [string]$Mail = "", [string]$Detail = "")
    return [pscustomobject]@{ Name = $Name; Type = $Type; Permission = $Permission; How = $How; Source = $Source; Mail = $Mail; Detail = $Detail }
}

# Normalises an identity string for matching: trims, drops a "DOMAIN\" prefix, lowercases.
function Get-Key([string]$s) {
    if (-not $s) { return "" }
    $s = $s.Trim()
    if ($s -match '^[^\\@\s]+\\(.+)$') { $s = $Matches[1] }
    return $s.ToLowerInvariant()
}

# RFC 4515 escaping for a value placed inside an LDAP filter.
function ConvertTo-LdapFilterValue([string]$s) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $s.ToCharArray()) {
        switch ($ch) {
            '\' { [void]$sb.Append('\5c') }
            '*' { [void]$sb.Append('\2a') }
            '(' { [void]$sb.Append('\28') }
            ')' { [void]$sb.Append('\29') }
            ([char]0) { [void]$sb.Append('\00') }
            default { [void]$sb.Append($ch) }
        }
    }
    return $sb.ToString()
}

function Get-CnFromDn([string]$Dn) {
    if ($Dn -match '^CN=((?:\\,|[^,])+)') { return ($Matches[1] -replace '\\,', ',') }
    return $Dn
}

function Get-Settings {
    if (Test-Path $script:SettingsPath) {
        try { return Get-Content $script:SettingsPath -Raw | ConvertFrom-Json } catch {}
    }
    return $null
}

function Save-Settings {
    try {
        [pscustomobject]@{ LastUser = $txtUser.Text.Trim(); AdminUpn = $txtAdmin.Text.Trim() } |
            ConvertTo-Json | Set-Content -Path $script:SettingsPath -Encoding UTF8
    } catch {}
}

# ===========================================================
# Active Directory
# ===========================================================

$script:AdCredParams = @{}
if ($CredentialFile -and (Test-Path $CredentialFile)) {
    try { $script:AdCredParams = @{ Credential = (Import-Clixml -Path $CredentialFile) } }
    catch { Write-Warning "Could not load the AD credential file: $($_.Exception.Message)" }
    finally { Remove-Item -Path $CredentialFile -Force -ErrorAction SilentlyContinue }
}

$script:AdProps = @("DisplayName", "UserPrincipalName", "mail", "SamAccountName", "Enabled", "memberOf", "DistinguishedName", "PrimaryGroup", "Title", "Department", "objectGUID")

function Test-AdAvailable {
    if (-not (Get-Module -ListAvailable ActiveDirectory)) { return $false }
    try { Import-Module ActiveDirectory -ErrorAction Stop -WarningAction SilentlyContinue; return $true } catch { return $false }
}

# Exact match on UPN / mail / sAMAccountName / proxy address first, then ambiguous name resolution.
function Find-AdUsers([string]$Text) {
    $e = ConvertTo-LdapFilterValue $Text.Trim()
    $f = "(&(objectCategory=person)(objectClass=user)(|(userPrincipalName=$e)(mail=$e)(sAMAccountName=$e)(proxyAddresses=smtp:$e)))"
    $u = @(Get-ADUser -LDAPFilter $f -Properties $script:AdProps @script:AdCredParams -ErrorAction Stop)
    if ($u.Count -eq 0) {
        $u = @(Get-ADUser -LDAPFilter "(&(objectCategory=person)(objectClass=user)(anr=$e))" -Properties $script:AdProps -ResultSetSize 50 @script:AdCredParams -ErrorAction Stop)
    }
    return ,$u
}

function Get-AdGroupRows($User) {
    $rows = New-Object System.Collections.Generic.List[object]
    $direct = @{}
    foreach ($dn in @($User.memberOf)) { $direct[$dn.ToLowerInvariant()] = $true }

    # Every group the user is in, at any depth (LDAP_MATCHING_RULE_IN_CHAIN).
    # AD expects the DN's own "\," escapes untouched here - only escape the filter metacharacters.
    $dnE = $User.DistinguishedName.Replace('*', '\2a').Replace('(', '\28').Replace(')', '\29')
    $all = @(Get-ADGroup -LDAPFilter "(member:1.2.840.113556.1.4.1941:=$dnE)" -Properties mail, description, memberOf, SamAccountName @script:AdCredParams -ErrorAction Stop)
    $byDn = @{}
    foreach ($g in $all) { $byDn[$g.DistinguishedName.ToLowerInvariant()] = $g }

    foreach ($g in $all) {
        $dnKey = $g.DistinguishedName.ToLowerInvariant()
        if ($direct.ContainsKey($dnKey)) {
            $how = "Direct"
        } else {
            # Which of the user's other groups is a member of this one?
            $via = @($all | Where-Object { @($_.memberOf | ForEach-Object { $_.ToLowerInvariant() }) -contains $dnKey } | ForEach-Object { $_.Name })
            $how = if ($via.Count) { "Nested via: " + ($via -join ", ") } else { "Nested" }
        }
        $type = "$($g.GroupCategory) - $($g.GroupScope)"
        if ($g.mail) { $type += " (mail-enabled)" }
        $rows.Add((New-Row -Name $g.Name -Type $type -How $how -Source "On-prem AD" -Mail "$($g.mail)" -Detail "$($g.description)"))
    }
    if ($User.PrimaryGroup -and -not $byDn.ContainsKey($User.PrimaryGroup.ToLowerInvariant())) {
        $rows.Add((New-Row -Name (Get-CnFromDn $User.PrimaryGroup) -Type "Security - Global" -How "Direct (primary group)" -Source "On-prem AD"))
    }
    return ,@($rows | Sort-Object Name)
}

# ===========================================================
# Entra / Graph (plain REST + browser PKCE token)
# ===========================================================

function Test-Transient($ErrorRecord) {
    $msg = "$($ErrorRecord.Exception.Message)"
    return ($msg -match '429|TooManyRequests|503|ServiceUnavailable|504|GatewayTimeout|temporarily')
}

function ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Get-JwtClaims([string]$Token) {
    try {
        $part = $Token.Split('.')[1].Replace('-', '+').Replace('_', '/')
        switch ($part.Length % 4) { 2 { $part += '==' } 3 { $part += '=' } }
        return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($part)) | ConvertFrom-Json
    } catch { return $null }
}

function Get-AuthTenant {
    if ($script:TenantId) { return $script:TenantId }
    return "organizations"
}

function Invoke-TokenRequest([hashtable]$Body, [string]$ClientId = $script:ClientId) {
    $Body["client_id"] = $ClientId
    $requestId=[guid]::NewGuid().ToString()
    try {
        $response=Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$(Get-AuthTenant)/oauth2/v2.0/token" `
            -Headers @{'client-request-id'=$requestId;'return-client-request-id'='true'} -Body $Body -ContentType "application/x-www-form-urlencoded" -ErrorAction Stop
        # Safe support metadata only. Never log the response or authentication material.
        $lifetime=0L
        $validLifetime=[long]::TryParse([string]$response.expires_in,[ref]$lifetime)
        Write-Log "Microsoft token response: request $requestId; UTC $([DateTimeOffset]::UtcNow.ToString('o')); lifetime seconds $(if($validLifetime){$lifetime}else{'missing/non-integer'})."
        return $response
    } catch {
        $err = $_
        $j = $null
        if ($err.ErrorDetails.Message) { try { $j = $err.ErrorDetails.Message | ConvertFrom-Json } catch {} }
        if ($j -and $j.error) { throw "Token request failed: $($j.error) - $($j.error_description)" }
        throw $err
    }
}

function Set-GraphToken($TokenResponse) {
    $claims = Get-JwtClaims $TokenResponse.access_token
    $account = if ($claims) { @($claims.upn, $claims.unique_name, $claims.preferred_username) | Where-Object { $_ } | Select-Object -First 1 } else { "" }
    $script:Auth = [pscustomobject]@{
        AccessToken  = $TokenResponse.access_token
        RefreshToken = if ($TokenResponse.refresh_token) { $TokenResponse.refresh_token } elseif ($script:Auth) { $script:Auth.RefreshToken } else { $null }
        ExpiresOn    = (Get-Date).AddSeconds([int]$TokenResponse.expires_in - 60)
        Scopes       = @("$($TokenResponse.scope)".Split(' ') | ForEach-Object { $_ -replace '^https://graph\.microsoft\.com/', '' } | Where-Object { $_ })
        Account      = $account
        TenantId     = if ($claims) { $claims.tid } else { "" }
    }
}

# Browser sign-in (auth code + PKCE on http://localhost) for any public client.
# Inventory Manager can allow Microsoft's existing browser session to complete sign-in.
function Invoke-BrowserSignIn([string]$ClientId, [string]$ScopeStr, [string]$LoginHint = "", [switch]$ForceLogin) {
    $scopeStr = $ScopeStr

    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $buf = New-Object byte[] 32; $rng.GetBytes($buf); $verifier = ConvertTo-Base64Url $buf
    $rng.GetBytes($buf); $state = ConvertTo-Base64Url $buf
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $challenge = ConvertTo-Base64Url ($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))

    $probe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
    $redirect = "http://localhost:$port/"

    $listener = New-Object System.Net.HttpListener
    $listener.Prefixes.Add($redirect)
    $listener.Start()
    try {
        $url = "https://login.microsoftonline.com/$(Get-AuthTenant)/oauth2/v2.0/authorize" +
            "?client_id=$ClientId&response_type=code&response_mode=query" +
            "&redirect_uri=$([Uri]::EscapeDataString($redirect))" +
            "&scope=$([Uri]::EscapeDataString($scopeStr))" +
            "&state=$state&code_challenge=$challenge&code_challenge_method=S256" +
            $(if($ForceLogin){'&prompt=login&max_age=0'}elseif(-not $UseBrowserSso){'&prompt=select_account'}else{''}) +
            $(if ($LoginHint) { "&login_hint=$([Uri]::EscapeDataString($LoginHint))" } else { "" })
        Write-Log "Browser opened - finish signing in there (waiting up to 5 minutes)..."
        Open-OperatorBrowser $url

        $deadline = (Get-Date).AddMinutes(5)
        $code = $null
        while (-not $code) {
            $task = $listener.GetContextAsync()
            while (-not $task.IsCompleted) {
                if (Test-ScanCancelled) { throw "Sign-in cancelled." }
                if ((Get-Date) -gt $deadline) { throw "Sign-in timed out (no reply from the browser within 5 minutes)." }
                [System.Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 100
            }
            $ctx = $task.Result
            $q = $ctx.Request.QueryString
            $html = $null
            if ($q["error"]) {
                $html = "<h2>Sign-in failed</h2><p>$([System.Net.WebUtility]::HtmlEncode($q['error_description']))</p>"
            } elseif ($q["code"]) {
                $html = "<h2>Signed in to User Access Viewer</h2><p>You can close this tab and go back to the app.</p>"
            }
            if ($html) {
                $bytes = [Text.Encoding]::UTF8.GetBytes("<html><body style='font-family:Segoe UI;margin:40px'>$html</body></html>")
                $ctx.Response.ContentType = "text/html; charset=utf-8"
                $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            } else {
                $ctx.Response.StatusCode = 404
            }
            $ctx.Response.Close()

            if ($q["error"]) { throw "Sign-in failed: $($q['error']) - $($q['error_description'])" }
            if ($q["code"]) {
                if ($q["state"] -ne $state) { throw "Sign-in reply didn't match this request (state mismatch) - try again." }
                $code = $q["code"]
            }
        }
    } finally {
        $listener.Close()
    }

    $tok = Invoke-TokenRequest @{
        grant_type    = "authorization_code"
        code          = $code
        redirect_uri  = $redirect
        code_verifier = $verifier
        scope         = $scopeStr
    } $ClientId
    return $tok
}

function Get-TokenAccount([string]$AccessToken) {
    $claims = Get-JwtClaims $AccessToken
    if (-not $claims) { return "" }
    return "$(@($claims.upn, $claims.unique_name, $claims.preferred_username) | Where-Object { $_ } | Select-Object -First 1)"
}

function Connect-GraphBrowser([string[]]$Scopes, [string]$LoginHint = "") {
    $scopeStr = (@($Scopes | ForEach-Object { "https://graph.microsoft.com/$_" }) + @("offline_access", "openid", "profile")) -join ' '
    $tok = Invoke-BrowserSignIn $script:ClientId $scopeStr $LoginHint
    Set-GraphToken $tok
    if ($script:Auth.TenantId) { $script:TenantId = $script:Auth.TenantId }
}

function Update-GraphTokenIfNeeded {
    if (-not $script:Auth -or -not $script:Auth.RefreshToken) { return }
    if ((Get-Date) -lt $script:Auth.ExpiresOn.AddMinutes(-5)) { return }
    Write-Log "Refreshing Entra sign-in token..."
    $scopeStr = (@($script:Auth.Scopes | Where-Object { $_ -notin @("openid", "profile", "email", "offline_access") } | ForEach-Object { "https://graph.microsoft.com/$_" }) + @("offline_access")) -join ' '
    $tok = Invoke-TokenRequest @{ grant_type = "refresh_token"; refresh_token = $script:Auth.RefreshToken; scope = $scopeStr }
    Set-GraphToken $tok
}

# Windows PowerShell 5.1 leaves ErrorDetails empty for many HTTP errors - read the response stream.
function Get-HttpErrorBody($ErrorRecord) {
    try {
        if ($ErrorRecord.ErrorDetails -and $ErrorRecord.ErrorDetails.Message) { return "$($ErrorRecord.ErrorDetails.Message)" }
        $resp = $ErrorRecord.Exception.Response
        if ($resp) {
            $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
            $body = $sr.ReadToEnd()
            $sr.Close()
            return $body
        }
    } catch {}
    return ""
}

function Invoke-GraphRest([string]$Uri) {
    $attempt = 0
    while ($true) {
        Update-GraphTokenIfNeeded
        try {
            return Invoke-RestMethod -Method Get -Uri $Uri -Headers @{ Authorization = "Bearer $($script:Auth.AccessToken)" } -ErrorAction Stop
        } catch {
            $err = $_
            $attempt++
            if ($attempt -ge 4 -or -not (Test-Transient $err)) {
                $detail = ""
                $body = Get-HttpErrorBody $err
                if ($body) {
                    try {
                        $j = $body | ConvertFrom-Json
                        if ($j.error) { $detail = "$($j.error.code): $($j.error.message)" } else { $detail = $body }
                    } catch { $detail = $body }
                }
                $status = ""
                try { $status = "HTTP $([int]$err.Exception.Response.StatusCode) " } catch {}
                if ($detail) { throw "$status$detail" }
                throw $err
            }
            Wait-UI ([math]::Pow(2, $attempt) * 2)
        }
    }
}

function Get-GraphAll([string]$Uri) {
    $items = New-Object System.Collections.Generic.List[object]
    $pages = 0
    while ($Uri -and $pages -lt 50) {
        $r = Invoke-GraphRest $Uri
        foreach ($v in @($r.value)) { if ($v) { $items.Add($v) } }
        $Uri = $r.'@odata.nextLink'
        $pages++
    }
    return ,$items
}

function Get-CloudGroupKind($G) {
    $types = @($G.groupTypes)
    $rpo = @($G.resourceProvisioningOptions)
    if ($types -contains "Unified") {
        $k = if ($rpo -contains "Team") { "Team" } else { "M365 group" }
    } elseif ($G.mailEnabled -and -not $G.securityEnabled) {
        $k = "Distribution list"
    } elseif ($G.mailEnabled -and $G.securityEnabled) {
        $k = "Mail-enabled security"
    } else {
        $k = "Security group"
    }
    if ($types -contains "DynamicMembership") { $k += " (dynamic)" }
    return $k
}

# Returns the user object plus rows for the Teams / Cloud / Roles tabs and the raw groups (for mailbox matching).
function Get-UserLicenseData([string]$Upn,[switch]$IncludeCatalog,[string]$AdUsername='') {
    Update-GraphTokenIfNeeded
    $worker=[powershell]::Create()
    $code={
        param($Token,$Upn,$IncludeCatalog,$AdUsername,$Credential)
        $ErrorActionPreference='Stop'
        [Net.ServicePointManager]::SecurityProtocol=[Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $headers=@{Authorization="Bearer $Token"}
        $base='https://graph.microsoft.com/v1.0'
        $adUser=$null
        if($AdUsername){
            Import-Module ActiveDirectory -ErrorAction Stop
            if(-not $Credential){throw 'Authenticated AD credentials are required for selected-person verification.'}
            $users=@(Get-ADUser -Identity $AdUsername -Properties UserPrincipalName,mail,DisplayName,SID -Credential $Credential -ErrorAction Stop)
            if($users.Count -ne 1 -or [string]$users[0].SamAccountName -ine $AdUsername){throw 'Selected AD identity could not be verified.'}
            $adUser=$users[0];$Upn=[string]$adUser.UserPrincipalName
            if(-not $Upn){throw 'Selected AD account has no user principal name.'}
        }
        $user=Invoke-RestMethod -Uri ("$base/users/"+[Uri]::EscapeDataString($Upn)+'?$select=id,userPrincipalName,displayName,licenseAssignmentStates,assignedLicenses,usageLocation') -Headers $headers -TimeoutSec 30 -ErrorAction Stop
        if([string]$user.userPrincipalName -ine $Upn){throw 'Selected AD and Entra user principal names do not match.'}
        $id=[guid]::Parse([string]$user.id).ToString()
        $details=New-Object 'System.Collections.Generic.List[object]'
        $uri="$base/users/$id/licenseDetails"
        $pages=0
        while($uri){
            if(++$pages -gt 50 -or -not $uri.StartsWith("$base/",[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected license response pagination; results were not loaded.'}
            $page=Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30 -ErrorAction Stop
            foreach($item in @($page.value)){if($item){$details.Add($item)}}
            $uri=$page.'@odata.nextLink'
        }
        $catalog=New-Object 'System.Collections.Generic.List[object]'
        if($IncludeCatalog){
            $uri="$base/subscribedSkus";$pages=0
            while($uri){
                if(++$pages -gt 50 -or -not $uri.StartsWith("$base/",[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected license catalog pagination.'}
                $page=Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30 -ErrorAction Stop
                foreach($item in @($page.value)){if($item){$catalog.Add($item)}}
                $uri=$page.'@odata.nextLink'
            }
        }
        [pscustomobject]@{UserId=$id;Upn=[string]$user.userPrincipalName;Ad=$adUser;UsageLocation=[string]$user.usageLocation;Details=$details.ToArray();Assignments=@($user.licenseAssignmentStates);AssignedLicenses=@($user.assignedLicenses);Catalog=$catalog.ToArray()}
    }
    [void]$worker.AddScript($code.ToString()).AddArgument($script:Auth.AccessToken).AddArgument($Upn).AddArgument([bool]$IncludeCatalog).AddArgument($AdUsername).AddArgument($script:AdCredParams.Credential)
    try {
        $handle=$worker.BeginInvoke();$deadline=[DateTimeOffset]::UtcNow.AddSeconds(90)
        while(-not $handle.IsCompleted){
            [Windows.Forms.Application]::DoEvents()
            if((Test-ScanCancelled) -or [DateTimeOffset]::UtcNow -ge $deadline){
                [void]$worker.BeginStop($null,$null)
                throw 'License loading cancelled or timed out. No license changes were made.'
            }
            Start-Sleep -Milliseconds 75
        }
        $result=@($worker.EndInvoke($handle))
        if($worker.HadErrors -or $result.Count -ne 1){throw 'Microsoft Graph could not read licenses. Check the Entra account has permission to read user license details; reconnect Entra if needed.'}
        return $result[0]
    } finally {$worker.Dispose()}
}

function Invoke-UserLicenseChange([string]$UserId,[string]$Upn,[string]$SkuId,[ValidateSet('Add','Remove')][string]$Operation) {
    Update-GraphTokenIfNeeded
    $worker=[powershell]::Create()
    $code={
        param($Token,$UserId,$Upn,$SkuId,$Operation)
        $ErrorActionPreference='Stop'
        [Net.ServicePointManager]::SecurityProtocol=[Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $id=[guid]::Parse($UserId).ToString();$sku=[guid]::Parse($SkuId).ToString()
        $headers=@{Authorization="Bearer $Token"}
        $base="https://graph.microsoft.com/v1.0/users/$id"
        $uri=$base+'?$select=id,userPrincipalName,licenseAssignmentStates,assignedLicenses,usageLocation'
        $user=Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30 -ErrorAction Stop
        if([string]$user.id -ine $id -or [string]$user.userPrincipalName -ine $Upn){throw 'User identity changed; no license change was sent.'}
        $states=@($user.licenseAssignmentStates | Where-Object {[string]$_.skuId -ieq $sku})
        if($Operation -eq 'Remove'){
            if(@($states | Where-Object {$_.assignedByGroup}).Count){throw 'This license is inherited from a group. Manage its assigning group; no license removal was sent.'}
            if(@($states | Where-Object {-not $_.assignedByGroup}).Count -ne 1){throw 'A unique direct license assignment is no longer present. Reload licenses; no removal was sent.'}
            $body=@{addLicenses=@();removeLicenses=@($sku)} | ConvertTo-Json -Compress
        }else{
            if($Operation -ne 'Add'){throw 'Unsupported license change.'}
            if($states.Count -or @($user.assignedLicenses | Where-Object {[string]$_.skuId -ieq $sku}).Count){throw 'This license is already assigned or pending. Reload licenses; no duplicate assignment was sent.'}
            if([string]::IsNullOrWhiteSpace([string]$user.usageLocation)){throw 'Set the user usage location in Entra before assigning a license.'}
            $available=New-Object 'System.Collections.Generic.List[object]'
            $catalogUri='https://graph.microsoft.com/v1.0/subscribedSkus';$pages=0
            while($catalogUri){
                if(++$pages -gt 50 -or -not $catalogUri.StartsWith('https://graph.microsoft.com/v1.0/',[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected license catalog pagination.'}
                $page=Invoke-RestMethod -Uri $catalogUri -Headers $headers -TimeoutSec 30 -ErrorAction Stop
                foreach($s in @($page.value)){if([string]$s.skuId -ieq $sku){$available.Add($s)}}
                $catalogUri=$page.'@odata.nextLink'
            }
            if($available.Count -ne 1 -or $available[0].capabilityStatus -ne 'Enabled' -or $available[0].appliesTo -ne 'User' -or
                $null -eq $available[0].prepaidUnits.enabled -or $null -eq $available[0].consumedUnits -or
                ([long]$available[0].prepaidUnits.enabled - [long]$available[0].consumedUnits) -le 0){throw 'This license no longer has a confirmed available seat. Reload the license picker.'}
            $body=@{addLicenses=@(@{skuId=$sku;disabledPlans=@()});removeLicenses=@()} | ConvertTo-Json -Depth 5 -Compress
        }
        # Exactly one write. Network failures/timeout are uncertain and never retried automatically.
        Invoke-RestMethod -Method Post -Uri "$base/assignLicense" -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 30 -ErrorAction Stop | Out-Null
        for($i=0;$i -lt 6;$i++){
            $after=Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 15 -ErrorAction Stop
            if([string]$after.id -ine $id){throw 'Readback identity did not match. License outcome is unconfirmed.'}
            if($Operation -eq 'Remove' -and @($after.assignedLicenses | Where-Object {[string]$_.skuId -ieq $sku}).Count -eq 0 -and
                @($after.licenseAssignmentStates | Where-Object {[string]$_.skuId -ieq $sku}).Count -eq 0){return 'Verified'}
            if($Operation -eq 'Add' -and @($after.assignedLicenses | Where-Object {[string]$_.skuId -ieq $sku}).Count -eq 1 -and
                @($after.licenseAssignmentStates | Where-Object {[string]$_.skuId -ieq $sku -and -not $_.assignedByGroup -and $_.state -eq 'Active' -and (-not $_.error -or $_.error -eq 'None')}).Count -eq 1){return 'Verified'}
            Start-Sleep -Seconds 2
        }
        throw 'License change was submitted but is not yet confirmed. Reload licenses before retrying.'
    }
    [void]$worker.AddScript($code.ToString()).AddArgument($script:Auth.AccessToken).AddArgument($UserId).AddArgument($Upn).AddArgument($SkuId).AddArgument($Operation)
    try {
        $handle=$worker.BeginInvoke();$deadline=[DateTimeOffset]::UtcNow.AddSeconds(90)
        while(-not $handle.IsCompleted){
            [Windows.Forms.Application]::DoEvents()
            if((Test-ScanCancelled) -or [DateTimeOffset]::UtcNow -ge $deadline){[void]$worker.BeginStop($null,$null);throw 'License change stopped or timed out; its outcome may be unconfirmed. Reload licenses before retrying.'}
            Start-Sleep -Milliseconds 75
        }
        $result=@($worker.EndInvoke($handle))
        if($worker.HadErrors){throw "License change failed or is unconfirmed: $($worker.Streams.Error[0].Exception.Message)"}
        if($result.Count -ne 1 -or [string]$result[0] -ne 'Verified'){throw 'License change returned no verified result. Reload licenses before retrying.'}
        return 'Verified'
    } finally {$worker.Dispose()}
}

function Get-CloudData([string]$Upn) {
    $base = "https://graph.microsoft.com/v1.0"
    $u = Invoke-GraphRest ("$base/users/" + [Uri]::EscapeDataString($Upn) + "?`$select=id,displayName,userPrincipalName,mail,mailNickname,accountEnabled,onPremisesSyncEnabled,userType")
    $id = $u.id

    $trans = Get-GraphAll "$base/users/$id/transitiveMemberOf?`$top=999"
    $directIds = @{}
    foreach ($d in (Get-GraphAll "$base/users/$id/memberOf?`$select=id&`$top=999")) { $directIds["$($d.id)"] = $true }
    $owned = Get-GraphAll "$base/users/$id/ownedObjects?`$top=999"
    $ownedIds = @{}
    foreach ($o in $owned) { if ("$($o.'@odata.type')" -eq "#microsoft.graph.group") { $ownedIds["$($o.id)"] = $o } }

    $memberIds = @{}
    foreach ($t in $trans) { $memberIds["$($t.id)"] = $true }

    $teams = New-Object System.Collections.Generic.List[object]
    $cloud = New-Object System.Collections.Generic.List[object]
    $roles = New-Object System.Collections.Generic.List[object]
    $groups = New-Object System.Collections.Generic.List[object]
    $seen = @{}

    $all = New-Object System.Collections.Generic.List[object]
    foreach ($o in $trans) { $all.Add($o) }
    foreach ($o in $ownedIds.Values) { if ($o) { $all.Add($o) } }
    foreach ($o in $all) {
        $oid = "$($o.id)"
        if ($seen.ContainsKey($oid)) { continue }
        $seen[$oid] = $true
        $otype = "$($o.'@odata.type')"
        $isMember = $memberIds.ContainsKey($oid)
        $how = if (-not $isMember) { "Owner (not a member)" } elseif ($directIds.ContainsKey($oid)) { "Direct" } else { "Nested (via another group)" }
        if ($isMember -and $ownedIds.ContainsKey($oid)) { $how += " + Owner" }

        switch ($otype) {
            "#microsoft.graph.group" {
                $groups.Add($o)
                $kind = Get-CloudGroupKind $o
                $src = if ($o.onPremisesSyncEnabled) { "Synced from AD" } else { "Cloud-only" }
                $detail = @()
                if ($o.visibility) { $detail += "Visibility: $($o.visibility)" }
                if ($o.description) { $detail += "$($o.description)" }
                $row = New-Row -Name "$($o.displayName)" -Type $kind -How $how -Source $src -Mail "$($o.mail)" -Detail ($detail -join " | ")
                if ($kind -like "Team*" -or $kind -like "M365 group*") { $teams.Add($row) } else { $cloud.Add($row) }
            }
            "#microsoft.graph.directoryRole" {
                $roles.Add((New-Row -Name "$($o.displayName)" -Type "Entra admin role" -How $how -Detail "$($o.description)"))
            }
            "#microsoft.graph.administrativeUnit" {
                $roles.Add((New-Row -Name "$($o.displayName)" -Type "Administrative unit" -How $how -Detail "$($o.description)"))
            }
            default {
                $roles.Add((New-Row -Name "$($o.displayName)" -Type ($otype -replace '^#microsoft\.graph\.', '') -How $how))
            }
        }
    }
    return [pscustomobject]@{
        User   = $u
        Teams  = @($teams | Sort-Object Type, Name)
        Cloud  = @($cloud | Sort-Object Type, Name)
        Roles  = @($roles | Sort-Object Name)
        Groups = $groups
    }
}

# ===========================================================
# Exchange Online (background MTA runspace)
# ===========================================================

# Calling Connect-ExchangeOnline on the WinForms UI thread hangs: its sign-in
# can't marshal back through the UI thread's sync context. So every Exchange
# call runs in a background runspace while we pump messages.

function New-ExoRunspace {
    if ($script:ExoRs) { try { $script:ExoRs.CloseAsync() } catch {} }
    $rs = [runspacefactory]::CreateRunspace()
    $rs.ApartmentState = [System.Threading.ApartmentState]::MTA
    $rs.ThreadOptions = [System.Management.Automation.Runspaces.PSThreadOptions]::ReuseThread
    $rs.Open()
    $script:ExoRs = $rs
    $script:ExoConnected = $false
    $script:ExoAccount = ""
}

function Invoke-ExoAsync {
    param([string]$Script, [hashtable]$Params = @{}, [int]$TimeoutSec = 120, [string]$Label = "")
    if (-not $script:ExoRs) { throw "Not connected to Exchange Online." }
    Assert-ExchangeSession
    $ps = [powershell]::Create()
    $ps.Runspace = $script:ExoRs
    [void]$ps.AddScript($Script)
    foreach ($k in $Params.Keys) { [void]$ps.AddParameter($k, $Params[$k]) }
    $handle = $ps.BeginInvoke()
    $start = Get-Date
    $lastTick = -1
    while (-not $handle.IsCompleted) {
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 100
        $elapsed = [int]((Get-Date) - $start).TotalSeconds
        if ($Label -and $elapsed -ne $lastTick) {
            $lastTick = $elapsed
            Set-Status "$Label ($elapsed s) - click Cancel to abort."
        }
        $timedOut = ($elapsed -ge $TimeoutSec)
        if ((Test-ScanCancelled) -or $timedOut) {
            # The stuck pipeline can't be reused - drop the whole runspace.
            $old = $script:ExoRs
            $script:ExoRs = $null
            $script:ExoConnected = $false
            try { [void]$ps.BeginStop($null, $null) } catch {}
            try { $old.CloseAsync() } catch {}
            if ($timedOut) { throw "Timed out after $TimeoutSec seconds." }
            throw "Cancelled."
        }
    }
    try {
        return $ps.EndInvoke($handle)
    } catch {
        $m = $_.Exception.Message
        if ($_.Exception.InnerException) { $m = $_.Exception.InnerException.Message }
        throw $m
    } finally {
        $ps.Dispose()
    }
}

function Test-ExoConnected {
    return ($script:ExoConnected -and $null -ne $script:ExoRs -and
        (-not $script:ExoTok -or -not $script:ExoTok.SessionUntilUtc -or [DateTimeOffset]::UtcNow -lt $script:ExoTok.SessionUntilUtc))
}
function Assert-ExchangeSession {
    if(-not $script:ExoTok){return} # Initial token-based connection is not established yet.
    if($script:ExoTok.SessionUntilUtc -and [DateTimeOffset]::UtcNow -ge $script:ExoTok.SessionUntilUtc){
        $script:ExoConnected=$false
        throw 'The 30-minute Exchange session ended. Click Connect Exchange Online to sign in again.'
    }
    if($script:ExoTok.SessionId -and $MembershipPipe){
        $check=Invoke-MembershipBridge @{Kind='ExchangeValidate';SessionId=$script:ExoTok.SessionId}
        if(-not $check.Valid){$script:ExoConnected=$false;throw 'The cached Exchange session was signed out or expired. Click Connect Exchange Online again.'}
    }
}

# Connect-ExchangeOnline's own sign-in treats -UserPrincipalName as a hint only and
# silently reuses whatever account its token cache / the browser already has (e.g. the
# Windows account). So we sign in ourselves - account picker pre-filled with the admin
# UPN - refuse a different account, and hand the token to Connect-ExchangeOnline.
function Get-ExoTokenExpiry($TokenResponse, [DateTimeOffset]$ReceivedUtc) {
    # OAuth's expires_in describes this response. Resource access-token claims are not
    # a client expiry contract and may be absent or use a resource-specific format.
    $seconds=0L
    $parsed=[long]::TryParse([string]$TokenResponse.expires_in,[ref]$seconds)
    if(-not $parsed -or $seconds -le 120 -or $seconds -gt [int]::MaxValue){
        # Record only shape and parsed lifetime; never serialize a token response.
        $count=@($TokenResponse).Count
        $type=if($null -eq $TokenResponse){'null'}else{$TokenResponse.GetType().FullName}
        $lifetime=if($parsed){[string]$seconds}else{'missing or non-integer'}
        throw "Microsoft returned no usable Exchange token lifetime (response count: $count; type: $type; lifetime seconds: $lifetime). Reconnect Exchange Online."
    }
    Write-Log "Exchange response lifetime: $seconds seconds; app reuse remains limited to 30 minutes."
    return $ReceivedUtc.AddSeconds($seconds - 60)
}
function Resolve-ExoTokenResponse($TokenResponse) {
    try {
        $expiry=Get-ExoTokenExpiry $TokenResponse ([DateTimeOffset]::UtcNow)
        return [pscustomobject]@{Response=$TokenResponse;Expiry=$expiry}
    } catch {
        $seconds=0L
        if(-not [long]::TryParse([string]$TokenResponse.expires_in,[ref]$seconds) -or $seconds -lt 0 -or $seconds -gt 120 -or -not $TokenResponse.refresh_token){throw}
    }
    Write-Log 'Microsoft returned a zero/short Exchange lifetime. Requesting one fresh token before connecting; no membership changes have been attempted.'
    $originalAccount=Get-TokenAccount $TokenResponse.access_token
    $originalClaims=Get-JwtClaims $TokenResponse.access_token
    $renewed=Invoke-TokenRequest @{grant_type='refresh_token';refresh_token=$TokenResponse.refresh_token;scope=$script:ExoScope} $script:ExoClientId
    $expiry=Get-ExoTokenExpiry $renewed ([DateTimeOffset]::UtcNow)
    $renewedAccount=Get-TokenAccount $renewed.access_token
    $renewedClaims=Get-JwtClaims $renewed.access_token
    if(-not $originalAccount -or $originalAccount -ine $renewedAccount -or -not $originalClaims.tid -or $originalClaims.tid -ine $renewedClaims.tid){
        throw 'The renewed Exchange identity did not match the original sign-in. Connection stopped.'
    }
    if(-not $renewed.refresh_token){$renewed | Add-Member -NotePropertyName refresh_token -NotePropertyValue $TokenResponse.refresh_token -Force}
    return [pscustomobject]@{Response=$renewed;Expiry=$expiry}
}
function Connect-Exo([string]$AdminUpn) {
    Ensure-OperatorExchangeModule
    $cached=$null
    if($MembershipPipe){
        $reply=Invoke-MembershipBridge @{Kind='ExchangeGet';Account=$AdminUpn;TenantId="$script:TenantId"}
        if($reply.Found){$cached=$reply.Session}
    }
    if($cached){
        $tok=[pscustomobject]@{access_token=$cached.AccessToken;refresh_token=$null;expires_in=([DateTimeOffset]$cached.TokenExpiresUtc - [DateTimeOffset]::UtcNow).TotalSeconds}
        $until=[DateTimeOffset]$cached.SessionUntilUtc
        $expires=[DateTimeOffset]$cached.TokenExpiresUtc
        Set-Status 'Reusing your recent Exchange sign-in...'
    }else{
        Set-Status "Waiting for Exchange Online sign-in in your browser - pick $(if ($AdminUpn) { $AdminUpn } else { 'your admin account' })..."
        $tok = Invoke-BrowserSignIn $script:ExoClientId $script:ExoScope $AdminUpn -ForceLogin:([bool]$MembershipPipe)
        $resolved=Resolve-ExoTokenResponse $tok
        $tok=$resolved.Response;$expires=$resolved.Expiry
        $until=[DateTimeOffset]::UtcNow.AddMinutes(30)
    }
    $account = Get-TokenAccount $tok.access_token
    if ($AdminUpn -and $account -and $account -ne $AdminUpn) {
        throw "You signed in as $account, but the admin UPN box says $AdminUpn. Not connecting - click Connect again and pick $AdminUpn in the browser (use 'Use another account' if it isn't listed)."
    }
    $claims = Get-JwtClaims $tok.access_token
    if ($claims -and $claims.tid) { $script:TenantId = "$($claims.tid)" }

    $script:ExoTok=$null
    New-ExoRunspace
    $code = @'
param($Token, $Upn)
Import-Module ExchangeOnlineManagement -ErrorAction Stop
Connect-ExchangeOnline -AccessToken $Token -UserPrincipalName $Upn -ShowBanner:$false -ErrorAction Stop
$c = @(Get-ConnectionInformation | Where-Object { $_.State -eq "Connected" }) | Select-Object -First 1
if ($c) { "$($c.UserPrincipalName)" } else { throw "Connect-ExchangeOnline returned but no connected session was found." }
'@
    try {$out = @(Invoke-ExoAsync $code @{ Token = $tok.access_token; Upn = $account } 180 "Connecting to Exchange Online as $account")}
    catch {
        if($cached){[void](Invoke-MembershipBridge @{Kind='ExchangeClear'})}
        throw 'Exchange connection failed. Click Connect Exchange Online again; Microsoft may require fresh verification.'
    }
    $script:ExoAccount = "$($out | Select-Object -First 1)"
    if (-not $script:ExoAccount) { $script:ExoAccount = $account }
    if($script:ExoAccount -ine $account){throw 'Exchange connected as a different account. Session was not cached.'}
    if($expires -le [DateTimeOffset]::UtcNow.AddMinutes(1)){
        throw 'The Exchange sign-in lifetime ended while connecting. Reconnect Exchange Online.'
    }
    $sessionId=''
    if($MembershipPipe -and -not $cached){
        $saved=Invoke-MembershipBridge @{Kind='ExchangeStore';Account=$account;TenantId="$($claims.tid)";Token=$tok.access_token;TokenExpiresUtc=$expires.ToString('o')}
        $until=[DateTimeOffset]$saved.Session.SessionUntilUtc;$sessionId=$saved.Session.SessionId
    }elseif($cached){$sessionId=$cached.SessionId}
    $script:ExoConnected = $true
    $script:ExoTok = [pscustomobject]@{
        Access = $tok.access_token; Refresh = $tok.refresh_token; ExpiresOn = $expires.LocalDateTime
        Account = $account; Version = 0; MainVersion = 0; SessionUntilUtc=$until;SessionId=$sessionId
    }
    Write-Log "Exchange sign-in $(if($cached){'reused'}else{'established'}) for $account; app session ends at $($until.LocalDateTime.ToString('HH:mm'))."
}

# A token-based EXO session dies when its token expires (~1 hour). Returns a current access
# token, refreshing it (and bumping Version, so every scan connection reconnects) when it's close.
function Get-ExoAccessToken {
    if (-not $script:ExoTok) { throw "Not connected to Exchange Online." }
    Assert-ExchangeSession
    if ((Get-Date) -ge $script:ExoTok.ExpiresOn.AddMinutes(-10)) {
        if (-not $script:ExoTok.Refresh) { throw "The Exchange Online sign-in expired - click Connect Exchange Online again." }
        Write-Log "Renewing the Exchange Online token..."
        $tok = Invoke-TokenRequest @{ grant_type = "refresh_token"; refresh_token = $script:ExoTok.Refresh; scope = $script:ExoScope } $script:ExoClientId
        if ($tok.refresh_token) { $script:ExoTok.Refresh = $tok.refresh_token }
        $script:ExoTok.Access = $tok.access_token
        $script:ExoTok.ExpiresOn = (Get-ExoTokenExpiry $tok ([DateTimeOffset]::UtcNow)).LocalDateTime
        $script:ExoTok.Version++
    }
    return $script:ExoTok.Access
}

# Reconnects the main runspace if the token was renewed since it last connected.
function Update-ExoTokenIfNeeded {
    $token = Get-ExoAccessToken
    if ($script:ExoTok.MainVersion -ne $script:ExoTok.Version) {
        [void](Invoke-ExoAsync 'param($Token, $Upn) Connect-ExchangeOnline -AccessToken $Token -UserPrincipalName $Upn -ShowBanner:$false -ErrorAction Stop' @{ Token = $token; Upn = $script:ExoTok.Account } 120 "Renewing Exchange Online session")
        $script:ExoTok.MainVersion = $script:ExoTok.Version
    }
}

$script:ScanWorkers = 4

# Reads every mailbox's permissions once. Returns the cache object (also saved to disk).
# Full Access + Send As are read per mailbox on several Exchange connections at once. (The
# org-wide Get-EXORecipientPermission ran 10+ minutes with no progress on 654 mailboxes.)
function Test-ScanCancelled {
    return ($script:CancelRequested -or ($script:AccessBridge -and $script:AccessBridge.Cancel))
}
function Save-MailboxSnapshot($Snapshot) {
    $path = if ($Snapshot.Complete) { $script:CachePath } else { $script:CachePath + '.partial' }
    $temp = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $Snapshot | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $temp -Encoding UTF8
        Move-Item -LiteralPath $temp -Destination $path -Force
    } catch { Write-Log "Could not save mailbox scan: $($_.Exception.Message)" }
    finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
}
function Invoke-MailboxScan {
    param([scriptblock]$OnSnapshot)
    Update-ExoTokenIfNeeded
    $listing = @'
Get-EXOMailbox -ResultSize Unlimited -RecipientTypeDetails UserMailbox,SharedMailbox,RoomMailbox,EquipmentMailbox -Properties GrantSendOnBehalfTo,ForwardingSmtpAddress,ForwardingAddress,DeliverToMailboxAndForward -ErrorAction Stop | ForEach-Object {
 [pscustomobject]@{ Name="$($_.Name)";Alias="$($_.Alias)";DisplayName="$($_.DisplayName)";PrimarySmtp="$($_.PrimarySmtpAddress)";Upn="$($_.UserPrincipalName)";ObjectId="$($_.ExternalDirectoryObjectId)";Guid="$($_.Guid)";Type="$($_.RecipientTypeDetails)";SendOnBehalf=@($_.GrantSendOnBehalfTo | ForEach-Object {"$_"});ForwardSmtp="$($_.ForwardingSmtpAddress)";Forward="$($_.ForwardingAddress)";KeepCopy=[bool]$_.DeliverToMailboxAndForward }
}
'@
    $mailboxes = @(Invoke-ExoAsync $listing @{} 180 'Listing mailboxes')
    $batchCode = @'
param($Id,$Token,$Upn)
$ErrorActionPreference='Stop'
if ($Token) { Import-Module ExchangeOnlineManagement; Connect-ExchangeOnline -AccessToken $Token -UserPrincipalName $Upn -ShowBanner:$false -ErrorAction Stop }
foreach($kind in @('FA','SA')) {
 for($attempt=1;$attempt -le 2;$attempt++) {
  try {
   if($kind -eq 'FA') {
    $rows=@(Get-EXOMailboxPermission -Identity $Id -ErrorAction Stop | Where-Object {-not $_.IsInherited -and "$($_.User)" -notmatch '^NT AUTHORITY\\'} | ForEach-Object {[pscustomobject]@{Kind='FA';Mailbox=$Id;User="$($_.User)";Rights=(@($_.AccessRights)-join ',');Deny=[bool]$_.Deny}})
   } else {
    $rows=@(Get-EXORecipientPermission -Identity $Id -AccessRights SendAs -ErrorAction Stop | Where-Object {"$($_.Trustee)" -notmatch '^NT AUTHORITY\\'} | ForEach-Object {[pscustomobject]@{Kind='SA';Mailbox=$Id;User="$($_.Trustee)";Rights='SendAs';Deny=("$($_.AccessControlType)" -eq 'Deny')}})
   }
   $rows; break
  } catch {
   if($attempt -eq 2) { [pscustomobject]@{Kind='ERR';Mailbox=$Id;Permission=$kind;Reason=$_.Exception.Message} }
   else { Start-Sleep -Seconds 2 }
  }
 }
}
'@
    $queue = New-Object 'System.Collections.Generic.Queue[string]'
    foreach($m in $mailboxes) { $queue.Enqueue($m.PrimarySmtp) }
    $workers=New-Object 'System.Collections.Generic.List[object]'
    $full=New-Object 'System.Collections.Generic.List[object]'; $send=New-Object 'System.Collections.Generic.List[object]'
    $failures=New-Object 'System.Collections.Generic.List[object]'; $completed=New-Object 'System.Collections.Generic.List[string]'
    $last=[datetime]::MinValue; $stopped=$false; $fatal=''
    function Snapshot([bool]$Complete) {
        $unscanned=@($mailboxes | Where-Object {$completed -notcontains $_.PrimarySmtp} | ForEach-Object {$_.PrimarySmtp})
        [pscustomobject]@{ScannedAt=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss');ScannedAtUtc=[datetime]::UtcNow.ToString('o');ScannedBy=$script:ExoAccount;TenantId=$script:TenantId;Complete=$Complete;Mailboxes=$mailboxes;FullAccess=$full.ToArray();SendAs=$send.ToArray();Errors=$failures.Count;Failures=$failures.ToArray();Completed=$completed.Count;Total=$mailboxes.Count;Unscanned=$unscanned;Stopped=$stopped;Error=$fatal}
    }
    try {
        for($i=0;$i -lt $script:ScanWorkers;$i++) {
            $own = -not ($i -eq 0 -and $script:ExoRs)
            if($own){$rs=[runspacefactory]::CreateRunspace();$rs.ApartmentState='MTA';$rs.ThreadOptions='ReuseThread';$rs.Open()}else{$rs=$script:ExoRs}
            $workers.Add([pscustomobject]@{Rs=$rs;Own=$own;Ps=$null;Handle=$null;Id='';Version=-1;Started=[datetime]::MinValue;Dead=$false})
        }
        while($queue.Count -gt 0 -or @($workers | Where-Object {$_.Ps}).Count -gt 0) {
            if(Test-ScanCancelled) {$stopped=$true;break}
            foreach($wk in $workers) {
                if($wk.Ps -and -not $wk.Handle.IsCompleted -and ((Get-Date)-$wk.Started).TotalSeconds -gt 120) {
                    $failures.Add([pscustomobject]@{Mailbox=$wk.Id;Permission='All';Reason='Timed out after 120 seconds'})
                    [void]$wk.Ps.BeginStop($null,$null);$wk.Rs.CloseAsync();$wk.Ps=$null;$wk.Dead=$true
                }
                if($wk.Ps -and $wk.Handle.IsCompleted) {
                    try {
                        foreach($r in @($wk.Ps.EndInvoke($wk.Handle))) {
                            switch($r.Kind) {'FA' {$full.Add($r)} 'SA' {$send.Add($r)} 'ERR' {$failures.Add($r)}}
                        }
                        $completed.Add($wk.Id)
                    } catch { $failures.Add([pscustomobject]@{Mailbox=$wk.Id;Permission='All';Reason=$_.Exception.Message});$wk.Dead=$true }
                    finally {$wk.Ps.Dispose();$wk.Ps=$null}
                }
                if(-not $wk.Ps -and -not $wk.Dead -and $queue.Count -gt 0) {
                    $token=Get-ExoAccessToken
                    $wk.Id=$queue.Dequeue();$wk.Ps=[powershell]::Create();$wk.Ps.Runspace=$wk.Rs
                    [void]$wk.Ps.AddScript($batchCode).AddParameter('Id',$wk.Id)
                    if($wk.Version -ne $script:ExoTok.Version) {[void]$wk.Ps.AddParameter('Token',$token).AddParameter('Upn',$script:ExoTok.Account);$wk.Version=$script:ExoTok.Version}
                    $wk.Started=Get-Date;$wk.Handle=$wk.Ps.BeginInvoke()
                }
            }
            if(@($workers | Where-Object {-not $_.Dead}).Count -eq 0) {$fatal='All connections failed or timed out';break}
            if(((Get-Date)-$last).TotalSeconds -ge 2) {
                $last=Get-Date
                Set-Status "Mailbox scan: $($completed.Count)/$($mailboxes.Count), $($failures.Count) failed permission reads. Stop keeps partial results."
                if($OnSnapshot) {& $OnSnapshot (Snapshot $false)}
            }
            [System.Windows.Forms.Application]::DoEvents();Start-Sleep -Milliseconds 100
        }
    } catch {$fatal=$_.Exception.Message}
    finally {
        foreach($wk in $workers) {
            if($wk.Ps){try{[void]$wk.Ps.BeginStop($null,$null)}catch{}}
            if($wk.Own -or $wk.Ps -or $wk.Dead){try{$wk.Rs.CloseAsync()}catch{};if(-not $wk.Own){$script:ExoRs=$null;$script:ExoConnected=$false}}
        }
    }
    $cache=Snapshot (-not $stopped -and -not $fatal -and $failures.Count -eq 0 -and $completed.Count -eq $mailboxes.Count)
    foreach($failure in $cache.Failures){Write-Log "Permission read failed: $($failure.Mailbox) [$($failure.Permission)] $($failure.Reason)"}
    if(-not $cache.Complete){Write-Log "PARTIAL scan: $($cache.Completed)/$($cache.Total) completed; $(@($cache.Unscanned).Count) unscanned; stopped=$($cache.Stopped). $($cache.Error)"}
    Save-MailboxSnapshot $cache
    if($OnSnapshot){& $OnSnapshot $cache}
    return $cache
}

function Import-MailboxCache {
    if (-not (Test-Path $script:CachePath)) { return $null }
    try { return (Get-Content $script:CachePath -Raw | ConvertFrom-Json) } catch { Write-Log "Mailbox cache unreadable: $($_.Exception.Message)"; return $null }
}

# ===========================================================
# Matching the user (and their groups) against mailbox permissions
# ===========================================================

function Add-Token($Set, [string]$Value, $Label = $true) {
    $k = Get-Key $Value
    if ($k -and -not $Set.ContainsKey($k)) { $Set[$k] = $Label }
}

function Get-MailboxIndex($Cache) {
    $idx = @{}
    foreach ($m in @($Cache.Mailboxes)) {
        foreach ($v in @($m.Name, $m.Alias, $m.DisplayName, $m.PrimarySmtp, $m.Upn, $m.ObjectId, $m.Guid)) { Add-Token $idx $v $m }
    }
    return $idx
}

# $UserValues: strings that identify the user. $Groups: objects with Name + Keys (strings identifying each group).
function New-IdentitySet($Cache, [string[]]$UserValues, $Groups) {
    $user = @{}
    foreach ($v in $UserValues) { Add-Token $user $v }
    # Pull in the user's own mailbox names (Name / Alias / Guid), so every permission format matches.
    $own = $null
    foreach ($m in @($Cache.Mailboxes)) {
        if ($user.ContainsKey((Get-Key $m.Upn)) -or $user.ContainsKey((Get-Key $m.PrimarySmtp)) -or $user.ContainsKey((Get-Key $m.ObjectId))) { $own = $m; break }
    }
    if ($own) { foreach ($v in @($own.Name, $own.Alias, $own.DisplayName, $own.PrimarySmtp, $own.Upn, $own.ObjectId, $own.Guid)) { Add-Token $user $v } }
    $grp = @{}
    foreach ($g in @($Groups)) { foreach ($v in @($g.Keys)) { Add-Token $grp $v $g.Name } }
    return [pscustomobject]@{ User = $user; Groups = $grp; Own = $own }
}

function Resolve-Trustee($Id, [string]$Trustee) {
    $k = Get-Key $Trustee
    if (-not $k) { return $null }
    if ($Id.User.ContainsKey($k)) { return "Direct" }
    if ($Id.Groups.ContainsKey($k)) { return "Via group: $($Id.Groups[$k])" }
    return $null
}

function Get-PermissionLabel([string]$Rights) {
    switch -Regex ($Rights) {
        '^FullAccess$' { return "Full Access" }
        '^SendAs$' { return "Send As" }
        default { return $Rights }
    }
}

function Get-MailboxTypeLabel([string]$Type) {
    switch ($Type) {
        "SharedMailbox" { return "Shared mailbox" }
        "UserMailbox" { return "User mailbox" }
        "RoomMailbox" { return "Room" }
        "EquipmentMailbox" { return "Equipment" }
        default { return $Type }
    }
}

# Returns @{ Access = rows (mailboxes the user can use); Theirs = rows (who can use the user's mailbox) }.
function Get-MailboxRows($Cache, $Id) {
    $access = New-Object System.Collections.Generic.List[object]
    $theirs = New-Object System.Collections.Generic.List[object]
    $idx = Get-MailboxIndex $Cache
    $ownKey = if ($Id.Own) { Get-Key $Id.Own.PrimarySmtp } else { "" }

    $perms = New-Object System.Collections.Generic.List[object]
    foreach ($p in @($Cache.FullAccess)) { if ($p) { $perms.Add($p) } }
    foreach ($p in @($Cache.SendAs)) { if ($p) { $perms.Add($p) } }
    foreach ($m in @($Cache.Mailboxes)) {
        foreach ($t in @($m.SendOnBehalf)) { if ($t) { $perms.Add([pscustomobject]@{ Mailbox = $m.PrimarySmtp; User = "$t"; Rights = "Send on Behalf"; Deny = $false }) } }
    }

    foreach ($p in $perms) {
        $mk = Get-Key $p.Mailbox
        $mbx = if ($idx.ContainsKey($mk)) { $idx[$mk] } else { $null }
        $isOwn = ($mbx -and $ownKey -and (Get-Key $mbx.PrimarySmtp) -eq $ownKey)
        $perm = Get-PermissionLabel $p.Rights
        $detail = if ($p.Deny) { "DENY entry" } else { "" }

        if ($isOwn) {
            if ((Resolve-Trustee $Id $p.User) -eq "Direct") { continue }   # the user's own rights on their own mailbox
            $tmbx = if ($idx.ContainsKey((Get-Key $p.User))) { $idx[(Get-Key $p.User)] } else { $null }
            $who = if ($tmbx) { $tmbx.DisplayName } else { $p.User }
            $wtype = if ($tmbx) { Get-MailboxTypeLabel $tmbx.Type } else { "User or group" }
            $wmail = if ($tmbx) { $tmbx.PrimarySmtp } else { "" }
            $theirs.Add((New-Row -Name $who -Type $wtype -Permission $perm -How "Granted on this user's mailbox" -Mail $wmail -Detail $detail))
            continue
        }

        $how = Resolve-Trustee $Id $p.User
        if (-not $how) { continue }
        if ($mbx) {
            $access.Add((New-Row -Name $mbx.DisplayName -Type (Get-MailboxTypeLabel $mbx.Type) -Permission $perm -How $how -Mail $mbx.PrimarySmtp -Detail $detail))
        } else {
            # Send As on something that isn't a mailbox (e.g. a distribution list).
            $access.Add((New-Row -Name $p.Mailbox -Type "Other recipient" -Permission $perm -How $how -Detail $detail))
        }
    }
    return [pscustomobject]@{
        Access = @($access | Sort-Object Name, Permission)
        Theirs = @($theirs | Sort-Object Name, Permission)
    }
}

# ===========================================================
# Self test (no GUI, no tenant) - powershell -File ... -SelfTest
# ===========================================================

function Invoke-OffboardingAccessWorker {
    param($Target, $Bridge, [bool]$IncludeMailboxes, [bool]$Refresh, [string]$ExportDirectory)
    $directSendAsChecked=$false
    $script:ReportRows=@()
    $script:AccessBridge=$Bridge
    $script:CancelRequested=$false
    $rows=New-Object 'System.Collections.Generic.List[object]'
    $groups=New-Object 'System.Collections.Generic.List[object]'
    $values=New-Object 'System.Collections.Generic.List[string]'
    foreach($v in @($Target.SamAccountName,$Target.UserPrincipalName,$Target.mail,$Target.Name,$Target.DisplayName,$Target.SID)) {if($v){$values.Add("$v")}}
    foreach($dn in @($Target.MemberOf)) {
        $name=Get-CnFromDn $dn
        $groups.Add([pscustomobject]@{Name=$name;Keys=@($name,$dn)})
        $rows.Add([pscustomobject]@{Category='AD group';Name=$name;Type='On-prem AD';Permission='';How='Direct';Email='';Note="Removed by 'Remove all group memberships'"})
    }
    function Publish($Cache, [string]$Label) {
        $output=New-Object 'System.Collections.Generic.List[object]'
        foreach($r in $rows){$output.Add($r)}
        if($Cache -and $IncludeMailboxes) {
            $identity=New-IdentitySet $Cache $values.ToArray() $groups.ToArray()
            $matched=Get-MailboxRows $Cache $identity
            foreach($r in $matched.Access) {
                if($directSendAsChecked -and $r.Permission -eq 'Send As' -and $r.How -eq 'Direct'){continue}
                $note=if($r.How -like 'Via group*'){'Access through group; confirm group removal'}else{'NOT removed by this tool - remove by hand if needed'}
                $output.Add([pscustomobject]@{Category='Mailbox access';Name=$r.Name;Type=$r.Type;Permission=$r.Permission;How=$r.How;Email=$r.Mail;Note="Saved mailbox data ($($Cache.ScannedAt)); not rechecked by the user check. $note. $($r.Detail)"})
            }
            foreach($r in $matched.Theirs) {$output.Add([pscustomobject]@{Category='Access TO their mailbox';Name=$r.Name;Type=$r.Type;Permission=$r.Permission;How=$r.How;Email=$r.Mail;Note="Saved mailbox data ($($Cache.ScannedAt)). $($r.Detail)"})}
            if($Refresh) { foreach($failure in @($Cache.Failures)) {if($failure){$output.Add([pscustomobject]@{Category='Scan incomplete';Name=$failure.Mailbox;Type='Mailbox';Permission=$failure.Permission;How='Not verified';Email=$failure.Mailbox;Note=$failure.Reason})}}
            foreach($missing in @($Cache.Unscanned)) {if($missing){$output.Add([pscustomobject]@{Category='Not scanned';Name=$missing;Type='Mailbox';Permission='';How='Not verified';Email=$missing;Note='No current permission check completed'})}}
            } elseif($Cache.Errors -gt 0 -or @($Cache.Unscanned).Count -gt 0) {$output.Add([pscustomobject]@{Category="Coverage";Name="Saved mailbox scan incomplete";Type="";Permission="";How="Not verified";Email="";Note="Some mailboxes were not checked. Use Scan all mailboxes for a full refresh."})}
            if($Cache.Errors -gt 0 -and -not $Cache.Failures){$output.Add([pscustomobject]@{Category='Scan incomplete';Name='Previous scan';Type='';Permission='';How='Not verified';Email='';Note="$($Cache.Errors) mailbox reads failed; refresh for details"})}
            $Label += " | Mailbox data: $($Cache.ScannedAt), $($Cache.ScannedBy)"
            if($Cache.PSObject.Properties['Complete'] -and -not $Cache.Complete){$Label += " | PARTIAL $($Cache.Completed)/$($Cache.Total)"}
        }
        $script:ReportRows=$output.ToArray()
        $Bridge.Rows=$script:ReportRows
        $Bridge.Status=$Label
        $Bridge.Revision=[int]$Bridge.Revision+1
    }
    $cache=$null
    try {
        if($IncludeMailboxes){$cache=Import-MailboxCache}
        Publish $cache 'Saved results; cloud memberships not refreshed yet. Read-only.'
        if(Test-ScanCancelled){return}
        Set-Status 'Sign in to read cloud memberships in your browser...'
        try {
            if($script:Auth){Update-GraphTokenIfNeeded}else{Connect-GraphBrowser @('Directory.Read.All')}
            if($cache -and (-not $cache.TenantId -or $cache.TenantId -ne $script:TenantId)) {
                $cache=$null;Publish $null 'Saved mailbox cache is unverified or belongs to another tenant. Scan all mailboxes.'
            }
            $cloud=Get-CloudData $Target.UserPrincipalName
            foreach($g in $cloud.Groups){$groups.Add([pscustomobject]@{Name="$($g.displayName)";Keys=@($g.displayName,$g.mail,$g.mailNickname,$g.id)})}
            foreach($v in @($cloud.User.id,$cloud.User.mail,$cloud.User.mailNickname,$cloud.User.displayName)) {if($v){$values.Add("$v")}}
            foreach($r in @($cloud.Teams)+@($cloud.Cloud)+@($cloud.Roles)) {
                $note=if($r.Source -eq 'Synced from AD'){'Synced from AD; confirm membership removal'}else{'NOT removed by this tool - remove by hand if needed'}
                $rows.Add([pscustomobject]@{Category='Cloud access';Name=$r.Name;Type=$r.Type;Permission=$r.Permission;How=$r.How;Email=$r.Mail;Note=$note})
            }
        } catch {
            $rows.Add([pscustomobject]@{Category='Cloud check incomplete';Name=$Target.UserPrincipalName;Type='';Permission='';How='Not verified';Email='';Note=$_.Exception.Message})
        }
        if(-not (Test-ScanCancelled)) {
            try {
                $upn=[string]$Target.UserPrincipalName
                if([string]::IsNullOrWhiteSpace($upn)){throw 'Selected user has no UPN; no distribution query was sent.'}
                if(-not (Test-ExoConnected)){Connect-Exo ''}
                Update-ExoTokenIfNeeded
                $distribution=@(Invoke-ExoAsync -TimeoutSec 120 -Label "Checking distribution memberships for $upn only" -Params @{Upn=$upn} -Script ({
                    param([string]$Upn)
                    $ErrorActionPreference='Stop'
                    if([string]::IsNullOrWhiteSpace($Upn)){throw 'A selected user is required.'}
                    $recipient=Get-Recipient -Identity $Upn -ErrorAction Stop
                    if(-not $recipient.DistinguishedName){throw 'Exchange recipient has no distinguished name.'}
                    $queue=New-Object 'System.Collections.Generic.Queue[object]'
                    $seen=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
                    $queue.Enqueue([pscustomobject]@{Dn=[string]$recipient.DistinguishedName;Via='Direct'})
                    while($queue.Count -gt 0){
                        $node=$queue.Dequeue()
                        $escaped=$node.Dn.Replace("'","''")
                        foreach($g in @(Get-DistributionGroup -Filter "Members -eq '$escaped'" -ResultSize Unlimited -ErrorAction Stop)){
                            if(-not $g.DistinguishedName){throw 'A distribution group returned no distinguished name; nesting is incomplete.'}
                            if(-not $seen.Add([string]$g.DistinguishedName)){continue}
                            [pscustomobject]@{Name=[string]$g.DisplayName;Mail=[string]$g.PrimarySmtpAddress;Type=[string]$g.RecipientTypeDetails;How=$node.Via;Dn=[string]$g.DistinguishedName;Synced=($g.IsDirSynced -eq $true)}
                            $queue.Enqueue([pscustomobject]@{Dn=[string]$g.DistinguishedName;Via="Nested via $($g.DisplayName)"})
                        }
                    }
                }.ToString()))
                # Replace Graph's overlapping rows only after the Exchange query succeeds.
                for($i=$rows.Count-1;$i -ge 0;$i--){if($rows[$i].Category -eq 'Cloud access' -and $rows[$i].Type -in @('Distribution list','Mail-enabled security')){$rows.RemoveAt($i)}}
                foreach($g in $distribution){
                    $groups.Add([pscustomobject]@{Name=$g.Name;Keys=@($g.Name,$g.Mail,$g.Dn)})
                    $note=if($g.Synced){'Synced from AD; manage membership in AD.'}else{'Cloud-managed; membership is not removed automatically by this report.'}
                    $rows.Add([pscustomobject]@{Category='Distribution lists';Name=$g.Name;Type=$g.Type;Permission='Membership';How=$g.How;Email=$g.Mail;Note=$note})
                }
                $rows.Add([pscustomobject]@{Category='Coverage';Name='Static distribution lists / mail-enabled security';Type='';Permission='Membership';How='Checked now';Email=$upn;Note="$($distribution.Count) direct/nested memberships. Exchange dynamic distribution lists are rule-based and NOT checked."})
            } catch {
                $rows.Add([pscustomobject]@{Category='Check incomplete';Name='Distribution lists';Type='';Permission='Membership';How='Not verified';Email=$Target.UserPrincipalName;Note=$_.Exception.Message})
            }
            Publish $cache 'Distribution membership check finished; see Coverage rows.'
        }
        if($IncludeMailboxes -and -not $Refresh -and -not (Test-ScanCancelled)) {
            try {
                $upn=[string]$Target.UserPrincipalName
                if([string]::IsNullOrWhiteSpace($upn)){throw 'Selected user has no UPN; no mailbox query was sent.'}
                if(-not (Test-ExoConnected)){Connect-Exo ''}
                Update-ExoTokenIfNeeded
                $direct=@(Invoke-ExoAsync -TimeoutSec 60 -Label "Checking Send As for $upn only" -Params @{Trustee=$upn} -Script ({
                    param([string]$Trustee)
                    if([string]::IsNullOrWhiteSpace($Trustee)){throw 'A selected user is required.'}
                    Get-RecipientPermission -Trustee $Trustee -AccessRights SendAs -ResultSize Unlimited -ErrorAction Stop | ForEach-Object {
                        [pscustomobject]@{Recipient="$($_.Identity)";Deny=("$($_.AccessControlType)" -eq 'Deny')}
                    }
                }.ToString()))
                $directSendAsChecked=$true
                foreach($p in $direct){$rows.Add([pscustomobject]@{Category='Mailbox access';Name=$p.Recipient;Type='Recipient';Permission='Send As';How='Direct';Email='';Note="Live selected-user query. Deny: $($p.Deny). Not removed automatically."})}
                $rows.Add([pscustomobject]@{Category='Coverage';Name='Direct Send As';Type='';Permission='Send As';How='Checked now';Email=$upn;Note="$($direct.Count) entries returned. Group grants and historical SID grants are not covered by this live query."})
            } catch {
                $rows.Add([pscustomobject]@{Category='Check incomplete';Name='Direct Send As';Type='';Permission='Send As';How='Not verified';Email=$Target.UserPrincipalName;Note=$_.Exception.Message})
            }
        }
        if($IncludeMailboxes -and -not $Refresh){
            $coverage=if($cache){"Saved results from $($cache.ScannedAt); may have changed."}else{'NOT CHECKED: no verified saved results.'}
            $rows.Add([pscustomobject]@{Category='Coverage';Name='Full Access / Send on Behalf / group mailbox grants';Type='';Permission='';How='Saved data only';Email='';Note="$coverage Use Scan all mailboxes only when a full refresh is needed."})
        }
        Publish $cache 'Selected-user check finished. See Coverage rows; saved mailbox grants are not a live complete audit.'
        if($IncludeMailboxes -and $Refresh -and -not (Test-ScanCancelled)) {
            if(-not (Test-ExoConnected)){Connect-Exo ''}
            $cache=Invoke-MailboxScan -OnSnapshot {param($snapshot) Publish $snapshot 'Fresh scan in progress; results may be incomplete.'}
            $label=if($cache.Complete){'Scan complete.'}elseif($cache.Stopped){'Stopped. Partial results kept; unscanned mailboxes are not verified.'}else{"Scan incomplete. $($cache.Error) Check failed/unscanned entries."}
            Publish $cache $label
        }
    } catch {
        $Bridge.Status="Access check incomplete: $($_.Exception.Message). Results collected so far are retained."
    } finally {
        if(Test-ScanCancelled){$Bridge.Status='Stopped. Results shown are partial/cached, not a complete current permission check.'}
        if($script:ReportRows) {
            try {
                if(-not(Test-Path -LiteralPath $ExportDirectory)){New-Item -ItemType Directory -Path $ExportDirectory -Force | Out-Null}
                $safe=$Target.SamAccountName -replace '[^a-zA-Z0-9_.-]','_'
                $csv=Join-Path $ExportDirectory "Access_${safe}_$(Get-Date -Format yyyyMMdd_HHmmss).csv"
                $script:ReportRows | Select-Object @{n='User';e={$Target.SamAccountName}},Category,Name,Type,Permission,How,Email,Note,@{n='ReportStatus';e={$Bridge.Status}} | Export-Csv -LiteralPath $csv -NoTypeInformation -Encoding UTF8
            } catch {Write-Log "Could not export access report: $($_.Exception.Message)"}
        }

        if(Test-ScanCancelled){if($script:ExoRs){try{$script:ExoRs.CloseAsync()}catch{}};$script:ExoRs=$null;$script:ExoConnected=$false}
        $Bridge.Done=$true
    }
}

if ($LibraryOnly) { return }
if ($SelfTest) {
    $fail = 0
    function Assert($Cond, [string]$Msg) {
        if ($Cond) { Write-Host "PASS  $Msg" -ForegroundColor Green } else { Write-Host "FAIL  $Msg" -ForegroundColor Red; $script:fail++ }
    }
    Assert ((Get-Key "Contoso\JaneD") -eq "janed") "Get-Key strips DOMAIN\ and lowercases"
    Assert ((Get-Key " Jane@contoso.example ") -eq "jane@contoso.example") "Get-Key trims UPNs"
    Assert ((ConvertTo-LdapFilterValue "CN=Doe\, Jane (x)*") -eq "CN=Doe\5c, Jane \28x\29\2a") "LDAP filter escaping"
    Assert ((Get-CnFromDn "CN=Doe\, Jane,OU=Staff,DC=x") -eq "Doe, Jane") "CN from DN"
    Assert ((Get-CloudGroupKind ([pscustomobject]@{ groupTypes = @("Unified"); resourceProvisioningOptions = @("Team") })) -eq "Team") "Team classified"
    Assert ((Get-CloudGroupKind ([pscustomobject]@{ groupTypes = @("Unified"); resourceProvisioningOptions = @() })) -eq "M365 group") "M365 group classified"
    Assert ((Get-CloudGroupKind ([pscustomobject]@{ groupTypes = @(); mailEnabled = $true; securityEnabled = $false })) -eq "Distribution list") "DL classified"
    Assert ((Get-CloudGroupKind ([pscustomobject]@{ groupTypes = @(); mailEnabled = $true; securityEnabled = $true })) -eq "Mail-enabled security") "MESG classified"
    Assert ((Get-CloudGroupKind ([pscustomobject]@{ groupTypes = @("DynamicMembership"); mailEnabled = $false; securityEnabled = $true })) -eq "Security group (dynamic)") "Dynamic security classified"

    $cache = [pscustomobject]@{
        Mailboxes = @(
            [pscustomobject]@{ Name = "jane"; Alias = "jane"; DisplayName = "Jane Doe"; PrimarySmtp = "jane@x.org"; Upn = "jane@x.org"; ObjectId = "11"; Guid = "g1"; Type = "UserMailbox"; SendOnBehalf = @() },
            [pscustomobject]@{ Name = "billing"; Alias = "billing"; DisplayName = "Billing"; PrimarySmtp = "billing@x.org"; Upn = "billing@x.org"; ObjectId = "22"; Guid = "g2"; Type = "SharedMailbox"; SendOnBehalf = @("Jane Doe") },
            [pscustomobject]@{ Name = "hr"; Alias = "hr"; DisplayName = "HR Inbox"; PrimarySmtp = "hr@x.org"; Upn = "hr@x.org"; ObjectId = "33"; Guid = "g3"; Type = "SharedMailbox"; SendOnBehalf = @() },
            [pscustomobject]@{ Name = "bob"; Alias = "bob"; DisplayName = "Bob Roe"; PrimarySmtp = "bob@x.org"; Upn = "bob@x.org"; ObjectId = "44"; Guid = "g4"; Type = "UserMailbox"; SendOnBehalf = @() }
        )
        FullAccess = @(
            [pscustomobject]@{ Mailbox = "billing@x.org"; User = "jane@x.org"; Rights = "FullAccess"; Deny = $false },
            [pscustomobject]@{ Mailbox = "hr@x.org"; User = "HR Team"; Rights = "FullAccess"; Deny = $false },
            [pscustomobject]@{ Mailbox = "jane@x.org"; User = "bob@x.org"; Rights = "FullAccess"; Deny = $false },
            [pscustomobject]@{ Mailbox = "bob@x.org"; User = "someone@x.org"; Rights = "FullAccess"; Deny = $false }
        )
        SendAs = @(
            [pscustomobject]@{ Mailbox = "billing"; User = "jane@x.org"; Rights = "SendAs"; Deny = $false },
            [pscustomobject]@{ Mailbox = "All Staff DL"; User = "jane@x.org"; Rights = "SendAs"; Deny = $false }
        )
    }
    $groups = @([pscustomobject]@{ Name = "HR Team"; Keys = @("HR Team", "hrteam@x.org", "hrteam") })
    $id = New-IdentitySet $cache @("jane@x.org", "Contoso\jane") $groups
    Assert ($id.Own.PrimarySmtp -eq "jane@x.org") "Finds the user's own mailbox"
    Assert ((Resolve-Trustee $id "Jane Doe") -eq "Direct") "Own mailbox display name joins the user's identities"
    $res = Get-MailboxRows $cache $id
    $a = @($res.Access)
    Assert (@($a | Where-Object { $_.Name -eq "Billing" -and $_.Permission -eq "Full Access" -and $_.How -eq "Direct" }).Count -eq 1) "Direct Full Access on shared mailbox"
    Assert (@($a | Where-Object { $_.Name -eq "Billing" -and $_.Permission -eq "Send As" }).Count -eq 1) "Send As matched via mailbox Name"
    Assert (@($a | Where-Object { $_.Name -eq "Billing" -and $_.Permission -eq "Send on Behalf" }).Count -eq 1) "Send on Behalf matched via display name"
    Assert (@($a | Where-Object { $_.Name -eq "HR Inbox" -and $_.How -eq "Via group: HR Team" }).Count -eq 1) "Full Access through a group"
    Assert (@($a | Where-Object { $_.Name -eq "All Staff DL" -and $_.Type -eq "Other recipient" }).Count -eq 1) "Send As on a non-mailbox recipient"
    Assert (@($a | Where-Object { $_.Name -eq "Bob Roe" }).Count -eq 0) "Other people's permissions are not shown"
    Assert (@($res.Theirs | Where-Object { $_.Name -eq "Bob Roe" -and $_.Permission -eq "Full Access" }).Count -eq 1) "Who can access the user's own mailbox"
    Assert ($a.Count -eq 5) "Exactly 5 access rows (got $($a.Count))"

    # Cache JSON round-trip keeps single-element arrays usable.
    $rt = $cache | ConvertTo-Json -Depth 5 -Compress | ConvertFrom-Json
    $res2 = Get-MailboxRows $rt (New-IdentitySet $rt @("jane@x.org") $groups)
    Assert (@($res2.Access).Count -eq 5) "Same results after a JSON cache round-trip"

    if ($fail) { Write-Host "$fail test(s) failed" -ForegroundColor Red; exit 1 }
    Write-Host "All tests passed" -ForegroundColor Green
    exit 0
}

# ===========================================================
# GUI
# ===========================================================

if ($HostWindow -ne 0) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class InventoryAccessHost {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
'@
    $script:InventoryHostHandle = [IntPtr]$HostWindow
    [uint32]$ownerProcess = 0
    [void][InventoryAccessHost]::GetWindowThreadProcessId($script:InventoryHostHandle, [ref]$ownerProcess)
    if (-not [InventoryAccessHost]::IsWindow($script:InventoryHostHandle) -or $HostProcessId -le 0 -or $ownerProcess -ne $HostProcessId) {
        throw 'The Inventory Manager Access tab is no longer available.'
    }
    # Create the child window with the same DPI awareness as its parent.
    [void][InventoryAccessHost]::SetThreadDpiAwarenessContext([InventoryAccessHost]::GetWindowDpiAwarenessContext($script:InventoryHostHandle))
}
[System.Windows.Forms.Application]::EnableVisualStyles()

$form = New-Object System.Windows.Forms.Form
$form.Text = "Inventory Manager — User Access"
$form.Size = New-Object System.Drawing.Size(1250, 840)
$form.StartPosition = "CenterScreen"
$form.Font = New-Object System.Drawing.Font("Segoe UI", 9)
$form.MinimumSize = New-Object System.Drawing.Size(1000, 640)

function New-Label([string]$Text, [int]$X, [int]$Y, [int]$W) {
    $l = New-Object System.Windows.Forms.Label
    $l.Text = $Text
    $l.Location = New-Object System.Drawing.Point($X, $Y)
    $l.Size = New-Object System.Drawing.Size($W, 20)
    return $l
}

function New-Btn([string]$Text, [int]$X, [int]$Y, [int]$W, [string]$Anchor = "Top,Left") {
    $b = New-Object System.Windows.Forms.Button
    $b.Text = $Text
    $b.Location = New-Object System.Drawing.Point($X, $Y)
    $b.Size = New-Object System.Drawing.Size($W, 28)
    $b.Anchor = $Anchor
    return $b
}

function New-Grid([object[]]$Cols) {
    $g = New-Object System.Windows.Forms.DataGridView
    $g.Dock = "Fill"
    $g.AllowUserToAddRows = $false
    $g.AllowUserToDeleteRows = $false
    $g.AllowUserToResizeRows = $false
    $g.SelectionMode = "FullRowSelect"
    $g.ReadOnly = $true
    $g.ScrollBars = [System.Windows.Forms.ScrollBars]::Both
    $g.RowHeadersVisible = $false
    $g.BackgroundColor = [System.Drawing.Color]::White
    $g.ClipboardCopyMode = "EnableAlwaysIncludeHeaderText"
    foreach ($c in $Cols) {
        $col = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
        $col.Name = $c[0]; $col.HeaderText = $c[1]; $col.Width = $c[2]; $col.ReadOnly = $true
        [void]$g.Columns.Add($col)
    }
    $g.Columns[$g.Columns.Count - 1].AutoSizeMode = "Fill"
    return $g
}

# --- Lookup & connection ---
$grp = New-Object System.Windows.Forms.GroupBox
$grp.Text = "User && connections"
$grp.Location = New-Object System.Drawing.Point(12, 8)
$grp.Size = New-Object System.Drawing.Size(1210, 92)
$grp.Anchor = "Top,Left,Right"

$lblUser = New-Label "User (name, username or email):" 12 27 190
$txtUser = New-Object System.Windows.Forms.TextBox
$txtUser.Location = New-Object System.Drawing.Point(204, 24)
$txtUser.Size = New-Object System.Drawing.Size(260, 22)
$btnLookup = New-Btn "Look Up" 472 21 90
$btnLookup.Font = New-Object System.Drawing.Font("Segoe UI", 9, [System.Drawing.FontStyle]::Bold)
$btnCancel = New-Btn "Cancel" 568 21 70
$btnCancel.Enabled = $false

$lblAdmin = New-Label "Your admin UPN:" 12 61 100
$txtAdmin = New-Object System.Windows.Forms.TextBox
$txtAdmin.Location = New-Object System.Drawing.Point(114, 58)
$txtAdmin.Size = New-Object System.Drawing.Size(230, 22)
$btnGraph = New-Btn "Sign in to Entra" 352 55 130
$btnExo = New-Btn "Connect Exchange Online" 488 55 170
$btnScan = New-Btn "Scan Mailbox Permissions" 664 55 175

$script:lblCache = New-Object System.Windows.Forms.Label
$lblCache = $script:lblCache
$lblCache.Location = New-Object System.Drawing.Point(846, 61)
$lblCache.Size = New-Object System.Drawing.Size(355, 20)
$lblCache.Anchor = "Top,Left,Right"

$script:lblConn = New-Object System.Windows.Forms.Label
$lblConn = $script:lblConn
$lblConn.Location = New-Object System.Drawing.Point(650, 27)
$lblConn.Size = New-Object System.Drawing.Size(550, 20)
$lblConn.Anchor = "Top,Left,Right"

$btnExoSignOut=New-Btn 'Sign out Exchange' 1040 109 150
$grp.Controls.AddRange(@($lblUser, $txtUser, $btnLookup, $btnCancel, $lblAdmin, $txtAdmin, $btnGraph, $btnExo, $btnScan, $lblCache, $lblConn,$btnExoSignOut))

# --- Status + filter row ---
$script:lblStatus = New-Object System.Windows.Forms.Label
$lblStatus = $script:lblStatus
$lblStatus.Text = "Status: Type a user and click Look Up. AD works right away; sign in to Entra for Teams/M365/DLs; scan mailbox permissions once for the Mailbox tabs."
$lblStatus.Location = New-Object System.Drawing.Point(12, 108)
$lblStatus.Size = New-Object System.Drawing.Size(900, 20)
$lblStatus.Font = New-Object System.Drawing.Font("Segoe UI", 9, [System.Drawing.FontStyle]::Bold)
$lblStatus.Anchor = "Top,Left,Right"

$lblFilter = New-Label "Filter:" 960 109 40
$lblFilter.Anchor = "Top,Right"
$txtFilter = New-Object System.Windows.Forms.TextBox
$txtFilter.Location = New-Object System.Drawing.Point(1002, 106)
$txtFilter.Size = New-Object System.Drawing.Size(220, 22)
$txtFilter.Anchor = "Top,Right"

# --- Tabs ---
$tabs = New-Object System.Windows.Forms.TabControl
$tabs.Location = New-Object System.Drawing.Point(12, 134)
$tabs.Size = New-Object System.Drawing.Size(1210, 500)
$tabs.Anchor = "Top,Bottom,Left,Right"

$txtSummary = New-Object System.Windows.Forms.TextBox
$txtSummary.Dock = "Fill"; $txtSummary.Multiline = $true; $txtSummary.ReadOnly = $true; $txtSummary.ScrollBars = "Vertical"
$txtSummary.Font = New-Object System.Drawing.Font("Consolas", 10)
$txtSummary.BackColor = [System.Drawing.Color]::White
$txtSummary.Text = "No user looked up yet."

$script:TabDefs = [ordered]@{
    AD     = @{ Title = "AD Groups"; Cols = @(@("Name", "Group", 260), @("Type", "Type", 200), @("How", "Membership", 260), @("Mail", "Email", 200), @("Detail", "Description", 200)) }
    Teams  = @{ Title = "Teams && M365 Groups"; Cols = @(@("Name", "Team / group / license", 280), @("Type", "Type", 110), @("How", "Membership / assignment", 210), @("Source", "Source", 110), @("Mail", "Email", 230), @("Detail", "Details", 440)) }
    Cloud  = @{ Title = "Other Cloud Groups"; Cols = @(@("Name", "Group", 280), @("Type", "Type", 170), @("How", "Membership", 210), @("Source", "Source", 110), @("Mail", "Email", 230), @("Detail", "Details", 200)) }
    Mbx    = @{ Title = "Mailbox Access"; Cols = @(@("Name", "Mailbox", 260), @("Type", "Mailbox type", 120), @("Permission", "Permission", 120), @("How", "Granted", 260), @("Mail", "Email", 240), @("Detail", "Notes", 100)) }
    Theirs = @{ Title = "Access TO Their Mailbox"; Cols = @(@("Name", "Who", 260), @("Type", "Type", 130), @("Permission", "Permission", 120), @("Mail", "Email", 260), @("Detail", "Notes", 200)) }
    DL = @{ Title = "Distribution lists"; Cols = @(@("Name", "List", 260), @("How", "Membership", 200), @("Source", "Managed in", 130), @("Mail", "Email", 280), @("Detail", "Notes", 260)) }
    Roles  = @{ Title = "Entra Roles"; Cols = @(@("Name", "Role / unit", 280), @("Type", "Type", 160), @("How", "Membership", 210), @("Detail", "Description", 400)) }
}
$script:Grids = @{}
$script:Pages = @{}
$tabSum = New-Object System.Windows.Forms.TabPage; $tabSum.Text = "Summary"
$tabSum.Controls.Add($txtSummary)
$tabs.TabPages.Add($tabSum)
foreach ($k in $script:TabDefs.Keys) {
    $page = New-Object System.Windows.Forms.TabPage
    $page.Text = $script:TabDefs[$k].Title
    $g = New-Grid $script:TabDefs[$k].Cols
    $page.Controls.Add($g)
    $tabs.TabPages.Add($page)
    $script:Grids[$k] = $g
    $script:Pages[$k] = $page
}

$licenseBar=New-Object Windows.Forms.FlowLayoutPanel
$licenseBar.Dock='Top';$licenseBar.Height=38
$btnLoadLicenses=New-Btn 'Load licenses' 0 0 120
$btnRemoveLicense=New-Btn 'Remove selected license' 0 0 180
$btnAssignLicense=New-Btn 'Assign license' 0 0 125
$btnAssignLicense.Enabled=[bool]$MembershipPipe
$btnRemoveLicense.Enabled=$false
$script:LicenseSnapshot=$null
$licenseNote=New-Object Windows.Forms.Label
$licenseNote.AutoSize=$true;$licenseNote.Margin=New-Object Windows.Forms.Padding(8,9,0,0)
$licenseNote.Text='Load licenses, then select one license row.'
$licenseBar.Height=66
$licenseBar.Controls.AddRange(@($btnLoadLicenses,$btnRemoveLicense,$btnAssignLicense,$licenseNote))
$script:Pages['Teams'].Controls.Add($licenseBar)
$script:Grids['Teams'].BringToFront()

$script:MailboxTypeCheck=$null
$mailboxTypeButtons=New-Object 'System.Collections.Generic.List[object]'
$mailboxConvertButtons=New-Object 'System.Collections.Generic.List[object]'
$mailboxTypeLabels=New-Object 'System.Collections.Generic.List[object]'
foreach($key in @('Mbx','Theirs')){
    $bar=New-Object Windows.Forms.FlowLayoutPanel
    $bar.Dock='Top';$bar.Height=38
    $button=New-Btn 'Check mailbox type' 0 0 155
    $convert=New-Btn 'Convert to shared mailbox' 0 0 185
    $convert.Enabled=[bool]$MembershipPipe
    $note=New-Object Windows.Forms.Label
    $note.AutoSize=$true;$note.Margin=New-Object Windows.Forms.Padding(8,9,0,0)
    $note.Text='Mailbox type not checked. Uses Exchange Online.'
    $bar.Height=66
    $bar.Controls.AddRange(@($button,$convert,$note))
    $script:Pages[$key].Controls.Add($bar)
    $script:Grids[$key].BringToFront()
    $mailboxTypeButtons.Add($button);$mailboxTypeLabels.Add($note)
    $mailboxConvertButtons.Add($convert)
}

# --- Log + bottom buttons ---
$script:txtLog = New-Object System.Windows.Forms.TextBox
$txtLog = $script:txtLog
$txtLog.Location = New-Object System.Drawing.Point(12, 640)
$txtLog.Size = New-Object System.Drawing.Size(1210, 110)
$txtLog.Anchor = "Bottom,Left,Right"
$txtLog.Multiline = $true; $txtLog.ReadOnly = $true; $txtLog.ScrollBars = "Vertical"
$txtLog.Font = New-Object System.Drawing.Font("Consolas", 8)
$txtLog.BackColor = [System.Drawing.Color]::White

$btnExport = New-Btn "Export All to CSV..." 12 758 150 "Bottom,Left"
$btnOpenLogs = New-Btn "Open Log Folder" 170 758 125 "Bottom,Left"

$form.Controls.AddRange(@($grp, $lblStatus, $lblFilter, $txtFilter, $tabs, $txtLog, $btnExport, $btnOpenLogs))
$form.AcceptButton = $btnLookup

# Keep the viewer inside its host. Each grid owns its own horizontal/vertical scrollbars.
function Update-ViewerLayout {
    $width=[Math]::Max(360,$form.ClientSize.Width)
    $height=[Math]::Max(480,$form.ClientSize.Height)
    $grp.SetBounds(12,8,$width-24,136)
    $lblConn.SetBounds(12,87,[Math]::Max(100,$grp.ClientSize.Width-24),20)
    $lblCache.SetBounds(12,109,[Math]::Max(100,$grp.ClientSize.Width-184),20)
    $btnExoSignOut.SetBounds(($grp.ClientSize.Width-162),103,150,28)
    $lblStatus.SetBounds(12,151,[Math]::Max(160,$width-334),24)
    $lblFilter.Location=New-Object Drawing.Point(($width-278),154)
    $txtFilter.SetBounds(($width-234),150,220,22)
    $logTop=$height-150
    $tabs.SetBounds(12,180,$width-24,[Math]::Max(120,$logTop-186))
    $txtLog.SetBounds(12,$logTop,$width-24,100)
    $btnExport.Location=New-Object Drawing.Point(12,($height-40))
    $btnOpenLogs.Location=New-Object Drawing.Point(170,($height-40))
}
$form.Add_Resize({Update-ViewerLayout})
Update-ViewerLayout


$tip = New-Object System.Windows.Forms.ToolTip
$tip.SetToolTip($txtAdmin, "Optional - pre-fills the Exchange Online sign-in with this account (e.g. your service-admin admin account).")
$tip.SetToolTip($btnScan, "Reads every mailbox's Full Access / Send As / Send on Behalf permissions once and caches them. Takes a few minutes; lookups after that are instant.")
$tip.SetToolTip($txtFilter, "Show only rows containing this text (all tabs).")

# ===========================================================
# UI refresh
# ===========================================================

function Update-ConnLabel {
    $e = if ($script:Auth) { "signed in as $($script:Auth.Account)" } else { "not signed in" }
    $x = if (Test-ExoConnected) { "connected as $($script:ExoAccount)" } else { "not connected" }
    if((Test-ExoConnected) -and $script:ExoTok.SessionUntilUtc){$x+=" ($([Math]::Max(0,[Math]::Ceiling(($script:ExoTok.SessionUntilUtc - [DateTimeOffset]::UtcNow).TotalMinutes))) min remaining)"}
    $script:lblConn.Text = "Entra: $e   |   Exchange: $x"
}

function Update-CacheLabel {
    if ($script:Cache) {
        $n = @($script:Cache.Mailboxes).Count
        $script:lblCache.Text = "Mailbox permissions scanned $($script:Cache.ScannedAt) ($n mailboxes)"
        if ($script:Cache.PSObject.Properties["Complete"] -and -not $script:Cache.Complete) { $script:lblCache.Text += " — PARTIAL" }
        $script:lblCache.ForeColor = if($script:Cache.PSObject.Properties["Complete"] -and -not $script:Cache.Complete){[System.Drawing.Color]::DarkRed}else{[System.Drawing.Color]::DarkGreen}
    } else {
        $script:lblCache.Text = "Mailbox permissions: not scanned yet"
        $script:lblCache.ForeColor = [System.Drawing.Color]::DarkRed
    }
}

function Test-RowMatch($Row, [string]$Filter) {
    if (-not $Filter) { return $true }
    foreach ($p in @($Row.Name, $Row.Type, $Row.Permission, $Row.How, $Row.Source, $Row.Mail, $Row.Detail)) {
        if ("$p".IndexOf($Filter, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

function Update-Grids {
    $f = $txtFilter.Text.Trim()
    foreach ($k in $script:TabDefs.Keys) {
        $g = $script:Grids[$k]
        $g.SuspendLayout()
        $g.Rows.Clear()
        $shown = 0
        foreach ($r in $script:Rows[$k]) {
            if (-not (Test-RowMatch $r $f)) { continue }
            $vals = @($script:TabDefs[$k].Cols | ForEach-Object { "$($r.($_[0]))" })
            $index = $g.Rows.Add($vals); $g.Rows[$index].Tag = $r
            $shown++
        }
        $g.ResumeLayout()
        $total = $script:Rows[$k].Count
        $count = if ($f -and $shown -ne $total) { "$shown of $total" } else { "$total" }
        $script:Pages[$k].Text = "$($script:TabDefs[$k].Title) ($count)"
    }
}

function Set-Busy([bool]$On) {
    $script:Busy = $On
    foreach ($b in @($btnLookup, $btnGraph, $btnExo, $btnScan, $btnExport,$btnExoSignOut,$btnLoadLicenses)) { $b.Enabled = -not $On }
    foreach($b in $mailboxTypeButtons){$b.Enabled=-not $On}
    foreach($b in $mailboxConvertButtons){$b.Enabled=(-not $On -and [bool]$MembershipPipe)}
    $btnRemoveLicense.Enabled=(-not $On -and [bool]$MembershipPipe -and $null -ne $script:LicenseSnapshot)
    $btnAssignLicense.Enabled=(-not $On -and [bool]$MembershipPipe)
    $btnCancel.Enabled = $On
    $form.Cursor = if ($On) { [System.Windows.Forms.Cursors]::AppStarting } else { [System.Windows.Forms.Cursors]::Default }
    if ($On) { $script:CancelRequested = $false }
    Update-DlButtons
}

function Select-FromList([string]$Title, [string[]]$Items, [string]$AcceptText='Use this user') {
    $dlg = New-Object System.Windows.Forms.Form
    $dlg.Text = $Title
    $dlg.Size = New-Object System.Drawing.Size(620, 380)
    $dlg.StartPosition = "CenterParent"
    $dlg.FormBorderStyle = "FixedDialog"; $dlg.MaximizeBox = $false; $dlg.MinimizeBox = $false
    $dlg.Font = $form.Font
    $lb = New-Object System.Windows.Forms.ListBox
    $lb.Location = New-Object System.Drawing.Point(10, 10)
    $lb.Size = New-Object System.Drawing.Size(585, 280)
    [void]$lb.Items.AddRange($Items)
    $lb.SelectedIndex = 0
    $ok = New-Btn $AcceptText 395 298 110
    $ok.DialogResult = "OK"
    $cancel = New-Btn "Cancel" 510 298 85
    $cancel.DialogResult = "Cancel"
    $lb.Add_DoubleClick({ $dlg.DialogResult = "OK"; $dlg.Close() })
    $dlg.Controls.AddRange(@($lb, $ok, $cancel))
    $dlg.AcceptButton = $ok; $dlg.CancelButton = $cancel
    if ($dlg.ShowDialog($form) -eq "OK") { return $lb.SelectedIndex }
    return -1
}

# Rebuilds the two mailbox tabs from the cache for the current user.
function Update-MailboxTabs {
    $script:Rows["Mbx"].Clear(); $script:Rows["Theirs"].Clear()
    if (-not $script:Current -or -not $script:Cache) { return }
    $c = $script:Current
    $id = New-IdentitySet $script:Cache $c.UserValues $c.Groups
    $res = Get-MailboxRows $script:Cache $id
    foreach ($r in @($res.Access)) { if ($r) { $script:Rows["Mbx"].Add($r) } }
    foreach ($r in @($res.Theirs)) { if ($r) { $script:Rows["Theirs"].Add($r) } }
    $c.OwnMailbox = $id.Own
}

function Update-Summary {
    $c = $script:Current
    if (-not $c) { $txtSummary.Text = "No user looked up yet."; return }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("USER:  $($c.Display)")
    [void]$sb.AppendLine("UPN:   $($c.Upn)")
    if ($c.Ad) {
        $state = if ($c.Ad.Enabled) { "enabled" } else { "DISABLED" }
        [void]$sb.AppendLine("AD:    $($c.Ad.SamAccountName)  ($state)  $($c.Ad.Title)  $($c.Ad.Department)")
        [void]$sb.AppendLine("       $($c.Ad.DistinguishedName)")
    } else {
        [void]$sb.AppendLine("AD:    $($c.AdNote)")
    }
    if ($c.Entra) {
        $src = if ($c.Entra.onPremisesSyncEnabled) { "synced from AD" } else { "cloud-only" }
        $state = if ($c.Entra.accountEnabled) { "enabled" } else { "DISABLED" }
        [void]$sb.AppendLine("Entra: $src, $state, $($c.Entra.userType)")
    } else {
        [void]$sb.AppendLine("Entra: $($c.EntraNote)")
    }
    $m = $c.OwnMailbox
    if($script:MailboxTypeCheck){
        [void]$sb.AppendLine("Mailbox (live check $($script:MailboxTypeCheck.CheckedAt)): $($script:MailboxTypeCheck.Label)  $($script:MailboxTypeCheck.PrimarySmtp)")
    }
    if ($m) {
        if(-not $script:MailboxTypeCheck){[void]$sb.AppendLine("Mailbox (saved scan): $(Get-MailboxTypeLabel $m.Type)  $($m.PrimarySmtp)")}
        if ($m.ForwardSmtp -or $m.Forward) {
            $keep = if ($m.KeepCopy) { "keeps a copy" } else { "does NOT keep a copy" }
            [void]$sb.AppendLine("         FORWARDING to $($m.ForwardSmtp)$($m.Forward) ($keep)")
        }
    }
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("COUNTS")
    foreach ($k in $script:TabDefs.Keys) {
        $t = $script:TabDefs[$k].Title -replace '&&', '&'
        [void]$sb.AppendLine(("  {0,-26} {1}" -f $t, $script:Rows[$k].Count))
    }
    $teamCount = @($script:Rows["Teams"] | Where-Object { $_.Type -like "Team*" }).Count
    if ($c.Entra) { [void]$sb.AppendLine("  (of which actual Teams:    $teamCount)") }
    [void]$sb.AppendLine("")
    if (-not $c.Entra) { [void]$sb.AppendLine("* Sign in to Entra and Look Up again to see Teams, M365 groups, DLs and roles.") }
    if (-not $script:Cache) {
        [void]$sb.AppendLine("* Mailbox tabs are empty because mailbox permissions haven't been scanned yet:")
        [void]$sb.AppendLine("  Connect Exchange Online, then Scan Mailbox Permissions (one time, a few minutes).")
    } else {
        [void]$sb.AppendLine("Mailbox data is from the scan at $($script:Cache.ScannedAt) - rescan if permissions changed since.")
        if ([int]$script:Cache.Errors -gt 0) { [void]$sb.AppendLine("  ($($script:Cache.Errors) mailbox(es) couldn't be read during that scan - see the log.)") }
    }
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("Not covered: private/shared channel membership, calendar/folder delegates,")
    [void]$sb.AppendLine("SharePoint sharing outside groups, dynamic distribution groups.")
    $txtSummary.Text = $sb.ToString()
}

# ===========================================================
# Actions
# ===========================================================

function Invoke-Lookup {
    $text = $txtUser.Text.Trim()
    if (-not $text) { Set-Status "Type a user first."; return }
    Save-Settings
    $script:DlSnapshot = $null
    $licenseNote.Text='Load licenses, then select one license row.'
    $script:LicenseSnapshot=$null
    $script:MailboxTypeCheck=$null
    foreach($note in $mailboxTypeLabels){$note.Text='Mailbox type not checked. Uses Exchange Online.'}
    foreach ($k in $script:Rows.Keys) { $script:Rows[$k].Clear() }
    $c = [pscustomobject]@{ Display = $text; Upn = ""; Ad = $null; AdNote = ""; Entra = $null; EntraNote = ""; UserValues = @(); Groups = @(); OwnMailbox = $null }

    # 1. Active Directory
    if (Test-AdAvailable) {
        Set-Status "Looking up $text in AD..."
        try {
            $found = Find-AdUsers $text
            if ($found.Count -gt 1) {
                $items = @($found | ForEach-Object { "$($_.DisplayName)   ($($_.SamAccountName), $($_.UserPrincipalName))" })
                $i = Select-FromList "More than one match for '$text' - pick one" $items
                if ($i -lt 0) { Set-Status "Cancelled."; return }
                $found = @($found[$i])
            }
            if ($found.Count -eq 1) {
                $u = $found[0]
                $c.Ad = $u; $c.Display = "$($u.DisplayName)"; $c.Upn = "$($u.UserPrincipalName)"
                $adRows = Get-AdGroupRows $u
                foreach ($r in $adRows) { $script:Rows["AD"].Add($r) }
                Write-Log "AD: $($u.SamAccountName) is in $($adRows.Count) group(s)."
            } else {
                $c.AdNote = "not found in AD (cloud-only account?)"
            }
        } catch {
            $c.AdNote = "lookup failed: $($_.Exception.Message)"
            Write-Log "AD lookup failed: $($_.Exception.Message)"
        }
    } else {
        $c.AdNote = "ActiveDirectory module not available - AD tab skipped"
    }
    if (-not $c.Upn) {
        if ($text -match '@') { $c.Upn = $text } else {
            Update-Grids; $script:Current = $c; Update-Summary
            Set-Status "Couldn't find '$text' in AD. For a cloud-only account, type the full email/UPN."
            return
        }
    }

    # 2. Entra
    $groupsForMatch = New-Object System.Collections.Generic.List[object]
    foreach ($r in $script:Rows["AD"]) { $groupsForMatch.Add([pscustomobject]@{ Name = $r.Name; Keys = @($r.Name, $r.Mail) }) }
    $values = New-Object System.Collections.Generic.List[string]
    foreach ($v in @($c.Upn, $text)) { if ($v) { $values.Add($v) } }
    if ($c.Ad) { foreach ($v in @($c.Ad.SamAccountName, $c.Ad.mail, $c.Ad.DisplayName)) { if ($v) { $values.Add("$v") } } }

    if ($script:Auth) {
        Set-Status "Reading Entra memberships for $($c.Upn)..."
        try {
            $cd = Get-CloudData $c.Upn
            $c.Entra = $cd.User
            if (-not $c.Ad) { $c.Display = "$($cd.User.displayName)" }
            foreach ($r in $cd.Teams) { $script:Rows["Teams"].Add($r) }
            foreach ($r in $cd.Cloud) { $script:Rows["Cloud"].Add($r) }
            foreach ($r in $cd.Roles) { $script:Rows["Roles"].Add($r) }
            foreach ($g in $cd.Groups) { $groupsForMatch.Add([pscustomobject]@{ Name = "$($g.displayName)"; Keys = @($g.displayName, $g.mail, $g.mailNickname, $g.id) }) }
            foreach ($v in @($cd.User.id, $cd.User.mail, $cd.User.mailNickname, $cd.User.displayName, $cd.User.userPrincipalName)) { if ($v) { $values.Add("$v") } }
            Write-Log "Entra: $($cd.Teams.Count) Teams/M365, $($cd.Cloud.Count) other groups, $($cd.Roles.Count) roles/units."
        } catch {
            $c.EntraNote = "lookup failed: $($_.Exception.Message)"
            Write-Log "Entra lookup failed: $($_.Exception.Message)"
        }
    } else {
        $c.EntraNote = "not signed in - click 'Sign in to Entra' and Look Up again"
    }
    $c.UserValues = $values.ToArray()
    $c.Groups = $groupsForMatch.ToArray()
    $script:Current = $c

    # 3. Mailboxes (from the cache)
    Update-MailboxTabs
    Update-Grids
    Update-Summary
    Set-Status "Done: $($c.Display). AD $($script:Rows['AD'].Count), Teams/M365 $($script:Rows['Teams'].Count), other cloud $($script:Rows['Cloud'].Count), mailbox access $($script:Rows['Mbx'].Count)."
}

$mailboxTypeAction={
    if($script:Busy){return}
    if(-not $script:Current -or -not $script:Current.Upn){Set-Status 'Look up a person before checking mailbox type.';return}
    $upn=[string]$script:Current.Upn
    Set-Busy $true
    $script:MailboxTypeCheck=$null
    foreach($note in $mailboxTypeLabels){$note.Text='Checking mailbox type...'}
    try {
        Write-Log "Mailbox type read requested for $upn."
        if(-not (Test-ExoConnected)){Connect-Exo $txtAdmin.Text.Trim()}
        Update-ExoTokenIfNeeded
        $items=@(Invoke-ExoAsync -Script {
            param($Upn)
            $mailboxes=@(Get-EXOMailbox -Identity $Upn -Properties RecipientTypeDetails -ErrorAction Stop)
            if($mailboxes.Count -ne 1){throw 'A unique mailbox could not be found for the selected person.'}
            $m=$mailboxes[0]
            if(-not $m.RecipientTypeDetails -or -not $m.PrimarySmtpAddress){throw 'Exchange did not return a confirmed mailbox type.'}
            [pscustomobject]@{Type=[string]$m.RecipientTypeDetails;PrimarySmtp=[string]$m.PrimarySmtpAddress;ObjectId=[string]$m.ExternalDirectoryObjectId}
        }.ToString() -Params @{Upn=$upn} -TimeoutSec 60 -Label "Checking mailbox type for $upn")
        if($items.Count -ne 1 -or $upn -ine $script:Current.Upn){throw 'Mailbox check did not match the selected person. Try again.'}
        $m=$items[0]
        if($script:Current.Entra -and $m.ObjectId -and [string]$script:Current.Entra.id -ine $m.ObjectId){throw 'Mailbox and selected Entra user identities differ. Reload the person.'}
        $label=Get-MailboxTypeLabel $m.Type
        $shared=if($m.Type -eq 'SharedMailbox'){'Yes'}else{'No'}
        $checked=Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
        $script:MailboxTypeCheck=[pscustomobject]@{Label=$label;Type=$m.Type;PrimarySmtp=$m.PrimarySmtp;CheckedAt=$checked;Shared=$shared}
        foreach($note in $mailboxTypeLabels){$note.Text="Shared mailbox: $shared | $label | $($m.PrimarySmtp) | $checked"}
        Write-Log "Mailbox type for ${upn}: $($m.Type); shared: $shared; SMTP: $($m.PrimarySmtp); operator: $script:ExoAccount."
        Set-Status "Mailbox type checked for ${upn}: $label. Shared mailbox: $shared."
    } catch {
        foreach($note in $mailboxTypeLabels){$note.Text='Mailbox type could not be checked. See the log; shared status is unknown.'}
        Write-Log "Mailbox type read failed for ${upn}: $($_.Exception.Message)"
        Set-Status 'Mailbox type check failed or was cancelled - see the log.'
    } finally {Update-Summary;Update-ConnLabel;Set-Busy $false}
}
foreach($button in $mailboxTypeButtons){$button.Add_Click($mailboxTypeAction)}

$convertMailboxAction={
    if($script:Busy){return}
    if(-not $MembershipPipe -or -not $script:Current.Ad -or $script:BatchPeople.Count){Set-Status 'Open one person through Inventory Manager to convert their mailbox.';return}
    $upn=[string]$script:Current.Upn;$sam=[string]$script:Current.Ad.SamAccountName
    $operationId=$null;$refresh=$false
    Set-Busy $true
    try {
        Write-Log "Mailbox conversion review requested for $upn."
        if(-not (Test-ExoConnected)){Connect-Exo $txtAdmin.Text.Trim()}
        Update-ExoTokenIfNeeded
        $items=@(Invoke-ExoAsync -Script {
            param($Upn,$Sam,$ExpectedSid,$Credential)
            $ErrorActionPreference='Stop'
            Import-Module ActiveDirectory -ErrorAction Stop
            if(-not $Credential){throw 'Authenticated AD credentials are required.'}
            $root=Get-ADRootDSE -Credential $Credential -ErrorAction Stop
            $schema=@(Get-ADObject -SearchBase $root.schemaNamingContext -LDAPFilter '(lDAPDisplayName=msExchRemoteRecipientType)' -Credential $Credential -ErrorAction Stop)
            if($schema.Count -gt 1){throw 'Exchange attribute schema lookup was ambiguous; no conversion was sent.'}
            $props=@('UserPrincipalName','mail')
            if($schema.Count -eq 1){$props+='msExchRemoteRecipientType'}
            $ad=Get-ADUser -Identity $Sam -Properties $props -Credential $Credential -ErrorAction Stop
            if(-not $ExpectedSid -or [string]$ad.SID -ine $ExpectedSid -or [string]$ad.SamAccountName -ine $Sam -or
                ([string]$ad.UserPrincipalName -ine $Upn -and [string]$ad.mail -ine $Upn)){throw 'Selected AD identity could not be verified by SID and sign-in/email address. Reload the person.'}
            $mailboxes=@(Get-Mailbox -Identity $Upn -ErrorAction Stop)
            if($mailboxes.Count -ne 1){throw 'A unique Exchange mailbox could not be verified.'}
            $m=$mailboxes[0]
            $remoteType=if($schema.Count -eq 1){[long]$ad.msExchRemoteRecipientType}else{0L}
            [pscustomobject]@{Guid=[guid]::Parse([string]$m.Guid).ToString();ObjectId=[guid]::Parse([string]$m.ExternalDirectoryObjectId).ToString();Type=[string]$m.RecipientTypeDetails;Smtp=[string]$m.PrimarySmtpAddress;RemoteType=$remoteType;RemoteSchemaPresent=($schema.Count -eq 1)}
        }.ToString() -Params @{Upn=$upn;Sam=$sam;ExpectedSid=[string]$script:Current.Ad.SID;Credential=$script:AdCredParams.Credential} -TimeoutSec 60 -Label 'Checking mailbox conversion requirements')
        if($items.Count -ne 1){throw 'Mailbox conversion review returned no unique identity.'}
        $m=$items[0]
        Write-Log "Mailbox conversion AD review for ${upn}: SID verified; Exchange remote-recipient attribute in schema: $($m.RemoteSchemaPresent); remote recipient type: $($m.RemoteType)."
        if($script:Current.Entra -and [string]$script:Current.Entra.id -ine $m.ObjectId){throw 'Mailbox and selected Entra user identities differ. Reload the person.'}
        if($m.Type -eq 'SharedMailbox'){Write-Log "Mailbox conversion skipped for ${upn}: already a shared mailbox.";Set-Status 'Already a shared mailbox. No conversion was needed.';$refresh=$true}
        else{
            if($m.Type -ne 'UserMailbox'){throw "Only a regular user mailbox can be converted here. Current type: $($m.Type)."}
            if($m.RemoteType -ne 0){throw 'This mailbox is managed by on-premises Exchange. Convert its remote mailbox using the on-premises Exchange tools, then update Exchange Online if required. No conversion was sent.'}
            $prompt="Convert this user mailbox to a shared mailbox?`r`n`r`nPerson: $($script:Current.Display) <$upn>`r`nMailbox: $($m.Smtp)`r`nCurrent type: User mailbox`r`nNew type: Shared mailbox`r`nExchange administrator: $script:ExoAccount`r`n`r`nThis action changes the mailbox type. Licensing, sign-in status and delegate access remain separate actions."
            if([Windows.Forms.MessageBox]::Show($form,$prompt,'Confirm shared mailbox conversion','YesNo','Warning') -ne 'Yes'){Write-Log "Mailbox conversion cancelled for $upn before a write.";return}
            if(Test-ScanCancelled){throw 'Mailbox conversion cancelled before a write.'}
            $auth=Invoke-MembershipBridge @{Kind='MailboxPrepare';Operation='ConvertShared';TargetUsername=$sam;UserSid=[string]$script:Current.Ad.SID;Upn=$upn;CloudUserId=[string]$m.ObjectId;GroupId=[string]$m.Guid;Smtp=[string]$m.Smtp;Account=[string]$script:ExoAccount;SessionId=[string]$script:ExoTok.SessionId}
            $operationId=$auth.OperationId
            Write-Log "Confirmed mailbox conversion requested for $upn / $($m.Guid); operator $script:ExoAccount; operation $operationId."
            $results=@(Invoke-ExoAsync -Script {
                param($Id,$ObjectId,$Smtp,$Upn,$Sam,$ExpectedSid,$Credential)
                $ErrorActionPreference='Stop'
                Import-Module ActiveDirectory -ErrorAction Stop
                if(-not $Credential){throw 'Authenticated AD credentials are required.'}
                $root=Get-ADRootDSE -Credential $Credential -ErrorAction Stop
                $schema=@(Get-ADObject -SearchBase $root.schemaNamingContext -LDAPFilter '(lDAPDisplayName=msExchRemoteRecipientType)' -Credential $Credential -ErrorAction Stop)
                if($schema.Count -gt 1){throw 'Exchange attribute schema lookup was ambiguous; no conversion was sent.'}
                $props=@('UserPrincipalName','mail')
                if($schema.Count -eq 1){$props+='msExchRemoteRecipientType'}
                $ad=Get-ADUser -Identity $Sam -Properties $props -Credential $Credential -ErrorAction Stop
                if(-not $ExpectedSid -or [string]$ad.SID -ine $ExpectedSid -or [string]$ad.SamAccountName -ine $Sam -or
                    ([string]$ad.UserPrincipalName -ine $Upn -and [string]$ad.mail -ine $Upn)){throw 'AD identity changed; no conversion was sent.'}
                if($schema.Count -eq 1 -and [long]$ad.msExchRemoteRecipientType -ne 0){throw 'Mailbox is managed by on-premises Exchange; no conversion was sent.'}
                $m=Get-Mailbox -Identity $Id -ErrorAction Stop
                if([string]$m.Guid -ine $Id -or [string]$m.ExternalDirectoryObjectId -ine $ObjectId -or [string]$m.PrimarySmtpAddress -ine $Smtp){throw 'Mailbox identity changed; no conversion was sent.'}
                if([string]$m.RecipientTypeDetails -ne 'SharedMailbox'){
                    if([string]$m.RecipientTypeDetails -ne 'UserMailbox'){throw 'Mailbox type changed; no conversion was sent.'}
                    # One conversion write only; failed/uncertain writes are never retried automatically.
                    Set-Mailbox -Identity $Id -Type Shared -Confirm:$false -ErrorAction Stop | Out-Null
                }
                for($i=0;$i -lt 6;$i++){
                    $after=Get-Mailbox -Identity $Id -ErrorAction Stop
                    if([string]$after.Guid -ine $Id -or [string]$after.ExternalDirectoryObjectId -ine $ObjectId){throw 'Mailbox readback identity did not match. Outcome is unconfirmed.'}
                    if([string]$after.RecipientTypeDetails -eq 'SharedMailbox'){return 'Verified'}
                    Start-Sleep -Seconds 2
                }
                throw 'Conversion was submitted but SharedMailbox is not yet confirmed. Check mailbox type before retrying.'
            }.ToString() -Params @{Id=[string]$m.Guid;ObjectId=[string]$m.ObjectId;Smtp=[string]$m.Smtp;Upn=$upn;Sam=$sam;ExpectedSid=[string]$script:Current.Ad.SID;Credential=$script:AdCredParams.Credential} -TimeoutSec 90 -Label "Converting $upn to a shared mailbox")
            if($results.Count -ne 1 -or [string]$results[0] -ne 'Verified'){throw 'No verified conversion result was returned. Check mailbox type before retrying.'}
            [void](Invoke-MembershipBridge @{Kind='MailboxComplete';OperationId=$operationId;Outcome='Verified';Detail='Same Exchange mailbox GUID and Entra object ID read back as SharedMailbox.'})
            $operationId=$null;$refresh=$true
            Write-Log "Mailbox conversion verified for $upn / $($m.Smtp): SharedMailbox."
            Set-Status 'Shared mailbox conversion verified.'
        }
    }catch{
        $message=$_.Exception.Message
        if($operationId){try{[void](Invoke-MembershipBridge @{Kind='MailboxComplete';OperationId=$operationId;Outcome='FailedOrUnconfirmed';Detail=$message})}catch{Write-Log 'Mailbox conversion completion auditing failed; check mailbox type before retrying.'}}
        $script:MailboxTypeCheck=$null
        foreach($note in $mailboxTypeLabels){$note.Text='Conversion stopped or unconfirmed. Check mailbox type; see the log.'}
        Write-Log "Mailbox conversion stopped for ${upn}: $message"
        Set-Status $message
    }finally{Set-Busy $false;Update-ConnLabel;Update-Summary}
    if($refresh){$mailboxTypeButtons[0].PerformClick()}
}
foreach($button in $mailboxConvertButtons){$button.Add_Click($convertMailboxAction)}

$btnAssignLicense.Add_Click({
    if($script:Busy){return}
    if(-not $MembershipPipe -or -not $script:Current.Ad -or -not $script:Current.Upn){Set-Status 'Open a person through Inventory Manager before assigning a license.';return}
    $upn=[string]$script:Current.Upn
    $sku='';$operationId=$null;$refresh=$false
    Set-Busy $true
    try {
        if(-not $script:Auth -or $script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){
            Set-Status 'Sign in to Entra with permission to assign licenses...'
            Connect-GraphBrowser @('Directory.Read.All','LicenseAssignment.ReadWrite.All') $txtAdmin.Text.Trim()
        }
        if($script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){throw 'LicenseAssignment.ReadWrite.All was not granted. An authorized Entra administrator must consent and have a license-management role.'}
        Write-Log "License assignment picker requested for $upn; cloud operator $($script:Auth.Account)."
        Set-Status "Loading available licenses for $upn..."
        $data=Get-UserLicenseData $upn -IncludeCatalog
        if([string]$data.Upn -ine $upn -or ($script:Current.Entra -and [string]$script:Current.Entra.id -ine $data.UserId)){throw 'Selected cloud user identity did not match. Reload the person.'}
        if([string]::IsNullOrWhiteSpace($data.UsageLocation)){throw 'Set this user usage location in Entra before assigning a license.'}
        $assigned=@{}
        foreach($a in @($data.Details)+@($data.Assignments)+@($data.AssignedLicenses)){if($a.skuId){$assigned[[string]$a.skuId]=$true}}
        $choices=@($data.Catalog | Where-Object {
            $_.skuId -and -not $assigned.ContainsKey([string]$_.skuId) -and $_.capabilityStatus -eq 'Enabled' -and $_.appliesTo -eq 'User' -and
            $null -ne $_.prepaidUnits.enabled -and $null -ne $_.consumedUnits -and ([long]$_.prepaidUnits.enabled-[long]$_.consumedUnits) -gt 0
        } | Sort-Object skuPartNumber,skuId)
        Write-Log "License assignment picker for ${upn}: $($choices.Count) enabled products with available seats not already assigned."
        if(-not $choices.Count){Set-Status 'No available licenses to assign: products already assigned, unavailable or out of seats are excluded.';return}
        $items=@($choices | ForEach-Object {"$($_.skuPartNumber) | $([long]$_.prepaidUnits.enabled-[long]$_.consumedUnits) seats available | $($_.skuId)"})
        $index=Select-FromList 'Select a license to assign' $items 'Select license'
        if($index -lt 0){Write-Log "License assignment picker cancelled for $upn.";return}
        $choice=$choices[$index];$sku=[string]$choice.skuId
        $prompt="Assign this license?`r`n`r`nPerson: $($script:Current.Display) <$upn>`r`nLicense: $($choice.skuPartNumber)`r`nSKU: $sku`r`nUsage location: $($data.UsageLocation)`r`nCloud administrator: $($script:Auth.Account)`r`n`r`nThis uses one available seat and enables all service plans included in this product."
        if([Windows.Forms.MessageBox]::Show($form,$prompt,'Confirm license assignment','YesNo','Warning') -ne 'Yes'){Write-Log "License assignment cancelled for $upn / $sku before a write.";return}
        if(Test-ScanCancelled){throw 'License assignment cancelled before a write.'}
        $auth=Invoke-MembershipBridge @{Kind='LicensePrepare';Operation='Add';TargetUsername=[string]$script:Current.Ad.SamAccountName;UserSid=[string]$script:Current.Ad.SID;Upn=$upn;CloudUserId=[string]$data.UserId;GroupId=$sku;Name=[string]$choice.skuPartNumber;Account=[string]$script:Auth.Account;TenantId=[string]$script:Auth.TenantId}
        $operationId=$auth.OperationId
        Write-Log "Confirmed assignment requested: $upn / $($choice.skuPartNumber) / $sku; operation $operationId."
        Set-Status "Assigning $($choice.skuPartNumber) to $upn..."
        $result=Invoke-UserLicenseChange ([string]$data.UserId) $upn $sku 'Add'
        [void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome=$result;Detail='Selected SKU present in assignedLicenses with an Active direct assignment and no assignment error on readback.'})
        $operationId=$null;$refresh=$true
        Write-Log "License assigned and verified: $upn / $($choice.skuPartNumber) / $sku."
        Set-Status 'License assigned and verified. Reloading licenses...'
    } catch {
        $message=$_.Exception.Message
        if($operationId){try{[void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome='FailedOrUnconfirmed';Detail=$message})}catch{Write-Log 'License assignment completion auditing failed. Verify licenses before retrying.'}}
        Write-Log "License assignment stopped for $upn / ${sku}: $message"
        $licenseNote.Text='Assignment stopped or unconfirmed. Reload licenses before retrying; see the log.'
        $script:LicenseSnapshot=$null
        Set-Status $message
    } finally {Set-Busy $false;Update-ConnLabel}
    if($refresh){$btnLoadLicenses.PerformClick()}
})

$btnRemoveLicense.Add_Click({
    if($BatchKind -eq 'License' -and $script:BatchPeople.Count){Invoke-BulkLicenseRemove;return}
    if($script:Busy){return}
    $operationId=$null;$refresh=$false
    if(-not $MembershipPipe -or -not $script:Current.Ad -or -not $script:LicenseSnapshot){Set-Status 'Open this person through Inventory Manager and load licenses first.';return}
    $selected=@($script:Grids['Teams'].SelectedRows)
    if($selected.Count -ne 1 -or $selected[0].Tag.Type -ne 'License'){Set-Status 'Select exactly one License row to remove.';return}
    $row=$selected[0].Tag
    $upn=[string]$script:Current.Upn
    $userId=[string]$row.CloudUserId;$sku=[string]$row.SkuId
    Set-Busy $true
    try {
        if(-not $script:Auth -or $script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){
            Set-Status 'Sign in to Entra with permission to remove licenses...'
            Connect-GraphBrowser @('Directory.Read.All','LicenseAssignment.ReadWrite.All') $txtAdmin.Text.Trim()
        }
        if($script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){throw 'LicenseAssignment.ReadWrite.All was not granted. An authorized Entra administrator must consent and have a license-management role.'}
        $fresh=Get-UserLicenseData $upn
        if([string]$fresh.UserId -ine $userId -or [string]$fresh.Upn -ine $upn){throw 'License user identity changed. Reload the person.'}
        $states=@($fresh.Assignments | Where-Object {[string]$_.skuId -ieq $sku})
        $groups=@($states | Where-Object {$_.assignedByGroup})
        if($groups.Count){throw "This license is inherited from a group. Manage the assigning group: $(($groups.assignedByGroup | Sort-Object -Unique) -join ', '). No license change was sent."}
        if(@($states | Where-Object {-not $_.assignedByGroup}).Count -ne 1){throw 'This is no longer a unique direct license assignment. Reload licenses.'}
        $prompt="Remove this specific license?`r`n`r`nPerson: $($script:Current.Display) <$upn>`r`nLicense: $($row.Name)`r`nSKU: $sku`r`nCloud administrator: $($script:Auth.Account)`r`n`r`nAccess to services included in this license may be lost."
        if([Windows.Forms.MessageBox]::Show($form,$prompt,'Confirm license removal','YesNo','Warning') -ne 'Yes'){Write-Log "License removal cancelled for $upn / $sku before a write.";return}
        $auth=Invoke-MembershipBridge @{Kind='LicensePrepare';Operation='Remove';TargetUsername=[string]$script:Current.Ad.SamAccountName;UserSid=[string]$script:Current.Ad.SID;Upn=$upn;CloudUserId=$userId;GroupId=$sku;Name=[string]$row.Name;Account=[string]$script:Auth.Account;TenantId=[string]$script:Auth.TenantId}
        $operationId=$auth.OperationId
        Write-Log "Confirmed removal requested: $upn / $($row.Name) / $sku; operator $($script:Auth.Account); operation $operationId."
        Set-Status "Removing $($row.Name) from $upn..."
        $result=Invoke-UserLicenseChange $userId $upn $sku 'Remove'
        [void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome=$result;Detail='Selected SKU absent from assignedLicenses and licenseAssignmentStates on readback.'})
        $operationId=$null;$refresh=$true
        Write-Log "License removed and verified: $upn / $($row.Name) / $sku."
        Set-Status 'Selected license removed and verified. Reloading licenses...'
    } catch {
        $message=$_.Exception.Message
        if($operationId){try{[void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome='FailedOrUnconfirmed';Detail=$message})}catch{Write-Log 'License completion auditing failed. Verify the license state before retrying.'}}
        Write-Log "License removal stopped for $upn / ${sku}: $message"
        $licenseNote.Text='Removal stopped or unconfirmed. Reload licenses before retrying; see the log.'
        Set-Status $message
        $script:LicenseSnapshot=$null
    } finally {Set-Busy $false;Update-ConnLabel}
    if($refresh){$btnLoadLicenses.PerformClick()}
})

$btnLoadLicenses.Add_Click({
    if($BatchKind -eq 'License' -and $script:BatchPeople.Count){Invoke-BulkLicenseReview;return}
    if($script:Busy){return}
    if(-not $script:Current -or -not $script:Current.Upn){Set-Status 'Look up a person before loading licenses.';return}
    $upn=[string]$script:Current.Upn
    Set-Busy $true
    try {
        # Replace only license rows. Group memberships remain available in the same grid.
        $script:LicenseSnapshot=$null
        for($i=$script:Rows['Teams'].Count-1;$i -ge 0;$i--){if($script:Rows['Teams'][$i].Type -eq 'License'){$script:Rows['Teams'].RemoveAt($i)}}
        $licenseNote.Text='Loading licenses...';Update-Grids
        Write-Log "License read requested for $upn."
        if(-not $script:Auth){Connect-GraphBrowser $script:GraphScopes $txtAdmin.Text.Trim()}
        Set-Status "Reading assigned licenses for $upn..."
        $data=Get-UserLicenseData $upn
        if($upn -ine $script:Current.Upn -or ($script:Current.Entra -and [string]$script:Current.Entra.id -ine $data.UserId)){
            throw 'Selected person changed while licenses were loading. Load licenses again.'
        }
        $skus=@{}
        foreach($d in @($data.Details)){if($d.skuId){$skus[[string]$d.skuId]=$d}}
        foreach($a in @($data.Assignments)){if($a.skuId -and -not $skus.ContainsKey([string]$a.skuId)){$skus[[string]$a.skuId]=[pscustomobject]@{skuId=$a.skuId;skuPartNumber='';servicePlans=@()}}}
        foreach($sku in @($skus.Keys | Sort-Object)){
            $d=$skus[$sku]
            $assignments=@($data.Assignments | Where-Object {[string]$_.skuId -ieq $sku})
            $how=if($assignments.Count){(@($assignments | ForEach-Object {
                $via=if($_.assignedByGroup){"Group $($_.assignedByGroup)"}else{'Direct'}
                "$via : $($_.state)$(if($_.error){' ('+$_.error+')'})"
            }) -join '; ')}else{'Assignment source not returned'}
            $plans=@($d.servicePlans | ForEach-Object {"$($_.servicePlanName): $($_.provisioningStatus)"}) -join '; '
            $name=if($d.skuPartNumber){[string]$d.skuPartNumber}else{"SKU $sku"}
            $row=New-Row -Name $name -Type 'License' -How $how -Source 'Microsoft 365' -Mail $upn -Detail "SKU: $sku; Service plans: $plans"
            $row | Add-Member -NotePropertyName SkuId -NotePropertyValue $sku
            $row | Add-Member -NotePropertyName CloudUserId -NotePropertyValue $data.UserId
            $script:Rows['Teams'].Add($row)
        }
        $script:LicenseSnapshot=$data
        $licenseNote.Text=if($skus.Count){"$($skus.Count) licenses loaded at $(Get-Date -Format HH:mm). Filter rows by License."}else{'No assigned licenses returned for this person.'}
        Update-Grids;Update-Summary
        Write-Log "Licenses loaded for $upn (Entra user $($data.UserId)): $($skus.Count) SKUs; operator $($script:Auth.Account)."
        Set-Status "Licenses loaded for $upn. Results are included in Export All to CSV."
    } catch {
        $licenseNote.Text='Licenses could not be loaded. See the log; this does not mean the person has no licenses.'
        Write-Log "License read failed for ${upn}: $($_.Exception.Message)"
        Set-Status 'License loading failed or was cancelled - see the log.'
    } finally {Set-Busy $false;Update-ConnLabel}
})

$btnLookup.Add_Click({
    if ($script:Busy) { return }
    Set-Busy $true
    try { Invoke-Lookup } catch { Write-Log "Look up failed: $($_.Exception.Message)"; Set-Status "Look up failed - see the log." } finally { Set-Busy $false }
})

$btnCancel.Add_Click({ $script:CancelRequested = $true; Set-Status "Cancelling..." })

$btnGraph.Add_Click({
    if ($script:Busy) { return }
    Set-Busy $true
    try {
        Set-Status "Waiting for Entra sign-in in your browser..."
        Connect-GraphBrowser $script:GraphScopes $txtAdmin.Text.Trim()
        Write-Log "Entra: signed in as $($script:Auth.Account)."
        Set-Status "Signed in to Entra. Look Up a user."
    } catch {
        Write-Log "Entra sign-in failed: $($_.Exception.Message)"
        Set-Status "Entra sign-in failed - see the log."
    } finally { Set-Busy $false; Update-ConnLabel }
})

$btnExo.Add_Click({
    if ($script:Busy) { return }
    Set-Busy $true
    try {
        Save-Settings
        Connect-Exo $txtAdmin.Text.Trim()
        Write-Log "Exchange Online: connected as $($script:ExoAccount)."
        Set-Status "Connected to Exchange Online. Click Scan Mailbox Permissions."
    } catch {
        Write-Log "Exchange Online connection failed: $_"
        Set-Status "Exchange Online connection failed - see the log."
    } finally { Set-Busy $false; Update-ConnLabel }
})

$btnScan.Add_Click({
    if ($script:Busy) { return }
    if (-not (Test-ExoConnected)) { Set-Status "Connect Exchange Online first."; return }
    Set-Busy $true
    try {
        Write-Log "Mailbox permission scan started."
        $script:Cache = Invoke-MailboxScan -OnSnapshot { param($snapshot) $script:Cache=$snapshot; Update-CacheLabel; if($script:Current){Update-MailboxTabs;Update-Grids} }
        Write-Log "Scan done: $(@($script:Cache.Mailboxes).Count) mailboxes, $(@($script:Cache.FullAccess).Count) Full Access + $(@($script:Cache.SendAs).Count) Send As entries, $($script:Cache.Errors) unreadable."
        Update-CacheLabel
        if ($script:Current) { Update-MailboxTabs; Update-Grids; Update-Summary }
        Set-Status $(if($script:Cache.Complete){"Mailbox permissions scanned and cached."}else{"Partial scan retained; $($script:Cache.Errors) failed reads, $(@($script:Cache.Unscanned).Count) unscanned. $($script:Cache.Error)"})
    } catch {
        Write-Log "Mailbox scan failed: $_"
        Set-Status "Mailbox scan failed or was cancelled - the previous cache (if any) is kept."
        if (-not $script:ExoRs) { Update-ConnLabel }
    } finally { Set-Busy $false; Update-ConnLabel }
})

$txtFilter.Add_TextChanged({ Update-Grids })

$btnExport.Add_Click({
    if (-not $script:Current) { Set-Status "Look up a user first."; return }
    $all = New-Object System.Collections.Generic.List[object]
    foreach ($k in $script:TabDefs.Keys) {
        $cat = $script:TabDefs[$k].Title -replace '&&', '&'
        foreach ($r in $script:Rows[$k]) {
            $all.Add([pscustomobject]@{
                User = $script:Current.Upn; Category = $cat; Name = $r.Name; Type = $r.Type; Permission = $r.Permission
                Membership = $r.How; Source = $r.Source; Email = $r.Mail; Details = $r.Detail
            })
        }
    }
    $dlg = New-Object System.Windows.Forms.SaveFileDialog
    if($script:MailboxTypeCheck){
        $m=$script:MailboxTypeCheck
        $all.Add([pscustomobject]@{User=$script:Current.Upn;Category='Mailbox type';Name=$m.Label;Type=$m.Type;Permission='';Membership='';Source='Exchange Online (live read)';Email=$m.PrimarySmtp;Details="Shared: $($m.Shared); checked $($m.CheckedAt)"})
    }
    $dlg.Filter = "CSV files (*.csv)|*.csv"
    $safe = ($script:Current.Upn -replace '@.*$', '') -replace '[^\w.-]', '_'
    $dlg.FileName = "UserAccess_$($safe)_$(Get-Date -Format 'yyyy-MM-dd').csv"
    if ($dlg.ShowDialog($form) -eq "OK") {
        try {
            $all | Export-Csv -Path $dlg.FileName -NoTypeInformation -Encoding UTF8
            Write-Log "Exported $($all.Count) rows to $($dlg.FileName)"
            Set-Status "Exported $($all.Count) rows."
        } catch { Write-Log "Export failed: $($_.Exception.Message)" }
    }
})

# Distribution-list controls share the owned viewer and its Exchange runspace.
$dlBar = New-Object System.Windows.Forms.FlowLayoutPanel
$dlBar.Dock = 'Top'; $dlBar.Height = 65
$btnDlLoad = New-Btn 'Refresh lists' 0 0 115
$btnDlAdd = New-Btn 'Add to lists...' 0 0 115
$btnDlRemove = New-Btn 'Remove selected' 0 0 135
$dlNote = New-Object System.Windows.Forms.Label
$dlNote.AutoSize = $true; $dlNote.Text = 'Static distribution lists. Nested memberships are read-only; dynamic lists use rules and are not listed.'
$dlBar.Controls.AddRange(@($btnDlLoad,$btnDlAdd,$btnDlRemove,$dlNote))
$script:Pages['DL'].Controls.Add($dlBar)
# Dock the toolbar before filling the remaining page; bringing the toolbar to the
# front docked Fill across the whole page and covered headings/first group rows.
$script:Grids['DL'].BringToFront()
$script:DlSnapshot = $null; $script:DlWriting = $false
$script:BatchPeople = @()
if ($BatchUsersBase64) {
    if (-not $MembershipPipe -or -not $HostWindow) { throw 'Bulk actions must be opened through Inventory Manager.' }
    $decodedPeople = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($BatchUsersBase64)) | ConvertFrom-Json
    $script:BatchPeople = @($decodedPeople)
    if (@($script:BatchPeople | Where-Object { -not $_.Username }).Count) { throw 'The selected people could not be decoded. Close this window and select them again.' }
    if (-not $script:BatchPeople.Count) { throw 'No people were selected.' }
    $script:SelectionNoun=if($script:BatchPeople.Count -eq 1){'person'}else{'people'}
    $script:SelectionDisplayText=if($script:BatchPeople.Count -eq 1){"$($script:BatchPeople[0].Display) ($($script:BatchPeople[0].Username))"}else{"$($script:BatchPeople.Count) selected people"}
    $script:SelectionActionText=if($script:BatchPeople.Count -eq 1){"$BatchOperation this person"}else{"$BatchOperation selected people"}
    $script:DistributionActionLabel=if($script:BatchPeople.Count -eq 1){'Distribution-list update'}else{'Distribution-list updates'}
}

$script:BulkLicensePlan=$null
function Show-BulkLicenseResults {
    $script:Rows['Teams'].Clear()
    foreach($entry in $script:BulkLicensePlan.People){
        $mail=if($entry.Data){[string]$entry.Data.Upn}else{''}
        $row=New-Row -Name "$($entry.Person.Display) ($($entry.Person.Username))" -Type 'License removal' -How $entry.Result -Source 'Microsoft 365' -Mail $mail -Detail "$($script:BulkLicensePlan.Name); SKU $($script:BulkLicensePlan.Sku); $($entry.Detail)"
        $script:Rows['Teams'].Add($row)
    }
    $script:Current=[pscustomobject]@{Upn='Selected users';Display="$($script:BatchPeople.Count) selected people";Ad=$null;Entra=$null;OwnMailbox=$null}
    Update-Grids
}
function Invoke-BulkLicenseReview {
    if($script:Busy){return}
    Set-Busy $true
    $script:BulkLicensePlan=$null;$script:LicenseSnapshot=$null
    $script:Rows['Teams'].Clear();Update-Grids
    try {
        if(-not $script:Auth){Connect-GraphBrowser $script:GraphScopes $txtAdmin.Text.Trim()}
        Write-Log ("Bulk license review requested for selected accounts: "+(($script:BatchPeople | ForEach-Object Username) -join ', '))
        $entries=New-Object 'System.Collections.Generic.List[object]'
        $products=@{}
        foreach($person in $script:BatchPeople){
            if(Test-ScanCancelled){throw 'License review cancelled; no changes were sent.'}
            Set-Status "Reviewing licenses for $($person.Username)..."
            try {
                $data=Get-UserLicenseData '' -AdUsername $person.Username
                foreach($d in @($data.Details)){
                    if($d.skuId){$products[[string]$d.skuId]=if($d.skuPartNumber){[string]$d.skuPartNumber}else{[string]$d.skuId}}
                }
                foreach($a in @($data.Assignments)+@($data.AssignedLicenses)){if($a.skuId -and -not $products.ContainsKey([string]$a.skuId)){$products[[string]$a.skuId]=[string]$a.skuId}}
                $entries.Add([pscustomobject]@{Person=$person;Data=$data;Result='';Detail='';Reported=$false})
                Write-Log "Bulk license review read $($person.Username) / $($data.Upn)."
            }catch{
                $entries.Add([pscustomobject]@{Person=$person;Data=$null;Result='Failed to read';Detail=$_.Exception.Message;Reported=$false})
                Write-Log "Bulk license review failed for $($person.Username): $($_.Exception.Message)"
            }
        }
        if(Test-ScanCancelled){throw 'License review cancelled; no changes were sent.'}
        if(-not $products.Count){
            $script:BulkLicensePlan=[pscustomobject]@{Sku='';Name='No readable license products';People=$entries.ToArray()}
            foreach($entry in $entries){if($entry.Data){$entry.Result='Not assigned';$entry.Detail='No assigned licenses returned.'}}
            Show-BulkLicenseResults
            Set-Status 'No license products available to remove. See individual read results.';return
        }
        $keys=@($products.Keys | Sort-Object {$products[$_]})
        $options=@($keys | ForEach-Object {"$($products[$_]) | $_"})
        $index=Select-FromList 'Select the license to remove from these users' $options 'Select license'
        if($index -lt 0){Write-Log 'Bulk license review picker cancelled; no changes sent.';return}
        $sku=[string]$keys[$index]
        foreach($entry in $entries){
            if(-not $entry.Data){continue}
            $states=@($entry.Data.Assignments | Where-Object {[string]$_.skuId -ieq $sku})
            $groups=@($states | Where-Object {$_.assignedByGroup})
            if($groups.Count){$entry.Result='Skipped: group-inherited';$entry.Detail='Assigning groups: '+(($groups.assignedByGroup | Sort-Object -Unique) -join ', ')}
            elseif(@($states | Where-Object {-not $_.assignedByGroup}).Count -eq 1){$entry.Result='Ready';$entry.Detail='Direct assignment; not yet changed.'}
            elseif(@($entry.Data.AssignedLicenses | Where-Object {[string]$_.skuId -ieq $sku}).Count -or @($entry.Data.Details | Where-Object {[string]$_.skuId -ieq $sku}).Count){$entry.Result='Skipped: source unknown';$entry.Detail='A unique direct assignment could not be verified.'}
            else{$entry.Result='Skipped: not assigned';$entry.Detail='This person does not have the selected license.'}
        }
        $script:BulkLicensePlan=[pscustomobject]@{Sku=$sku;Name=[string]$products[$sku];People=$entries.ToArray()}
        $script:LicenseSnapshot=$script:BulkLicensePlan
        Show-BulkLicenseResults
        $ready=@($entries | Where-Object {$_.Result -eq 'Ready'}).Count
        $licenseNote.Text="$ready ready for removal; review all rows, then choose Remove from selected users."
        Write-Log "Bulk license review complete: SKU $sku; $ready direct assignments ready; $($entries.Count-$ready) skipped or unreadable."
        Set-Status 'Review complete. No license changes have been sent.'
    }catch{Write-Log "Bulk license review stopped: $($_.Exception.Message)";Set-Status $_.Exception.Message}
    finally{Set-Busy $false;Update-ConnLabel}
}
function Invoke-BulkLicenseRemove {
    if($script:Busy -or -not $script:BulkLicensePlan -or -not $script:LicenseSnapshot){return}
    $plan=$script:BulkLicensePlan;$began=$false
    $eligible=@($plan.People | Where-Object {$_.Result -eq 'Ready'})
    if(-not $eligible.Count){Set-Status 'No verified direct assignments are ready for removal.';return}
    Set-Busy $true
    try {
        if(-not $script:Auth -or $script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){Connect-GraphBrowser @('Directory.Read.All','LicenseAssignment.ReadWrite.All') $txtAdmin.Text.Trim()}
        if($script:Auth.Scopes -notcontains 'LicenseAssignment.ReadWrite.All'){throw 'LicenseAssignment.ReadWrite.All was not granted. Sign in with an authorized license administrator.'}
        $people=($plan.People | ForEach-Object {"$($_.Person.Display) ($($_.Person.Username)): $($_.Result)"}) -join "`r`n"
        $prompt="Remove $($plan.Name) from $($eligible.Count) users with direct assignments?`r`nSKU: $($plan.Sku)`r`nCloud administrator: $($script:Auth.Account)`r`n`r`n$people`r`n`r`nOnly Ready entries will be changed. Access to this product may be lost. Group-inherited licenses are skipped."
        if([Windows.Forms.MessageBox]::Show($form,$prompt,'Confirm bulk license removal','YesNo','Warning') -ne 'Yes'){Write-Log 'Bulk license removal cancelled before writes.';return}
        [void](Invoke-MembershipBridge @{Kind='LicenseBatchBegin'});$began=$true
        foreach($entry in $plan.People){
            if(Test-ScanCancelled){break}
            $operationId=$null
            if($entry.Result -ne 'Ready'){
                [void](Invoke-MembershipBridge @{Kind='LicenseReport';Operation='Remove';TargetUsername=$entry.Person.Username;GroupId=$plan.Sku;Name=$plan.Name;Outcome=$(if($entry.Result -eq 'Failed to read'){'FailedBeforeWrite'}else{'Skipped'});Account=[string]$script:Auth.Account;TenantId=[string]$script:Auth.TenantId;Detail=$entry.Result+'; '+$entry.Detail})
                $entry.Reported=$true
                Write-Log "Bulk license removal $($entry.Person.Username) / $($plan.Sku): $($entry.Result); $($entry.Detail)"
                continue
            }
            try {
                $data=$entry.Data
                Set-Status "Removing $($plan.Name) from $($entry.Person.Username)..."
                $auth=Invoke-MembershipBridge @{Kind='LicensePrepare';Operation='Remove';TargetUsername=$entry.Person.Username;UserSid=[string]$data.Ad.SID;Upn=[string]$data.Upn;CloudUserId=[string]$data.UserId;GroupId=$plan.Sku;Name=$plan.Name;Account=[string]$script:Auth.Account;TenantId=[string]$script:Auth.TenantId}
                $operationId=$auth.OperationId
                $result=Invoke-UserLicenseChange ([string]$data.UserId) ([string]$data.Upn) ([string]$plan.Sku) 'Remove'
                [void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome=$result;Detail='Selected SKU absent from assignedLicenses and licenseAssignmentStates on readback.'})
                $entry.Reported=$true
                $operationId=$null;$entry.Result='Removed (verified)';$entry.Detail='Confirmed absent after removal.'
            }catch{
                $entry.Result='Failed or unconfirmed';$entry.Detail=$_.Exception.Message
                if($operationId){[void](Invoke-MembershipBridge @{Kind='LicenseComplete';OperationId=$operationId;Outcome='FailedOrUnconfirmed';Detail=$entry.Detail})}
                else{[void](Invoke-MembershipBridge @{Kind='LicenseReport';Operation='Remove';TargetUsername=$entry.Person.Username;GroupId=$plan.Sku;Name=$plan.Name;Outcome='FailedBeforeWrite';Account=[string]$script:Auth.Account;Detail=$entry.Detail})}
                $entry.Reported=$true
            }
            Write-Log "Bulk license removal $($entry.Person.Username) / $($plan.Sku): $($entry.Result); $($entry.Detail)"
            Show-BulkLicenseResults
        }
    }catch{Write-Log "Bulk license removal stopped: $($_.Exception.Message)";Set-Status $_.Exception.Message}
    finally{
        if($began){
            foreach($entry in $plan.People){if($entry.Result -eq 'Ready'){
                $entry.Result='Not attempted';$entry.Detail='Stopped before this person was changed.'
                Write-Log "Bulk license removal $($entry.Person.Username) / $($plan.Sku): not attempted."
            }}
            foreach($entry in $plan.People){if(-not $entry.Reported){
                try{
                    [void](Invoke-MembershipBridge @{Kind='LicenseReport';Operation='Remove';TargetUsername=$entry.Person.Username;GroupId=$plan.Sku;Name=$plan.Name;Outcome=$(if($entry.Result -like 'Failed*'){'FailedOrUnconfirmed'}else{'Skipped'});Account=[string]$script:Auth.Account;Detail=$entry.Result+'; '+$entry.Detail})
                    $entry.Reported=$true
                }catch{Write-Log "Shared outcome auditing failed for $($entry.Person.Username)."}
            }}
            try{[void](Invoke-MembershipBridge @{Kind='LicenseBatchEnd'})}catch{Write-Log 'Batch completion auditing failed; review individual outcomes.'}
            $script:LicenseSnapshot=$null
            Show-BulkLicenseResults
            $removed=@($plan.People | Where-Object {$_.Result -eq 'Removed (verified)'}).Count
            $failed=@($plan.People | Where-Object {$_.Result -like 'Failed*'}).Count
            $licenseNote.Text="$removed removed; $failed failed/unconfirmed. Export All to CSV saves individual results."
            Set-Status 'Bulk license removal ended. Review individual results before retrying.'
        }
        Set-Busy $false;Update-ConnLabel
    }
}

function Update-DlButtons {
    if($BatchKind -eq 'License' -and $script:BatchPeople.Count){
        foreach($control in @($btnLookup,$btnGraph,$btnScan,$btnExo,$btnExoSignOut)){$control.Enabled=$false}
        return
    }
    $btnDlLoad.Enabled = -not $script:Busy
    $canWrite = -not $script:Busy -and $MembershipPipe -and $script:DlSnapshot -and $script:Current.Ad
    $btnDlAdd.Enabled = [bool]$canWrite; $btnDlRemove.Enabled = [bool]$canWrite
    if ($script:BatchPeople.Count) {
        $btnDlAdd.Enabled = -not $script:Busy -and $null -ne $script:DlSnapshot
        $btnDlRemove.Enabled = $false
        foreach ($control in @($btnLookup,$btnGraph,$btnScan)) { $control.Enabled=$false }
    }
}
function Invoke-MembershipBridge([hashtable]$Request) {
    if (-not $MembershipPipe) { throw 'Open this person through Inventory Manager to change memberships.' }
    $pipe = New-Object IO.Pipes.NamedPipeClientStream('.', $MembershipPipe, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $connect = $pipe.ConnectAsync(5000)
        while (-not $connect.IsCompleted) { [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 30 }
        $connect.GetAwaiter().GetResult()
        $encoding = New-Object Text.UTF8Encoding($false)
        $reader = New-Object IO.StreamReader($pipe,$encoding,$false,4096,$true)
        $writer = New-Object IO.StreamWriter($pipe,$encoding,4096,$true)
        try {
            $writer.AutoFlush = $true
            $writer.WriteLine(($Request | ConvertTo-Json -Compress))
            $read = $reader.ReadLineAsync(); $deadline = (Get-Date).AddMinutes(3)
            while (-not $read.IsCompleted) {
                if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for the membership audit. Verify the result before retrying.' }
                [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 30
            }
            $reply = $read.GetAwaiter().GetResult() | ConvertFrom-Json
            if (-not $reply.Allowed) { throw "$($reply.Error)" }
            return $reply
        } finally { $reader.Dispose(); $writer.Dispose() }
    } finally { $pipe.Dispose() }
}
function Open-DlConnection {
    if (-not $script:BatchPeople.Count -and -not $script:Current.Upn) { throw 'Look up a person with an email/UPN first.' }
    if (-not (Test-ExoConnected)) { Connect-Exo $txtAdmin.Text.Trim() }
    Update-ExoTokenIfNeeded
    Update-ConnLabel
}
function Convert-DlRow($g,[string]$How) {
    $known = $null -ne $g.PSObject.Properties['IsDirSynced'] -and $null -ne $g.IsDirSynced
    [pscustomobject]@{ Name="$($g.DisplayName)"; Guid="$($g.Guid)"; Dn="$($g.DistinguishedName)";
        Mail="$($g.PrimarySmtpAddress)"; How=$How; Synced=($g.IsDirSynced -eq $true); SyncKnown=$known;
        Source=$(if (-not $known){'Unknown'}elseif($g.IsDirSynced){'AD synchronized'}else{'Exchange cloud'});
        Type='Distribution list'; Permission='Membership'; Detail=$(if($How -like 'Nested*'){'Remove through the parent group'}elseif($g.IsDirSynced){'Changes await directory synchronization'}else{''}) }
}
function Refresh-DlMemberships {
    $script:DlSnapshot = $null; $script:Rows['DL'].Clear(); Update-Grids
    if ($MembershipPipe) { [void](Invoke-MembershipBridge @{Kind='View'}) }
    Open-DlConnection
    $snapshot = Invoke-ExoAsync -Script {
        param($Upn)
        $recipient = Get-Recipient -Identity $Upn -ErrorAction Stop
        if (-not $recipient.DistinguishedName -or -not $recipient.Guid) { throw 'Could not verify the Exchange recipient.' }
        $queue = New-Object Collections.Queue
        $queue.Enqueue([pscustomobject]@{Dn="$($recipient.DistinguishedName)"; Via='Direct'})
        $seen = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        $lists = New-Object Collections.Generic.List[object]
        while ($queue.Count) {
            $node=$queue.Dequeue(); $dn=$node.Dn.Replace("'","''")
            foreach ($g in @(Get-DistributionGroup -Filter "Members -eq '$dn'" -ResultSize Unlimited -ErrorAction Stop)) {
                if (-not $seen.Add("$($g.Guid)")) { continue }
                if ("$($g.RecipientTypeDetails)" -in @('MailUniversalDistributionGroup','MailNonUniversalGroup')) {
                    $lists.Add([pscustomobject]@{Group=$g;How=$node.Via})
                }
                if ($g.DistinguishedName) { $queue.Enqueue([pscustomobject]@{Dn="$($g.DistinguishedName)";Via="Nested via $($g.DisplayName)"}) }
            }
        }
        [pscustomobject]@{RecipientGuid="$($recipient.Guid)";Lists=$lists.ToArray()}
    }.ToString() -Params @{Upn=$script:Current.Upn} -TimeoutSec 180 -Label 'Reading distribution memberships'
    foreach ($item in @($snapshot.Lists)) { $script:Rows['DL'].Add((Convert-DlRow $item.Group $item.How)) }
    $script:DlSnapshot=$snapshot
    Update-Grids
    Write-Log "Distribution memberships loaded for $($script:Current.Upn): $($script:Rows['DL'].Count) static lists."
    Set-Status 'Distribution lists loaded. Dynamic lists are rule-based and are not listed.'
}
function Select-DlAdditions($Rows,[string]$Operation='Add') {
    $dlg=New-Object Windows.Forms.Form
    $dlg.Text=if($Operation -eq 'Remove'){'Remove from distribution lists'}else{'Add to distribution lists'}; $dlg.Size=New-Object Drawing.Size(760,490); $dlg.StartPosition='CenterParent'
    $search=New-Object Windows.Forms.TextBox; $search.Dock='Top'
    $list=New-Object Windows.Forms.CheckedListBox; $list.Dock='Fill'; $list.CheckOnClick=$true
    $selected=New-Object 'Collections.Generic.HashSet[string]'
    $all=@($Rows | Sort-Object Name,Mail)
    $populate={
        foreach($i in $list.CheckedIndices){[void]$selected.Add($list.Items[$i].Row.Guid)}
        foreach($i in 0..($list.Items.Count-1)){if($i -ge 0 -and $i -lt $list.Items.Count -and -not $list.GetItemChecked($i)){[void]$selected.Remove($list.Items[$i].Row.Guid)}}
        $list.Items.Clear()
        foreach($r in $all){if(-not $search.Text -or "$($r.Name) $($r.Mail)".IndexOf($search.Text,[StringComparison]::OrdinalIgnoreCase) -ge 0){
            $item=[pscustomobject]@{Text="$($r.Name) <$($r.Mail)> [$($r.Source)]";Row=$r}
            [void]$list.Items.Add($item,$selected.Contains($r.Guid))
        }}
    }
    $list.DisplayMember='Text'; $search.Add_TextChanged($populate)
    $ok=New-Object Windows.Forms.Button; $ok.Text=if($Operation -eq 'Remove'){'Remove selected'}else{'Add selected'}; $ok.Dock='Bottom'; $ok.Height=35; $ok.DialogResult='OK'
    $dlg.Controls.AddRange(@($list,$search,$ok)); & $populate
    try {
        if($dlg.ShowDialog($form) -ne 'OK'){return @()}
        & $populate
        return @($all | Where-Object {$selected.Contains($_.Guid)})
    } finally {$dlg.Dispose()}
}
function Change-DlMemberships([string]$Operation,$Lists,[switch]$SkipConfirmation,[switch]$SkipRefresh) {
    if(-not $Lists.Count){return}
    $names=($Lists | ForEach-Object {"$($_.Name) <$($_.Mail)>"}) -join "`r`n"
    if(-not $SkipConfirmation -and [Windows.Forms.MessageBox]::Show($form,"$Operation distribution membership for $($script:Current.Upn)?`r`n`r`n$names",'Confirm distribution-list change','YesNo','Warning') -ne 'Yes'){
        [void](Invoke-MembershipBridge @{Kind='Cancel'});return
    }
    $wasWriting=$script:DlWriting; $script:DlWriting=$true
    try {
        foreach($row in $Lists){
            if ($script:CancelRequested) { Write-Log "Batch stopped before $($script:Current.Upn) / $($row.Mail)."; break }
            $operationId=$null
            try {
                if(-not $row.SyncKnown){throw 'The list management source is unknown. Refresh or manage it directly in Exchange.'}
                $fresh=Invoke-ExoAsync -Script {
                    param($Id,$Upn,$ExpectedRecipient,$Smtp,$Synced)
                    $g=Get-DistributionGroup -Identity $Id -ErrorAction Stop
                    $u=Get-Recipient -Identity $Upn -ErrorAction Stop
                    if("$($u.Guid)" -ne $ExpectedRecipient -or "$($g.Guid)" -ne $Id -or "$($g.PrimarySmtpAddress)" -ne $Smtp){throw 'Recipient/list identity changed. Refresh before retrying.'}
                    if("$($g.RecipientTypeDetails)" -notin @('MailUniversalDistributionGroup','MailNonUniversalGroup')){throw 'Only static distribution lists can be changed here.'}
                    if($null -eq $g.IsDirSynced -or [bool]$g.IsDirSynced -ne $Synced){throw 'List management source changed. Refresh before retrying.'}
                    $g
                }.ToString() -Params @{Id=$row.Guid;Upn=$script:Current.Upn;ExpectedRecipient=$script:DlSnapshot.RecipientGuid;Smtp=$row.Mail;Synced=[bool]$row.Synced} -Label 'Verifying distribution list'
                $auth=Invoke-MembershipBridge @{Kind='Prepare';TargetUsername="$($script:Current.Ad.SamAccountName)";Operation=$Operation;Upn=$script:Current.Upn;UserSid="$($script:Current.Ad.SID)";GroupId=$row.Guid;Smtp=$row.Mail;Name=$row.Name;Synced=[bool]$row.Synced}
                $operationId=$auth.OperationId
                if($row.Synced){
                    $mail=ConvertTo-LdapFilterValue $row.Mail
                    $groups=@(Invoke-ExoAsync -Script {
                        param($MailFilter,$Credential)
                        Import-Module ActiveDirectory -ErrorAction Stop
                        Get-ADGroup -LDAPFilter "(&(objectClass=group)(mail=$MailFilter))" -Properties mail,GroupCategory,SID -Credential $Credential -ErrorAction Stop
                    }.ToString() -Params @{MailFilter=$mail;Credential=$script:AdCredParams.Credential} -TimeoutSec 45 -Label 'Resolving AD distribution list')
                    if($groups.Count -ne 1 -or "$($groups[0].GroupCategory)" -ne 'Distribution'){throw 'Could not uniquely verify the AD distribution group.'}
                    $result=Invoke-MembershipBridge @{Kind='ApplySynced';OperationId=$operationId;AdDn="$($groups[0].DistinguishedName)";AdSid="$($groups[0].SID)"}
                    $detail=$result.Detail
                } else {
                    $result=Invoke-ExoAsync -Script {
                        param($Id,$Upn,$ExpectedRecipient,$Operation,$Smtp)
                        $u=Get-Recipient -Identity $Upn -ErrorAction Stop
                        $g=Get-DistributionGroup -Identity $Id -ErrorAction Stop
                        if("$($u.Guid)" -ne $ExpectedRecipient -or "$($g.PrimarySmtpAddress)" -ne $Smtp -or $null -eq $g.IsDirSynced -or $g.IsDirSynced -or "$($g.RecipientTypeDetails)" -notin @('MailUniversalDistributionGroup','MailNonUniversalGroup')){throw 'List or recipient changed; no write attempted.'}
                        $dn="$($u.DistinguishedName)".Replace("'","''"); $smtpFilter=$Smtp.Replace("'","''")
                        $filter="PrimarySmtpAddress -eq '$smtpFilter' -and Members -eq '$dn'"
                        $exists=@(Get-DistributionGroup -Filter $filter -ResultSize Unlimited -ErrorAction Stop).Count -gt 0
                        $wanted=$Operation -eq 'Add'
                        if($exists -eq $wanted){return 'NoChange'}
                        if($wanted){Add-DistributionGroupMember -Identity $Id -Member $u.DistinguishedName -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop}
                        else{Remove-DistributionGroupMember -Identity $Id -Member $u.DistinguishedName -BypassSecurityGroupManagerCheck -Confirm:$false -ErrorAction Stop}
                        for($i=0;$i -lt 4;$i++){
                            $now=@(Get-DistributionGroup -Filter $filter -ResultSize Unlimited -ErrorAction Stop).Count -gt 0
                            if($now -eq $wanted){return 'Succeeded'}
                            Start-Sleep -Seconds 2
                        }
                        throw 'Write was sent but read-back did not confirm it. Verify membership before retrying.'
                    }.ToString() -Params @{Id=$row.Guid;Upn=$script:Current.Upn;ExpectedRecipient=$script:DlSnapshot.RecipientGuid;Operation=$Operation;Smtp=$row.Mail} -Label "$Operation distribution membership"
                    $outcome="$result"
                    [void](Invoke-MembershipBridge @{Kind='Complete';OperationId=$operationId;Outcome=$outcome;Detail='Exchange direct membership checked after request; nested memberships were not changed.'})
                    $detail=if($outcome -eq 'NoChange'){
                        if($Operation -eq 'Remove'){'Not a direct member; no change'}else{'Already a direct member; no change'}
                    }elseif($Operation -eq 'Remove'){'Removed direct membership (verified)'}else{'Added direct membership (verified)'}
                }
                $operationId=$null
                Write-Log "$($script:Current.Upn) - $Operation $($row.Mail): $detail"
                if ($script:BatchPeople.Count) { $script:DlBatchResults.Add([pscustomobject]@{Person=$script:Current.Upn;Username="$($script:Current.Ad.SamAccountName)";List=$row.Mail;Result=$detail}) }
            } catch {
                $errorText=$_.Exception.Message
                if($operationId){try{[void](Invoke-MembershipBridge @{Kind='Complete';OperationId=$operationId;Outcome='FailedOrUncertain';Detail=$errorText})}catch{Write-Log "Audit completion failed: $($_.Exception.Message)"}}
                Write-Log "$($script:Current.Upn) - $Operation $($row.Mail) failed or unconfirmed: $errorText"
                if ($script:BatchPeople.Count) { $script:DlBatchResults.Add([pscustomobject]@{Person=$script:Current.Upn;Username="$($script:Current.Ad.SamAccountName)";List=$row.Mail;Result="Failed or unconfirmed: $errorText"}) }
            }
        }
        if (-not $SkipRefresh) { Refresh-DlMemberships }
    } finally {$script:DlWriting=$wasWriting}
}
$btnDlLoad.Add_Click({
    if($script:Busy){return}; Set-Busy $true
    try{if($script:BatchPeople.Count){Load-BulkDlLists}else{Refresh-DlMemberships}}catch{Write-Log "Distribution-list read failed: $($_.Exception.Message)";Set-Status 'Could not load distribution lists. See log.'}finally{Set-Busy $false}
})
$btnDlAdd.Add_Click({
    if($script:BatchPeople.Count){Invoke-BulkDlChange;return}
    if($script:Busy){return}; Set-Busy $true
    try{
        Open-DlConnection
        $available=Invoke-ExoAsync -Script {
            Get-DistributionGroup -Filter "RecipientTypeDetails -eq 'MailUniversalDistributionGroup' -or RecipientTypeDetails -eq 'MailNonUniversalGroup'" -ResultSize Unlimited -ErrorAction Stop
        }.ToString() -Label 'Loading distribution lists'
        $direct=@($script:Rows['DL'] | Where-Object How -eq 'Direct' | ForEach-Object Guid)
        $rows=@($available | Where-Object {"$($_.Guid)" -notin $direct} | ForEach-Object {Convert-DlRow $_ 'Direct'})
        $chosen=@(Select-DlAdditions $rows)
        if($chosen.Count){Change-DlMemberships 'Add' $chosen}else{[void](Invoke-MembershipBridge @{Kind='Cancel'})}
    }catch{Write-Log "Distribution-list addition failed: $($_.Exception.Message)"}finally{Set-Busy $false}
})
$btnDlRemove.Add_Click({
    if($script:Busy){return}
    $chosen=@($script:Grids['DL'].SelectedRows | ForEach-Object Tag)
    if(-not $chosen.Count){Set-Status 'Select one or more distribution lists first.';return}
    if(@($chosen | Where-Object How -ne 'Direct').Count){Set-Status 'Nested memberships must be removed through their parent group. Select direct memberships only.';return}
    Set-Busy $true
    try{Open-DlConnection;Change-DlMemberships 'Remove' $chosen}catch{Write-Log "Distribution-list removal failed: $($_.Exception.Message)"}finally{Set-Busy $false}
})
Update-DlButtons

function Load-BulkDlLists {
    $script:DlSnapshot=$null; $script:Rows['DL'].Clear(); Update-Grids
    [void](Invoke-MembershipBridge @{Kind='View'})
    Open-DlConnection
    $available=Invoke-ExoAsync -Script {
        Get-DistributionGroup -Filter "RecipientTypeDetails -eq 'MailUniversalDistributionGroup' -or RecipientTypeDetails -eq 'MailNonUniversalGroup'" -ResultSize Unlimited -ErrorAction Stop
    }.ToString() -Label 'Loading available distribution lists'
    foreach($g in @($available)){$script:Rows['DL'].Add((Convert-DlRow $g 'Available list'))}
    $script:DlSnapshot=[pscustomobject]@{Loaded=$true}
    Update-Grids
    Set-Status "Choose $script:SelectionActionText, then select the distribution list or lists."
}
function Invoke-BulkDlChange {
    if($script:Busy){return}
    Set-Busy $true
    $began=$false; $script:DlBatchResults=New-Object Collections.Generic.List[object]
    try {
        $lists=@(Select-DlAdditions -Rows ($script:Rows['DL'].ToArray()) -Operation $BatchOperation)
        if(-not $lists.Count){[void](Invoke-MembershipBridge @{Kind='Cancel'});return}
        $names=($script:BatchPeople | ForEach-Object {"$($_.Display) ($($_.Username))"}) -join "`r`n"
        $destinations=($lists | ForEach-Object {"$($_.Name) <$($_.Mail)>"}) -join "`r`n"
        if([Windows.Forms.MessageBox]::Show($form,"$BatchOperation $($script:BatchPeople.Count) ${script:SelectionNoun}?`r`n`r`n$names`r`n`r`n$(if($BatchOperation -eq 'Remove'){'From'}else{'To'}):`r`n$destinations`r`n`r`n$(if($BatchOperation -eq 'Remove'){'Only direct memberships are removed. Membership through a nested group is unchanged.'})",'Confirm distribution-list change','YesNo','Warning') -ne 'Yes'){
            [void](Invoke-MembershipBridge @{Kind='Cancel'});return
        }
        [void](Invoke-MembershipBridge @{Kind='BeginBatch'});$began=$true;$script:DlWriting=$true
        Open-DlConnection
        foreach($person in $script:BatchPeople){
            if($script:CancelRequested){Write-Log "$script:DistributionActionLabel cancelled; remaining selections were not changed.";break}
            try {
                $users=@(Invoke-ExoAsync -Script {
                    param($Sam,$Credential)
                    Import-Module ActiveDirectory -ErrorAction Stop
                    Get-ADUser -Identity $Sam -Properties mail,DisplayName,UserPrincipalName,SID -Credential $Credential -ErrorAction Stop
                }.ToString() -Params @{Sam=$person.Username;Credential=$script:AdCredParams.Credential} -TimeoutSec 45 -Label "Checking $($person.Username)")
                if($users.Count -ne 1 -or "$($users[0].SamAccountName)" -ne $person.Username){throw 'The AD identity could not be verified.'}
                $u=$users[0]
                if($BatchOperation -eq 'Add' -and -not $u.Enabled){throw 'The AD account is disabled.'}
                $upn=if($u.UserPrincipalName){"$($u.UserPrincipalName)"}else{"$($u.mail)"}
                if(-not $upn){throw 'The person has no UPN or mail address.'}
                $recipient=Invoke-ExoAsync -Script {
                    param($Upn)
                    Get-Recipient -Identity $Upn -ErrorAction Stop | Select-Object Guid
                }.ToString() -Params @{Upn=$upn} -Label "Checking Exchange recipient $upn"
                if(-not $recipient.Guid){throw 'No Exchange recipient was found.'}
                $script:Current=[pscustomobject]@{Upn=$upn;Ad=$u}
                $script:DlSnapshot=[pscustomobject]@{RecipientGuid="$($recipient.Guid)"}
                Change-DlMemberships $BatchOperation $lists -SkipConfirmation -SkipRefresh
            } catch {
                $detail=$_.Exception.Message
                Write-Log "$($person.Username): $script:DistributionActionLabel ($BatchOperation) failed before membership authorization: $detail"
                $script:DlBatchResults.Add([pscustomobject]@{Person=$person.Username;Username=$person.Username;List='Selected lists';Result="Failed before write: $detail"})
                [void](Invoke-MembershipBridge @{Kind='ReportFailure';Operation=$BatchOperation;TargetUsername=$person.Username;Detail=$detail})
            }
        }
        foreach($person in $script:BatchPeople){
            if(@($script:DlBatchResults | Where-Object {$_.Username -eq $person.Username -and $_.List -eq 'Selected lists'}).Count){continue}
            foreach($list in $lists){
                if(@($script:DlBatchResults | Where-Object {$_.Username -eq $person.Username -and $_.List -eq $list.Mail}).Count){continue}
                $script:DlBatchResults.Add([pscustomobject]@{Person=$person.Username;Username=$person.Username;List=$list.Mail;Result='Not attempted: batch cancelled'})
                Write-Log "$($person.Username) - $($list.Mail): not attempted after cancellation."
                [void](Invoke-MembershipBridge @{Kind='ReportSkipped';Operation=$BatchOperation;TargetUsername=$person.Username;Smtp=$list.Mail;Detail='Not attempted after cancellation.'})
            }
        }
        $script:Rows['DL'].Clear()
        foreach($r in $script:DlBatchResults){
            $script:Rows['DL'].Add([pscustomobject]@{Name=$r.Person;Mail=$r.List;How=$r.Result;Type="$script:DistributionActionLabel ($BatchOperation) result";Source='';Detail='';Permission=''})
        }
        Update-Grids
        $script:DlSnapshot=$null
        $failures=@($script:DlBatchResults | Where-Object {$_.Result -like 'Failed*'}).Count
        Set-Status "$script:DistributionActionLabel finished: $($script:DlBatchResults.Count) results, $failures failed/unconfirmed. Results are shown below and can be exported. AD changes await synchronization."
    } catch {
        $errorText=$_.Exception.Message
        Write-Log "$script:DistributionActionLabel stopped: $errorText. Location: $($_.ScriptStackTrace)"
        Set-Status "$script:DistributionActionLabel stopped: $errorText"
    }
    finally {
        if($began){try{[void](Invoke-MembershipBridge @{Kind='EndBatch'})}catch{Write-Log "Could not confirm the batch ended: $($_.Exception.Message)"}}
        $script:DlWriting=$false;Set-Busy $false
    }
}
if($script:BatchPeople.Count -and $BatchKind -eq 'Distribution'){
    $btnDlLoad.Text='Load lists';$btnDlAdd.Text=$script:SelectionActionText;$btnDlAdd.Width=165
    $btnDlRemove.Visible=$false
    $dlNote.Text="$($script:BatchPeople.Count) selected $script:SelectionNoun. Load lists, then choose $script:SelectionActionText. $(if($BatchOperation -eq 'Remove'){'Direct memberships only; people already absent are skipped.'}else{'Existing members are skipped.'})"
    $tabs.SelectedTab=$script:Pages['DL']
    foreach($page in @($tabs.TabPages)){if($page -ne $script:Pages['DL']){$tabs.TabPages.Remove($page)}}
    $lblUser.Text=if($script:BatchPeople.Count -eq 1){'Selected person:'}else{'Selected people:'}
    $txtUser.Text=$script:SelectionDisplayText;$txtUser.ReadOnly=$true
    Write-Log ("$script:DistributionActionLabel ($BatchOperation) selection: "+(($script:BatchPeople | ForEach-Object Username) -join ', '))
    Update-DlButtons
}
if($script:BatchPeople.Count -and $BatchKind -eq 'License'){
    if($BatchOperation -ne 'Remove'){throw 'Only bulk license removal is supported.'}
    $btnLoadLicenses.Text='Review licenses'
    $btnRemoveLicense.Text='Remove from selected users';$btnRemoveLicense.Width=195
    $btnAssignLicense.Visible=$false
    $script:TabDefs['Teams'].Title='Bulk license removal'
    $licenseNote.Text='Review selected users, choose one license, then confirm removal.'
    $tabs.SelectedTab=$script:Pages['Teams']
    foreach($page in @($tabs.TabPages)){if($page -ne $script:Pages['Teams']){$tabs.TabPages.Remove($page)}}
    $script:TabDefs['Teams'].Cols[0][1]='Person'
    $script:Grids['Teams'].Columns['Name'].HeaderText='Person'
    $script:Grids['Teams'].Columns['How'].HeaderText='Result'
    $lblUser.Text='Selected people:';$txtUser.Text=$script:SelectionDisplayText;$txtUser.ReadOnly=$true
    Write-Log ('Bulk license removal selection: '+(($script:BatchPeople | ForEach-Object Username) -join ', '))
    Set-Busy $false
}

$btnExoSignOut.Add_Click({
    if($script:Busy){return}
    try {
        if($MembershipPipe){[void](Invoke-MembershipBridge @{Kind='ExchangeClear'})}
        Write-Log 'App Exchange sign-in cleared. A fresh Microsoft login is required for the next connection.'
        Set-Status 'Signed out of the app Exchange session.'
    }catch{Write-Log "Could not clear the Exchange sign-in: $($_.Exception.Message)"}
    finally{
        $script:ExoTok=$null;$script:ExoConnected=$false;$script:ExoAccount=''
        $old=$script:ExoRs;$script:ExoRs=$null
        if($old){try{$old.CloseAsync()}catch{}}
        Update-ConnLabel
    }
})
$sessionLabelTimer=New-Object Windows.Forms.Timer
$sessionLabelTimer.Interval=10000
$sessionLabelTimer.Add_Tick({if(-not $script:Busy){Update-ConnLabel}})
$sessionLabelTimer.Start()
$form.Add_FormClosed({$sessionLabelTimer.Stop();$sessionLabelTimer.Dispose()})

$btnOpenLogs.Add_Click({ Show-OperatorFolder $script:LogDir })

$form.Add_FormClosing({
    if ($script:DlWriting) { $_.Cancel = $true; return }
    Save-Settings
    $script:CancelRequested = $true
    if ($script:ExoRs) {
        try {
            $ps = [powershell]::Create(); $ps.Runspace = $script:ExoRs
            [void]$ps.AddScript('Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue')
            $h = $ps.BeginInvoke(); [void]$h.AsyncWaitHandle.WaitOne(5000)
        } catch {}
        try { $script:ExoRs.CloseAsync() } catch {}
    }
})

# ===========================================================
# Start
# ===========================================================

# Settings used to live next to the script (before 2026-10-15) - carry them over once.
$oldSettings = if ($PSScriptRoot) { Join-Path $PSScriptRoot "UserAccessViewer-Settings.json" } else { "" }
if ($oldSettings -and -not (Test-Path $script:SettingsPath) -and (Test-Path $oldSettings)) {
    try { Copy-Item $oldSettings $script:SettingsPath } catch {}
}
$settings = Get-Settings
if ($settings) {
    if ($settings.LastUser) { $txtUser.Text = "$($settings.LastUser)" }
    if ($settings.AdminUpn) { $txtAdmin.Text = "$($settings.AdminUpn)" }
}
$script:Cache = Import-MailboxCache
Update-CacheLabel
Update-ConnLabel
Update-Grids
Write-Log "User Access Viewer started. Distribution-list changes require confirmed, audited requests."
if ($script:Cache) { Write-Log "Loaded mailbox permission cache from $($script:Cache.ScannedAt)." }
if ($script:BatchPeople.Count) { $txtUser.Text=$script:SelectionDisplayText }
if ($User -and -not $script:BatchPeople.Count) {
    $txtUser.Text = $User
    # Look Up needs a live window handle, so it runs once the form is shown.
    $form.Add_Shown({ $btnLookup.PerformClick() })
}

if ($HostWindow -ne 0) {
    # The selected person is fixed in hosted mode; never drift to a different account.
    $txtUser.ReadOnly = $true
    $form.MinimumSize = [System.Drawing.Size]::Empty
    $form.TopLevel = $false
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
    $form.ShowInTaskbar = $false
    $form.StartPosition = 'Manual'
    $form.Location = New-Object System.Drawing.Point(0, 0)
    $childHandle = $form.Handle
    [void][InventoryAccessHost]::SetParent($childHandle, $script:InventoryHostHandle)
    if ([InventoryAccessHost]::GetParent($childHandle) -ne $script:InventoryHostHandle) { throw 'Could not attach the access viewer to Inventory Manager.' }
    $script:HostSizeTimer = New-Object System.Windows.Forms.Timer
    $script:HostSizeTimer.Interval = 250
    $script:HostSizeTimer.Add_Tick({
        [uint32]$currentOwner = 0
        [void][InventoryAccessHost]::GetWindowThreadProcessId($script:InventoryHostHandle, [ref]$currentOwner)
        if (-not [InventoryAccessHost]::IsWindow($script:InventoryHostHandle) -or $currentOwner -ne $HostProcessId) { $form.Close(); return }
        $rect = New-Object InventoryAccessHost+Rect
        if ([InventoryAccessHost]::GetClientRect($script:InventoryHostHandle, [ref]$rect)) {
            $width = [Math]::Max(1, $rect.Right - $rect.Left); $height = [Math]::Max(1, $rect.Bottom - $rect.Top)
            if ($form.Width -ne $width -or $form.Height -ne $height) { $form.Size = New-Object System.Drawing.Size($width, $height) }
        }
    })
    $form.Add_FormClosed({ $script:HostSizeTimer.Stop(); $script:HostSizeTimer.Dispose(); [System.Windows.Forms.Application]::ExitThread() })
    $script:HostSizeTimer.Start()
    $form.Show()
    [System.Windows.Forms.Application]::Run()
} else {
    [void]$form.ShowDialog()
}




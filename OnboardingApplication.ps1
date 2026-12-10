#Requires -Version 5.1
function Get-OnboardingApplicationConfiguration([string]$Path) {
    $c=Get-Content -LiteralPath $Path -Raw -ErrorAction Stop | ConvertFrom-Json
    if($c.TenantId -notmatch '^[a-fA-F0-9-]{36}$' -or $c.ClientId -notmatch '^[a-fA-F0-9-]{36}$' -or $c.CertificateThumbprint -notmatch '^[a-fA-F0-9]{40}$' -or $c.Organization -notmatch '^[a-zA-Z0-9.-]+\.onmicrosoft\.com$'){throw 'Central onboarding configuration is incomplete.'}
    $cert=Get-Item -LiteralPath ("Cert:\LocalMachine\My\"+$c.CertificateThumbprint) -ErrorAction Stop
    if(!$cert.HasPrivateKey -or $cert.NotAfter -le (Get-Date).AddDays(1)){throw 'The onboarding application certificate is missing or expiring.'}
    return [pscustomobject]@{TenantId=$c.TenantId;ClientId=$c.ClientId;Organization=$c.Organization;Certificate=$cert}
}
function Get-OnboardingApplicationToken($Config) {
    function Base64Url([byte[]]$Bytes){[Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')}
    $endpoint='https://login.microsoftonline.com/'+$Config.TenantId+'/oauth2/v2.0/token'
    $now=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $head=@{alg='RS256';typ='JWT';x5t=(Base64Url $Config.Certificate.GetCertHash())}|ConvertTo-Json -Compress
    $body=@{aud=$endpoint;iss=$Config.ClientId;sub=$Config.ClientId;jti=[guid]::NewGuid().ToString();nbf=$now-30;exp=$now+300}|ConvertTo-Json -Compress
    $unsigned=(Base64Url ([Text.Encoding]::UTF8.GetBytes($head)))+'.'+(Base64Url ([Text.Encoding]::UTF8.GetBytes($body)))
    $rsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Config.Certificate)
    try{$signature=Base64Url ($rsa.SignData([Text.Encoding]::UTF8.GetBytes($unsigned),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1))}finally{$rsa.Dispose()}
    Invoke-RestMethod -Method Post -Uri $endpoint -TimeoutSec 60 -ErrorAction Stop -Body @{
        client_id=$Config.ClientId;scope='https://graph.microsoft.com/.default';grant_type='client_credentials';
        client_assertion_type='urn:ietf:params:oauth:client-assertion-type:jwt-bearer';client_assertion=($unsigned+'.'+$signature)
    }
}


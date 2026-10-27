[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$pbPackage=Join-Path $PSScriptRoot 'winusb-package'
$pbWdk=Join-Path $PSScriptRoot '..\driver-build\packages\Microsoft.Windows.WDK.x64.10.0.26100.6584\c'
$pbTool=Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.cpp\10.0.26100.1\c\bin\10.0.26100.0\x64\signtool.exe'
$pbInbox=Get-AuthenticodeSignature -LiteralPath "$env:WINDIR\System32\drivers\WinUSB.sys"
if($pbInbox.Status -ne 'Valid' -or $pbInbox.SignerCertificate.Subject -notmatch 'Microsoft'){throw 'The inbox Microsoft WinUSB kernel binary is not verified.'}
& (Join-Path $pbWdk 'tools\10.0.26100.0\x64\InfVerif.exe') /w (Join-Path $pbPackage 'PodBridgeKeyUsb.inf')
if($LASTEXITCODE -ne 0){throw 'WinUSB metadata INF validation failed.'}
& (Join-Path $pbWdk 'bin\10.0.26100.0\x86\Inf2Cat.exe') ('/driver:'+$pbPackage) /os:10_X64 /verbose
if($LASTEXITCODE -ne 0){throw 'WinUSB metadata catalog generation failed.'}
$pbCertificate=$null
try{
    $pbCertificate=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=PodBridge Local WinUSB Metadata' -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddMonths(1)
    Export-Certificate -Cert $pbCertificate -FilePath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') | Out-Null
    & $pbTool sign /fd SHA256 /s My /sha1 $pbCertificate.Thumbprint (Join-Path $pbPackage 'PodBridgeKeyUsb.cat')
    if($LASTEXITCODE -ne 0){throw 'WinUSB metadata CAT signing failed.'}
    [ordered]@{createdAt=(Get-Date).ToString('o');purpose='Local metadata catalog only; no custom kernel binary';certificateThumbprint=$pbCertificate.Thumbprint;certificateSha256=(Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -Algorithm SHA256).Hash;infSha256=(Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.inf') -Algorithm SHA256).Hash;catSha256=(Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.cat') -Algorithm SHA256).Hash;inboxWinUsbStatus=$pbInbox.Status.ToString();inboxWinUsbSigner=$pbInbox.SignerCertificate.Subject} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $pbPackage 'metadata-manifest.json') -Encoding UTF8
}finally{
    if($pbCertificate){Remove-Item -LiteralPath ('Cert:\CurrentUser\My\'+$pbCertificate.Thumbprint) -DeleteKey -Force}
}
